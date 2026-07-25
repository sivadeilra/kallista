//! Chladni exhibit: sand grains on a vibrating plate, simulated on the GPU.
//!
//! Each grain lives in plate space [0,1]^2 and obeys one rule in a compute shader:
//!   - The plate's standing-wave field is A(x,y) = cos(kx·x)cos(ky·y) + cos(ky·x)cos(kx·y),
//!     the classic square-plate Chladni combination. (kx, ky) come from the played pitch.
//!   - A grain drifts *down* the gradient of A^2, toward the nodal lines where A = 0.
//!   - It is also agitated in proportion to the local vibration A^2 (antinodes toss sand)
//!     plus a shake burst on each note attack. Agitation lets grains escape antinodes so
//!     they can settle at nodes; damping lets them come to rest.
//!
//! The player is the bow:
//!   - sustained pitch  -> (kx, ky): a held note forms a figure (pitch's need for sustain
//!                         is now the whole point; cf. the resonators' failure).
//!   - bends / slides   -> the figure morphs continuously.
//!   - loudness (rms)   -> drive strength: play harder, sharper figure.
//!   - attack (onset)   -> a shake that re-scatters the sand so it re-forms.

use std::time::Instant;

use chelys_core::bridge::AudioFeatures;
use chelys_core::gpu::{Exhibit, GpuContext};

const PARTICLES: u32 = 400_000;

// Pitch -> plate mode. Low notes make coarse figures, high notes fine ones.
const F_MIN: f32 = 41.0;
const F_MAX: f32 = 330.0;
const MODE_MIN: f32 = 1.0;
const MODE_MAX: f32 = 7.0;

// Drive / agitation tuning (adjust by feel).
const DRIVE_K: f32 = 45.0; // rms -> drive
const DRIVE_MAX: f32 = 4.0;
// A faint always-on plate vibration. A real plate is never perfectly still, and this whisper
// keeps sand from permanently resting in corners or on antinodes: the drift and anti-trap
// never fully switch off, so the figure self-cleans instead of bleeding sand into the corners.
const BASE_DRIVE: f32 = 0.35;
const DAMPING: f32 = 4.0;
const JITTER_BASE: f32 = 0.02;
const SHAKE_K: f32 = 3.0; // onset -> shake burst

pub struct Chladni {
    mode: f32,        // smoothed current plate mode
    target_mode: f32, // from the latest confident pitch
    shake: f32,       // decaying attack-shake envelope
    last_frame: Instant,
    frame: u32,
    log_telemetry: bool,

    // GPU resources.
    particle_buf: Option<wgpu::Buffer>,
    uniform_buf: Option<wgpu::Buffer>,
    compute_pipeline: Option<wgpu::ComputePipeline>,
    render_pipeline: Option<wgpu::RenderPipeline>,
    compute_bg: Option<wgpu::BindGroup>,
    render_bg: Option<wgpu::BindGroup>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Params {
    mode: f32,
    _spare: f32,
    drive: f32,
    jitter: f32,
    dt: f32,
    damping: f32,
    time: f32,
    _p0: f32,
    res: [f32; 2],
    frame: u32,
    count: u32,
}

impl Chladni {
    pub fn new(_sample_rate: u32) -> Self {
        Chladni {
            mode: MODE_MIN,
            target_mode: MODE_MIN,
            shake: 0.0,
            last_frame: Instant::now(),
            frame: 0,
            log_telemetry: std::env::var("KALLISTA_CHLADNI_LOG").is_ok(),
            particle_buf: None,
            uniform_buf: None,
            compute_pipeline: None,
            render_pipeline: None,
            compute_bg: None,
            render_bg: None,
        }
    }

