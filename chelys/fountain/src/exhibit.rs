//! Fountain exhibit: a spectrum drawn by leaping, falling sand.
//!
//! x maps to frequency (log, F_LO..F_HI). A wire runs along the bottom (y = 0). Each frame we
//! resample the instrument's spectrum onto a per-x power array and upload it. In the compute
//! shader, every grain feels gravity; when it touches the wire it is flung back up with a
//! speed set by the local power (so leap height tracks power) plus a small random sideways
//! nudge (so sand slowly migrates outward). Grains arc up and rain back to be flung again.

use std::time::Instant;

use chelys_core::analysis::LOW_FFT_SIZE;
use chelys_core::bridge::AudioFeatures;
use chelys_core::gpu::{Exhibit, GpuContext};

const PARTICLES: u32 = 300_000;
const POWER_BINS: usize = 256;

// Frequency axis: low E (~41 Hz) on the left to a high G (~400 Hz) on the right.
const F_LO: f32 = 41.0;
const F_HI: f32 = 400.0;

// Physics (tune by feel).
const GRAVITY: f32 = 0.8;
const LAUNCH: f32 = 0.6; // launch speed per sqrt(power); keeps leap height within the frame
const DRIFT: f32 = 0.25; // sideways nudge on wire contact
const POWER_GAIN: f32 = 2.8;

// Crossover for the sharp (long-FFT) low end: below CROSS_LO_HZ use the high-resolution
// spectrum, above CROSS_HI_HZ use the responsive short spectrum, blend linearly between.
const CROSS_LO_HZ: f32 = 200.0;
const CROSS_HI_HZ: f32 = 300.0;

// Peak doming: unsharp-mask the power profile against a wide local average so each spectral
// peak becomes a rounded dome (center launches higher than the flanks) instead of a flat top.
const PEAK_RADIUS: usize = 9; // half-width of the local-average window, in power bins
const PEAK_SHARPEN: f32 = 0.6; // how strongly to lift the center above its surroundings

/// Linear interpolation of a magnitude spectrum at a fractional bin index (0 outside range).
fn lerp_bin(spectrum: &[f32], bin: f32) -> f32 {
    if bin < 0.0 {
        return 0.0;
    }
    let b0 = bin.floor() as usize;
    let frac = bin - b0 as f32;
    if b0 + 1 < spectrum.len() {
        spectrum[b0] * (1.0 - frac) + spectrum[b0 + 1] * frac
    } else if b0 < spectrum.len() {
        spectrum[b0]
    } else {
        0.0
    }
}

pub struct Fountain {
    sample_rate: f32,
    power: [f32; POWER_BINS], // smoothed per-x power
    last_frame: Instant,
    frame: u32,

    /// When true, sharpen the low end with the long-FFT high-resolution spectrum.
    sharp: bool,
    /// Latest high-resolution low-frequency magnitude spectrum (from the long FFT).
    low_spectrum: Vec<f32>,

    want_reset: bool,
    want_screenshot: bool,
    shot_index: u32,
    capture: Option<chelys_core::capture::FrameCapture>,
    capture_pending: bool,

    particle_buf: Option<wgpu::Buffer>,
    power_buf: Option<wgpu::Buffer>,
    uniform_buf: Option<wgpu::Buffer>,
    compute_pipeline: Option<wgpu::ComputePipeline>,
    render_pipeline: Option<wgpu::RenderPipeline>,
    compute_bg: Option<wgpu::BindGroup>,
    render_bg: Option<wgpu::BindGroup>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Params {
    res: [f32; 2],
    dt: f32,
    gravity: f32,
    launch: f32,
    drift: f32,
    power_bins: u32,
    count: u32,
    frame: u32,
    _pad0: u32,
    _pad1: u32,
    _pad2: u32,
}

impl Fountain {
    pub fn new(sample_rate: u32) -> Self {
        Fountain {
            sample_rate: sample_rate as f32,
            power: [0.0; POWER_BINS],
            last_frame: Instant::now(),
            frame: 0,
            sharp: true,
            low_spectrum: Vec::new(),
            want_reset: false,
            want_screenshot: false,
            shot_index: 0,
            capture: None,
            capture_pending: false,
            particle_buf: None,
            power_buf: None,
            uniform_buf: None,
            compute_pipeline: None,
            render_pipeline: None,
            compute_bg: None,
            render_bg: None,
        }
    }