    fn mode_from_hz(&self, hz: f32) -> f32 {
        let t = ((hz.ln() - F_MIN.ln()) / (F_MAX.ln() - F_MIN.ln())).clamp(0.0, 1.0);
        MODE_MIN + t * (MODE_MAX - MODE_MIN)
    }
}

impl Exhibit for Chladni {
    fn title(&self) -> &str {
        "Chelys · Chladni"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        // Seed particles at random positions with zero velocity: [x, y, vx, vy] per grain.
        let mut init = Vec::<f32>::with_capacity(PARTICLES as usize * 4);
        let mut s: u32 = 0x1234_5678;
        let mut next = || {
            // xorshift32 in [0,1)
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            (s & 0x00ff_ffff) as f32 / 0x0100_0000 as f32
        };
        for _ in 0..PARTICLES {
            init.push(next()); // x
            init.push(next()); // y
            init.push(0.0); // vx
            init.push(0.0); // vy
        }

        let particle_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("chladni_particles"),
            size: (init.len() * std::mem::size_of::<f32>()) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: true,
        });
        particle_buf
            .slice(..)
            .get_mapped_range_mut()
            .copy_from_slice(bytemuck::cast_slice(&init));
        particle_buf.unmap();

        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("chladni_params"),
            size: std::mem::size_of::<Params>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let compute_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("chladni_compute_shader"),
            source: wgpu::ShaderSource::Wgsl(COMPUTE_SRC.into()),
        });
        let render_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("chladni_render_shader"),
            source: wgpu::ShaderSource::Wgsl(RENDER_SRC.into()),
        });

        // Compute bind group: read-write particles + uniform.
        let compute_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("chladni_compute_bgl"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: false },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
            ],
        });

        // Render bind group: read-only particles (vertex) + uniform.
        let render_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("chladni_render_bgl"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::VERTEX,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: true },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
            ],
        });

        let compute_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("chladni_compute_bg"),
            layout: &compute_bgl,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: particle_buf.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: uniform_buf.as_entire_binding(),
                },
            ],
        });

        let render_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("chladni_render_bg"),
            layout: &render_bgl,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: particle_buf.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: uniform_buf.as_entire_binding(),
                },
            ],
        });

        let compute_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("chladni_compute_pl"),
            bind_group_layouts: &[&compute_bgl],
            push_constant_ranges: &[],
        });
        let compute_pipeline = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some("chladni_compute"),
            layout: Some(&compute_layout),
            module: &compute_shader,
            entry_point: Some("cs_main"),
            compilation_options: Default::default(),
            cache: None,
        });

        let render_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("chladni_render_pl"),
            bind_group_layouts: &[&render_bgl],
            push_constant_ranges: &[],
        });

        // Additive blending: grains glow and pile up into bright nodal lines.
        let blend = wgpu::BlendState {
            color: wgpu::BlendComponent {
                src_factor: wgpu::BlendFactor::SrcAlpha,
                dst_factor: wgpu::BlendFactor::One,
                operation: wgpu::BlendOperation::Add,
            },
            alpha: wgpu::BlendComponent {
                src_factor: wgpu::BlendFactor::One,
                dst_factor: wgpu::BlendFactor::One,
                operation: wgpu::BlendOperation::Add,
            },
        };

        let render_pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("chladni_render"),
            layout: Some(&render_layout),
            vertex: wgpu::VertexState {
                module: &render_shader,
                entry_point: Some("vs_main"),
                buffers: &[],
                compilation_options: Default::default(),
            },
            fragment: Some(wgpu::FragmentState {
                module: &render_shader,
                entry_point: Some("fs_main"),
                targets: &[Some(wgpu::ColorTargetState {
                    format: ctx.format(),
                    blend: Some(blend),
                    write_mask: wgpu::ColorWrites::ALL,
                })],
                compilation_options: Default::default(),
            }),
            primitive: wgpu::PrimitiveState {
                topology: wgpu::PrimitiveTopology::PointList,
                ..Default::default()
            },
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            multiview: None,
            cache: None,
        });

        self.particle_buf = Some(particle_buf);
        self.uniform_buf = Some(uniform_buf);
        self.compute_pipeline = Some(compute_pipeline);
        self.render_pipeline = Some(render_pipeline);
        self.compute_bg = Some(compute_bg);
        self.render_bg = Some(render_bg);
    }

    fn resize(&mut self, _ctx: &GpuContext, _w: u32, _h: u32) {}

    fn render(&mut self, ctx: &GpuContext, features: &AudioFeatures, _spectrum: &[f32]) {
        let now = Instant::now();
        let mut dt = now.duration_since(self.last_frame).as_secs_f32();
        self.last_frame = now;
        dt = dt.clamp(0.0, 1.0 / 30.0);

        // Pitch -> target mode when we have a confident reading and the note is actually
        // audible; otherwise hold the figure (so silence doesn't twitch the plate).
        if features.rms > 0.008
            && features.pitch_confidence > 0.4
            && features.pitch_hz > 30.0
            && features.pitch_hz < 600.0
        {
            self.target_mode = self.mode_from_hz(features.pitch_hz);
        }
        // Smooth toward the target, fast enough to follow bends (~50 ms).
        let k = 1.0 - (-dt / 0.05).exp();
        self.mode += (self.target_mode - self.mode) * k;

        // Attack shake envelope (decays over ~0.15 s).
        self.shake = (self.shake * (-dt / 0.15).exp()).max(features.onset * SHAKE_K);

        let drive = BASE_DRIVE + (features.rms * DRIVE_K).clamp(0.0, DRIVE_MAX);
        let jitter = JITTER_BASE + self.shake;

        self.frame = self.frame.wrapping_add(1);
        if self.log_telemetry && self.frame % 30 == 0 {
            log::info!(
                target: "chladni",
                "rms={:.4} pitch={:.1}Hz conf={:.2} | mode={:.2} drive={:.2} jitter={:.3}",
                features.rms, features.pitch_hz, features.pitch_confidence,
                self.mode, drive, jitter
            );
        }

        let params = Params {
            mode: self.mode,
            _spare: 0.0,
            drive,
            jitter,
            dt,
            damping: DAMPING,
            time: 0.0,
            _p0: 0.0,
            res: [ctx.width() as f32, ctx.height() as f32],
            frame: self.frame,
            count: PARTICLES,
        };
        ctx.queue
            .write_buffer(self.uniform_buf.as_ref().unwrap(), 0, bytemuck::bytes_of(&params));

        let output = match ctx.surface.get_current_texture() {
            Ok(t) => t,
            Err(wgpu::SurfaceError::Lost | wgpu::SurfaceError::Outdated) => return,
            Err(e) => {
                log::error!("Surface error: {e}");
                return;
            }
        };
        let view = output.texture.create_view(&Default::default());

        let mut encoder = ctx
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("chladni_encoder"),
            });

        // Compute: advance the sand.
        {
            let mut cpass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
                label: Some("chladni_compute_pass"),
                timestamp_writes: None,
            });
            cpass.set_pipeline(self.compute_pipeline.as_ref().unwrap());
            cpass.set_bind_group(0, self.compute_bg.as_ref().unwrap(), &[]);
            let groups = (PARTICLES + 63) / 64;
            cpass.dispatch_workgroups(groups, 1, 1);
        }

        // Render: draw the sand as glowing points.
        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("chladni_render_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: 0.02,
                            g: 0.015,
                            b: 0.012,
                            a: 1.0,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                ..Default::default()
            });
            rpass.set_pipeline(self.render_pipeline.as_ref().unwrap());
            rpass.set_bind_group(0, self.render_bg.as_ref().unwrap(), &[]);
            rpass.draw(0..PARTICLES, 0..1);
        }

        ctx.queue.submit(std::iter::once(encoder.finish()));
        output.present();
    }
}