    pub fn reset(&mut self) {
        self.want_reset = true;
    }
    pub fn request_screenshot(&mut self) {
        self.want_screenshot = true;
    }
    pub fn enable_capture(&mut self, interval: f32) {
        self.capture = chelys_core::capture::FrameCapture::new(
            "fountain",
            interval,
            "index,file,t_sec,rms,power_max",
        );
    }

    /// Store the latest high-resolution low-frequency spectrum (from the long FFT).
    pub fn set_low_spectrum(&mut self, low: &[f32]) {
        self.low_spectrum.clear();
        self.low_spectrum.extend_from_slice(low);
    }

    /// Toggle the sharp (high-resolution) low end on/off for live A/B comparison.
    pub fn toggle_sharp(&mut self) {
        self.sharp = !self.sharp;
        log::info!(
            "sharp low end: {}",
            if self.sharp { "ON (long FFT)" } else { "OFF (short FFT)" }
        );
    }

    /// Resample the FFT magnitude spectrum onto the log-frequency x axis, with light
    /// smoothing so the fountains don't flicker.
    fn update_power(&mut self, spectrum: &[f32], dt: f32) {
        if spectrum.len() < 2 {
            return;
        }
        let nbins = spectrum.len();
        let fft_size = ((nbins - 1) * 2) as f32;
        let bin_hz = self.sample_rate / fft_size;
        let norm = 2.0 / nbins as f32;

        // High-resolution low end (long FFT). Scaled to match the short spectrum's amplitude
        // convention so the crossover blend is seamless.
        let low = &self.low_spectrum;
        let low_bin_hz = self.sample_rate / LOW_FFT_SIZE as f32;
        let low_norm = 2.0 / (LOW_FFT_SIZE / 2 + 1) as f32;
        let have_low = self.sharp && low.len() > 2;

        let ln_lo = F_LO.ln();
        let ln_hi = F_HI.ln();

        // First pass: resample the (blended) magnitude spectrum onto the log-frequency x axis.
        let mut raw = [0.0f32; POWER_BINS];
        for i in 0..POWER_BINS {
            let t = i as f32 / (POWER_BINS - 1) as f32;
            let f = (ln_lo + t * (ln_hi - ln_lo)).exp();
            let m_main = lerp_bin(spectrum, f / bin_hz) * norm;
            raw[i] = if have_low {
                // Weight: 1 below CROSS_LO (use sharp low spectrum), 0 above CROSS_HI (short).
                let w = ((CROSS_HI_HZ - f) / (CROSS_HI_HZ - CROSS_LO_HZ)).clamp(0.0, 1.0);
                if w <= 0.0 {
                    m_main
                } else {
                    let m_low = lerp_bin(low, f / low_bin_hz) * low_norm;
                    m_low * w + m_main * (1.0 - w)
                }
            } else {
                m_main
            };
        }

        // Second pass: unsharp-mask against a wide local average so each peak domes up in the
        // middle and tapers at the edges, then smooth toward the target with an EMA.
        let k = 1.0 - (-dt / 0.04).exp();
        for i in 0..POWER_BINS {
            let lo = i.saturating_sub(PEAK_RADIUS);
            let hi = (i + PEAK_RADIUS).min(POWER_BINS - 1);
            let mut sum = 0.0;
            for j in lo..=hi {
                sum += raw[j];
            }
            let blur = sum / (hi - lo + 1) as f32;
            let shaped = (raw[i] + PEAK_SHARPEN * (raw[i] - blur)).max(0.0);
            let target = (shaped * POWER_GAIN).min(4.0);
            self.power[i] += (target - self.power[i]) * k;
        }
    }