const COMPUTE_SRC: &str = r#"
struct Params {
    mode: f32, _spare: f32, drive: f32, jitter: f32,
    dt: f32, damping: f32, time: f32, _p0: f32,
    res: vec2<f32>,
    frame: u32,
    count: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
};

@group(0) @binding(0) var<storage, read_write> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;

fn hash(x: u32) -> u32 {
    var v = x;
    v ^= v >> 16u; v *= 0x7feb352du;
    v ^= v >> 15u; v *= 0x846ca68bu;
    v ^= v >> 16u;
    return v;
}
fn rand01(seed: u32) -> f32 {
    return f32(hash(seed) & 0x00ffffffu) / f32(0x01000000u);
}

const TAU: f32 = 6.28318530718;

// A single periodic standing-wave mode on the torus, using integer wave numbers (n, n+1)
// so it is seamless across the [0,1] wrap. Returns (A, dA/dx, dA/dy).
fn field(n: f32, x: f32, y: f32) -> vec3<f32> {
    let kx = TAU * n;
    let ky = TAU * (n + 1.0);
    let a = cos(kx * x) * cos(ky * y) + cos(ky * x) * cos(kx * y);
    let dax = -kx * sin(kx * x) * cos(ky * y) - ky * sin(ky * x) * cos(kx * y);
    let day = -ky * cos(kx * x) * sin(ky * y) - kx * cos(ky * x) * sin(kx * y);
    return vec3<f32>(a, dax, day);
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }

    var p = particles[i];
    let x = p.pos.x;
    let y = p.pos.y;

    // Periodic (toroidal) field: cross-fade between integer modes n and n+1 so the plate is
    // seamless across the wrap yet morphs smoothly as the played pitch bends. The blend of
    // two periodic fields is itself periodic, so there is no seam and no edge to trap sand.
    let m = floor(P.mode);
    let f = P.mode - m;
    let g0 = field(m, x, y);
    let g1 = field(m + 1.0, x, y);
    let a = mix(g0.x, g1.x, f);
    let da = mix(g0.yz, g1.yz, f);
    let grad = 2.0 * a * da; // gradient of A^2

    var vel = p.vel;
    // Drift toward nodes (down the A^2 gradient), scaled by how hard the plate is driven.
    vel -= P.drive * grad * P.dt;

    // Agitation: antinodes (large A^2) toss sand; plus the attack shake. A modest multiplier
    // keeps the sand heavy rather than twitchy.
    let agit = P.jitter + P.drive * a * a * 0.5;
    let r1 = rand01(i * 2u + P.frame * 9781u) - 0.5;
    let r2 = rand01(i * 2u + 1u + P.frame * 9781u) - 0.5;
    vel += vec2<f32>(r1, r2) * agit * P.dt * 2.5;

    // Settle.
    vel *= exp(-P.damping * P.dt);

    // Speed cap: sand is heavy and does not fling across the plate.
    let sp = length(vel);
    let maxv = 0.45;
    if (sp > maxv) { vel *= maxv / sp; }

    // Toroidal wrap: the plate is an infinite periodic sheet, so there are no corners.
    var pos = fract(p.pos + vel * P.dt);

    // Static friction: a grain slow enough to have lost its momentum stops and piles up,
    // giving the sand weight and making the settled figure crisp and persistent.
    if (length(vel) < 0.004) { vel = vec2<f32>(0.0, 0.0); }

    // Sand cannot rest on a strongly vibrating spot; a grain stuck on an interior antinode is
    // thrown back onto the plate so it can re-settle on a nodal line.
    if (length(vel) < 0.001 && a * a > 1.6) {
        pos = vec2<f32>(rand01(i * 3u + P.frame * 2131u), rand01(i * 7u + P.frame * 5417u));
        vel = vec2<f32>(0.0, 0.0);
    }

    p.pos = pos;
    p.vel = vel;
    particles[i] = p;
}
"#;