    fn seed_particles(&self) -> Vec<f32> {
        let mut init = Vec::<f32>::with_capacity(PARTICLES as usize * 4);
        let mut s: u32 = 0x1234_abcd;
        let mut next = || {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            (s & 0x00ff_ffff) as f32 / 0x0100_0000 as f32
        };
        for _ in 0..PARTICLES {
            let x = next();
            init.push(x); // x uniformly along the wire
            init.push(0.0); // y on the wire
            init.push(0.0); // vx
            init.push(0.0); // vy
            init.push(x); // hue parameter (starts matched to its own frequency)
            init.push(0.0); // spare
        }
        init
    }

    fn do_reset(&mut self, ctx: &GpuContext) {
        let init = self.seed_particles();
        ctx.queue.write_buffer(
            self.particle_buf.as_ref().unwrap(),
            0,
            bytemuck::cast_slice(&init),
        );
    }
}

impl Exhibit for Fountain {
    fn title(&self) -> &str {
        "Chelys · Fountain"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        let init = self.seed_particles();
        let particle_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("fountain_particles"),
            size: (init.len() * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: true,
        });
        particle_buf
            .slice(..)
            .get_mapped_range_mut()
            .copy_from_slice(bytemuck::cast_slice(&init));
        particle_buf.unmap();

        let power_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("fountain_power"),
            size: (POWER_BINS * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("fountain_params"),
            size: std::mem::size_of::<Params>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let compute_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("fountain_compute"),
            source: wgpu::ShaderSource::Wgsl(COMPUTE_SRC.into()),
        });
        let render_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("fountain_render"),
            source: wgpu::ShaderSource::Wgsl(RENDER_SRC.into()),
        });

        // Compute bind group: particles (rw) + params + power (ro).
        let compute_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("fountain_compute_bgl"),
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
                wgpu::BindGroupLayoutEntry {
                    binding: 2,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: true },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
            ],
        });

        let render_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("fountain_render_bgl"),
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
            label: Some("fountain_compute_bg"),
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
                wgpu::BindGroupEntry {
                    binding: 2,
                    resource: power_buf.as_entire_binding(),
                },
            ],
        });
        let render_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("fountain_render_bg"),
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
            label: Some("fountain_compute_pl"),
            bind_group_layouts: &[&compute_bgl],
            push_constant_ranges: &[],
        });
        let compute_pipeline = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some("fountain_compute"),
            layout: Some(&compute_layout),
            module: &compute_shader,
            entry_point: Some("cs_main"),
            compilation_options: Default::default(),
            cache: None,
        });

        let render_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("fountain_render_pl"),
            bind_group_layouts: &[&render_bgl],
            push_constant_ranges: &[],
        });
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
            label: Some("fountain_render"),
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
        self.power_buf = Some(power_buf);
        self.uniform_buf = Some(uniform_buf);
        self.compute_pipeline = Some(compute_pipeline);
        self.render_pipeline = Some(render_pipeline);
        self.compute_bg = Some(compute_bg);
        self.render_bg = Some(render_bg);
    }

    fn resize(&mut self, _ctx: &GpuContext, _w: u32, _h: u32) {}

    fn render(&mut self, ctx: &GpuContext, features: &AudioFeatures, spectrum: &[f32]) {
        let now = Instant::now();
        let mut dt = now.duration_since(self.last_frame).as_secs_f32();
        self.last_frame = now;
        dt = dt.clamp(0.0, 1.0 / 30.0);

        if self.want_reset {
            self.do_reset(ctx);
            self.want_reset = false;
        }

        self.update_power(spectrum, dt);
        ctx.queue.write_buffer(
            self.power_buf.as_ref().unwrap(),
            0,
            bytemuck::cast_slice(&self.power),
        );

        let mut do_capture = false;
        if let Some(cap) = self.capture.as_mut() {
            if cap.tick(dt) {
                do_capture = true;
            }
        }
        if do_capture {
            self.want_screenshot = true;
            self.capture_pending = true;
        }

        self.frame = self.frame.wrapping_add(1);

        let params = Params {
            res: [ctx.width() as f32, ctx.height() as f32],
            dt,
            gravity: GRAVITY,
            launch: LAUNCH,
            drift: DRIFT,
            power_bins: POWER_BINS as u32,
            count: PARTICLES,
            frame: self.frame,
            _pad0: 0,
            _pad1: 0,
            _pad2: 0,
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
                label: Some("fountain_encoder"),
            });

        {
            let mut cpass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
                label: Some("fountain_compute_pass"),
                timestamp_writes: None,
            });
            cpass.set_pipeline(self.compute_pipeline.as_ref().unwrap());
            cpass.set_bind_group(0, self.compute_bg.as_ref().unwrap(), &[]);
            cpass.dispatch_workgroups((PARTICLES + 63) / 64, 1, 1);
        }

        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("fountain_render_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: 0.02,
                            g: 0.02,
                            b: 0.03,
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

        let shot = if self.want_screenshot {
            self.want_screenshot = false;
            let w = ctx.width();
            let h = ctx.height();
            let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT;
            let padded_bpr = ((w * 4 + align - 1) / align) * align;
            let buf = ctx.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("fountain_screenshot"),
                size: (padded_bpr * h) as u64,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
                mapped_at_creation: false,
            });
            encoder.copy_texture_to_buffer(
                wgpu::TexelCopyTextureInfo {
                    texture: &output.texture,
                    mip_level: 0,
                    origin: wgpu::Origin3d::ZERO,
                    aspect: wgpu::TextureAspect::All,
                },
                wgpu::TexelCopyBufferInfo {
                    buffer: &buf,
                    layout: wgpu::TexelCopyBufferLayout {
                        offset: 0,
                        bytes_per_row: Some(padded_bpr),
                        rows_per_image: Some(h),
                    },
                },
                wgpu::Extent3d {
                    width: w,
                    height: h,
                    depth_or_array_layers: 1,
                },
            );
            Some((buf, w, h, padded_bpr))
        } else {
            None
        };

        ctx.queue.submit(std::iter::once(encoder.finish()));

        if let Some((buf, w, h, padded_bpr)) = shot {
            if self.capture_pending {
                self.capture_pending = false;
                let power_max = self.power.iter().cloned().fold(0.0f32, f32::max);
                if let Some(cap) = self.capture.as_mut() {
                    let (idx, name, path) = cap.next_path();
                    if chelys_core::capture::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                        let row = format!(
                            "{idx},{name},{:.2},{:.4},{:.4}",
                            cap.elapsed, features.rms, power_max
                        );
                        cap.log_row(&row);
                    }
                }
            } else {
                let dir = std::path::PathBuf::from(
                    std::env::var("KALLISTA_CAPTURES").unwrap_or_else(|_| "captures".into()),
                );
                let _ = std::fs::create_dir_all(&dir);
                let ts = std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .map(|d| d.as_secs())
                    .unwrap_or(0);
                self.shot_index += 1;
                let path = dir.join(format!("fountain_{ts}_{:03}.png", self.shot_index));
                if chelys_core::capture::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                    log::warn!(target: "fountain", "saved screenshot: {}", path.display());
                }
            }
        }

        output.present();
    }
}

const COMPUTE_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    dt: f32, gravity: f32, launch: f32, drift: f32,
    power_bins: u32, count: u32, frame: u32,
    _p0: u32, _p1: u32, _p2: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
    extra: vec2<f32>, // x = hue parameter (eases toward current frequency), y = spare
};