const RENDER_SRC: &str = r#"
struct Params {
    mode: f32, _spare: f32, drive: f32, jitter: f32,
    dt: f32, damping: f32, time: f32, _p0: f32,
    res: vec2<f32>,
    frame: u32,
    count: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
};

@group(0) @binding(0) var<storage, read> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) speed: f32,
};

@vertex
fn vs_main(@builtin(vertex_index) vi: u32) -> VsOut {
    let p = particles[vi];
    // Letterbox the [0,1] plate into a centred square.
    let res = P.res;
    let s = min(res.x, res.y);
    let px = (res.x - s) * 0.5 + p.pos.x * s;
    let py = (res.y - s) * 0.5 + p.pos.y * s;
    var out: VsOut;
    out.pos = vec4<f32>(px / res.x * 2.0 - 1.0, 1.0 - py / res.y * 2.0, 0.0, 1.0);
    out.speed = length(p.vel);
    return out;
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    // Settled grains (slow) glow warm and bright; moving grains are dimmer and cooler,
    // so the still nodal lines read as bright figures against a dark, restless field.
    let settle = clamp(1.0 - in.speed * 3.0, 0.0, 1.0);
    let warm = vec3<f32>(1.0, 0.82, 0.5);
    let cool = vec3<f32>(0.5, 0.45, 0.6);
    let col = mix(cool, warm, settle);
    let a = 0.06 + 0.16 * settle;
    return vec4<f32>(col, a);
}
"#;