@group(0) @binding(0) var<storage, read_write> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;
@group(0) @binding(2) var<storage, read> power: array<f32>;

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

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }
    var p = particles[i];

    // Power at this grain's frequency (its x), linearly interpolated.
    let fx = clamp(p.pos.x, 0.0, 1.0) * f32(P.power_bins - 1u);
    let b0 = u32(floor(fx));
    let b1 = min(b0 + 1u, P.power_bins - 1u);
    let frac = fx - f32(b0);
    let pw = mix(power[b0], power[b1], frac);

    var vel = p.vel;
    var pos = p.pos;

    // Gravity.
    vel.y -= P.gravity * P.dt;
    pos = pos + vel * P.dt;

    // Wire contact at the bottom: relaunch with speed set by the local power, plus a small
    // random sideways nudge so the sand migrates outward over many bounces.
    if (pos.y <= 0.0) {
        pos.y = 0.0;
        // Per-grain launch spread so a fountain has a soft, living top rather than a hard cap.
        let lr = 0.88 + 0.24 * rand01(i * 7u + P.frame * 40503u);
        vel.y = P.launch * sqrt(max(pw, 0.0)) * lr;
        let r = rand01(i * 3u + P.frame * 2654435761u) - 0.5;
        vel.x = vel.x * 0.4 + r * P.drift;
    }

    // Ceiling.
    if (pos.y > 1.0) { pos.y = 1.0; vel.y = min(vel.y, 0.0); }
    // Reflect at the frequency-axis edges.
    if (pos.x < 0.0) { pos.x = -pos.x; vel.x = -vel.x; }
    if (pos.x > 1.0) { pos.x = 2.0 - pos.x; vel.x = -vel.x; }

    // Gentle horizontal drag so grains settle rather than drifting forever. Loose enough that
    // grains keep some sideways momentum through their arc and spray into neighbouring bands.
    vel.x *= exp(-1.9 * P.dt);

    // Ease this grain's colour toward the hue of its current frequency (x), but slowly (~3 s
    // time constant). A grain flung up at one frequency and drifting sideways keeps its old
    // colour well into the next band, so lateral migration reads as colour mixing rather than
    // an instant recolour.
    let hue_rate = 1.0 - exp(-0.33 * P.dt);
    p.extra.x = p.extra.x + (clamp(pos.x, 0.0, 1.0) - p.extra.x) * hue_rate;

    p.pos = pos;
    p.vel = vel;
    particles[i] = p;
}
"#;

const RENDER_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    dt: f32, gravity: f32, launch: f32, drift: f32,
    power_bins: u32, count: u32, frame: u32,
    _p0: u32, _p1: u32, _p2: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
    extra: vec2<f32>, // x = hue parameter (eases toward current frequency), y = spare
};

@group(0) @binding(0) var<storage, read> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) hue: f32,
    @location(1) height: f32,
};

@vertex
fn vs_main(@builtin(vertex_index) vi: u32) -> VsOut {
    let p = particles[vi];
    // x in [0,1] across the width; y in [0,1] with 0 at the bottom.
    let ndc_x = p.pos.x * 2.0 - 1.0;
    let ndc_y = p.pos.y * 2.0 - 1.0;
    var out: VsOut;
    out.pos = vec4<f32>(ndc_x, ndc_y, 0.0, 1.0);
    out.hue = p.extra.x;     // carried colour, eased toward current frequency
    out.height = p.pos.y;
    return out;
}

fn hsv2rgb(h: f32, s: f32, v: f32) -> vec3<f32> {
    let k = vec3<f32>(1.0, 2.0 / 3.0, 1.0 / 3.0);
    let pp = abs(fract(vec3<f32>(h, h, h) + k) * 6.0 - vec3<f32>(3.0, 3.0, 3.0));
    let rgb = clamp(pp - vec3<f32>(1.0, 1.0, 1.0), vec3<f32>(0.0), vec3<f32>(1.0));
    return v * mix(vec3<f32>(1.0, 1.0, 1.0), rgb, s);
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    // Low frequency (left) -> deep blue, high (right) -> warm red.
    let h = 0.66 * (1.0 - in.hue);
    // Grains glow a little brighter as they leap higher.
    let v = 0.6 + 0.4 * clamp(in.height * 1.5, 0.0, 1.0);
    let col = hsv2rgb(h, 0.6, v);
    return vec4<f32>(col, 0.18);
}
"#;
