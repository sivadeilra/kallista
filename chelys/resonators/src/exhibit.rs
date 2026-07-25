//! Resonators exhibit: an 8×8 grid of phase-locked pendulums.
//!
//! Physics (per pendulum, CPU-side):
//!   A damped harmonic oscillator in a 1-D swing coordinate `x`:
//!     v += (-omega^2 * x  -  (2/tau) * v  +  A * onset_col) * dt
//!     x += v * dt
//!   The drive term `A * onset_col` is a *fixed-direction* force proportional to the
//!   attack (spectral flux) in the pendulum's pitch column. Because the force always
//!   points the same way, the work it does (F·v) is positive only when the pendulum is
//!   already moving in the drive direction — so energy accumulates only when attacks are
//!   phase-locked to the swing. Random or off-tempo attacks average to nothing; pushing
//!   in anti-phase actively damps. This is the swing-pumping skill.
//!
//! Axes:
//!   - Column i  -> pitch band center f_i (log-spaced across the bass range).
//!   - Row j     -> natural period T_j (log-spaced fast..slow); omega_j = 2*pi / T_j.
//!
//! Onset per column is derived from the magnitude spectrum the analysis thread publishes:
//! a Gaussian weight in log-frequency around each column centre, times the half-wave
//! rectified change from the previous frame (spectral flux). Driving by flux (not a decoded
//! pitch) means timbre matters — a note pushes the columns at its harmonics too.

use std::time::Instant;

use chelys_core::bridge::AudioFeatures;
use chelys_core::gpu::{Exhibit, GpuContext};

const COLS: usize = 8;
const ROWS: usize = 8;
const CELLS: usize = COLS * ROWS;

// Pitch column centres (Hz), log-spaced across the bass's fundamental range
// (low E ~ 41 Hz up to ~330 Hz), so each column maps to a note you'd actually play.
const F_LO: f32 = 41.2;
const F_HI: f32 = 330.0;

// Natural periods (seconds), log-spaced. Top row = fast, bottom row = slow pulse.
// Shifted toward longer periods so even the fastest row is comfortably playable
// (0.5 s ~ two plucks/sec) rather than a tremolo.
const T_FAST: f32 = 0.5;
const T_SLOW: f32 = 3.5;

// Physics tuning (expect to adjust these by feel).
const DRIVE_GAIN: f32 = 2.5; // A: how hard an attack pushes (onsets are now ~O(1-10)).
const DAMP_TAU: f32 = 5.0; // energy e-folding time (s); world decays to stillness when idle.
const X_SCALE: f32 = 1.2; // swing coordinate at which the displayed angle saturates.
const THETA_MAX: f32 = 1.15; // max displayed swing angle (rad, ~66 deg).
const GLOW_SCALE: f32 = 0.9; // swing amplitude that maps to full glow.
const PUMP_SCALE: f32 = 15.0; // drive power that maps to a full pump/drain highlight.

// Each column listens for a harmonic series (fundamental + overtones), so a note whose
// fundamental matches the column lights it up while its harmonics don't smear across the
// grid. HARMONICS teeth, amplitude falling as 1/h^HARMONIC_FALLOFF.
const HARMONICS: usize = 6;
const HARMONIC_FALLOFF: f32 = 0.7;

pub struct Resonators {
    sample_rate: f32,

    // Per-column pitch centres and per-cell natural frequencies.
    col_freq: [f32; COLS],
    omega: [f32; ROWS],

    // Per-cell oscillator state (index = row * COLS + col).
    x: [f32; CELLS],
    v: [f32; CELLS],
    glow: [f32; CELLS],
    pump: [f32; CELLS], // signed drive power: >0 pumping (yellow), <0 draining (red)

    // Per-column Gaussian bin weights, built once we know the spectrum length.
    col_weights: Vec<Vec<f32>>, // [COLS][nbins]
    prev_spectrum: Vec<f32>,

    last_frame: Instant,
    frame: u64,
    log_telemetry: bool,

    // GPU resources.
    pipeline: Option<wgpu::RenderPipeline>,
    instance_buf: Option<wgpu::Buffer>,
    uniform_buf: Option<wgpu::Buffer>,
    bind_group: Option<wgpu::BindGroup>,
    instances: Vec<InstanceRaw>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct InstanceRaw {
    anchor: [f32; 2], // pixel coords
    bob: [f32; 2],    // pixel coords
    glow: f32,
    pump: f32, // signed, normalized to [-1, 1]
    _pad: [f32; 2],
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Uniforms {
    res: [f32; 2],
    _pad: [f32; 2],
}

impl Resonators {
    pub fn new(sample_rate: u32) -> Self {
        let mut col_freq = [0.0f32; COLS];
        for i in 0..COLS {
            let t = i as f32 / (COLS - 1) as f32;
            col_freq[i] = F_LO * (F_HI / F_LO).powf(t);
        }

        let mut omega = [0.0f32; ROWS];
        for j in 0..ROWS {
            let t = j as f32 / (ROWS - 1) as f32;
            let period = T_FAST * (T_SLOW / T_FAST).powf(t);
            omega[j] = std::f32::consts::TAU / period;
        }

        Resonators {
            sample_rate: sample_rate as f32,
            col_freq,
            omega,
            x: [0.0; CELLS],
            v: [0.0; CELLS],
            glow: [0.0; CELLS],
            pump: [0.0; CELLS],
            col_weights: Vec::new(),
            prev_spectrum: Vec::new(),
            last_frame: Instant::now(),
            frame: 0,
            log_telemetry: std::env::var("KALLISTA_RES_LOG").is_ok(),
            pipeline: None,
            instance_buf: None,
            uniform_buf: None,
            bind_group: None,
            instances: vec![
                InstanceRaw {
                    anchor: [0.0, 0.0],
                    bob: [0.0, 0.0],
                    glow: 0.0,
                    pump: 0.0,
                    _pad: [0.0; 2],
                };
                CELLS
            ],
        }
    }

    /// Build the per-column harmonic-comb weight tables once the spectrum length is known.
    /// Each column i places Gaussian teeth at f_i, 2*f_i, 3*f_i, ... so it responds to a
    /// note whose *fundamental* is f_i (its overtones reinforce the same column).
    fn build_weights(&mut self, nbins: usize) {
        let mut weights = vec![vec![0.0f32; nbins]; COLS];
        let bin_hz = self.sample_rate / ((nbins - 1) as f32 * 2.0); // FFT_SIZE = (nbins-1)*2
        let nyquist = bin_hz * (nbins - 1) as f32;
        let sigma_bins = 1.5f32; // tooth width, in FFT bins
        for i in 0..COLS {
            let f0 = self.col_freq[i];
            let mut sum = 0.0f32;
            for h in 1..=HARMONICS {
                let hf = f0 * h as f32;
                if hf >= nyquist {
                    break;
                }
                let amp = 1.0 / (h as f32).powf(HARMONIC_FALLOFF);
                let center = hf / bin_hz;
                let lo = (center - 4.0 * sigma_bins).floor().max(1.0) as usize;
                let hi = ((center + 4.0 * sigma_bins).ceil() as usize).min(nbins - 1);
                for k in lo..=hi {
                    let d = (k as f32 - center) / sigma_bins;
                    let w = amp * (-0.5 * d * d).exp();
                    weights[i][k] += w;
                    sum += w;
                }
            }
            if sum > 1e-6 {
                for k in 0..nbins {
                    weights[i][k] /= sum;
                }
            }
        }
        self.col_weights = weights;
    }

    /// Compute per-column onset (half-wave rectified spectral flux) from the current spectrum.
    fn column_onsets(&mut self, spectrum: &[f32]) -> [f32; COLS] {
        let mut onsets = [0.0f32; COLS];
        let nbins = spectrum.len();
        if nbins == 0 {
            return onsets;
        }

        // (Re)build weights and prev buffer if the spectrum length changed.
        if self.col_weights.is_empty() || self.col_weights[0].len() != nbins {
            self.build_weights(nbins);
            self.prev_spectrum = vec![0.0; nbins];
        }

        // Weighted spectral flux per column. Uses raw magnitudes (like the global onset);
        // the column weights sum to 1, so this is the mean positive flux across the band.
        for i in 0..COLS {
            let w = &self.col_weights[i];
            let mut acc = 0.0f32;
            for k in 1..nbins {
                let diff = spectrum[k] - self.prev_spectrum[k];
                if diff > 0.0 {
                    acc += w[k] * diff;
                }
            }
            onsets[i] = acc;
        }

        // Store current spectrum as previous for the next frame's flux.
        self.prev_spectrum.clear();
        self.prev_spectrum.extend_from_slice(spectrum);

        onsets
    }
}

impl Exhibit for Resonators {
    fn title(&self) -> &str {
        "Chelys · Resonators"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        let instance_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("resonators_instances"),
            size: (std::mem::size_of::<InstanceRaw>() * CELLS) as u64,
            usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("resonators_uniforms"),
            size: std::mem::size_of::<Uniforms>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let bind_group_layout =
            device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("resonators_bgl"),
                entries: &[wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                }],
            });

        let bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("resonators_bind_group"),
            layout: &bind_group_layout,
            entries: &[wgpu::BindGroupEntry {
                binding: 0,
                resource: uniform_buf.as_entire_binding(),
            }],
        });

        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("resonators_pl"),
            bind_group_layouts: &[&bind_group_layout],
            push_constant_ranges: &[],
        });

        let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("resonators_shader"),
            source: wgpu::ShaderSource::Wgsl(SHADER_SOURCE.into()),
        });

        let instance_layout = wgpu::VertexBufferLayout {
            array_stride: std::mem::size_of::<InstanceRaw>() as u64,
            step_mode: wgpu::VertexStepMode::Instance,
            attributes: &[
                wgpu::VertexAttribute {
                    format: wgpu::VertexFormat::Float32x2,
                    offset: 0,
                    shader_location: 0,
                },
                wgpu::VertexAttribute {
                    format: wgpu::VertexFormat::Float32x2,
                    offset: 8,
                    shader_location: 1,
                },
                wgpu::VertexAttribute {
                    format: wgpu::VertexFormat::Float32,
                    offset: 16,
                    shader_location: 2,
                },
                wgpu::VertexAttribute {
                    format: wgpu::VertexFormat::Float32,
                    offset: 20,
                    shader_location: 3,
                },
            ],
        };

        // Additive blending: everything glows on a near-black ground.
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

        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("resonators_pipeline"),
            layout: Some(&pipeline_layout),
            vertex: wgpu::VertexState {
                module: &shader,
                entry_point: Some("vs_main"),
                buffers: &[instance_layout],
                compilation_options: Default::default(),
            },
            fragment: Some(wgpu::FragmentState {
                module: &shader,
                entry_point: Some("fs_main"),
                targets: &[Some(wgpu::ColorTargetState {
                    format: ctx.format(),
                    blend: Some(blend),
                    write_mask: wgpu::ColorWrites::ALL,
                })],
                compilation_options: Default::default(),
            }),
            primitive: wgpu::PrimitiveState {
                topology: wgpu::PrimitiveTopology::TriangleList,
                ..Default::default()
            },
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            multiview: None,
            cache: None,
        });

        self.instance_buf = Some(instance_buf);
        self.uniform_buf = Some(uniform_buf);
        self.bind_group = Some(bind_group);
        self.pipeline = Some(pipeline);
    }

    fn resize(&mut self, _ctx: &GpuContext, _width: u32, _height: u32) {
        // Grid is laid out from the current resolution each frame; nothing to rebuild.
    }

    fn render(&mut self, ctx: &GpuContext, features: &AudioFeatures, spectrum: &[f32]) {
        // --- Timestep ---
        let now = Instant::now();
        let mut dt = now.duration_since(self.last_frame).as_secs_f32();
        self.last_frame = now;
        // Clamp dt to keep the integrator stable across hitches (e.g. window drags).
        dt = dt.clamp(0.0, 1.0 / 30.0);

        // --- Per-column attack strength ---
        let onsets = self.column_onsets(spectrum);

        // --- Integrate the pendulums ---
        let damp = 2.0 / DAMP_TAU;
        let pump_decay = (-dt / 0.3).exp(); // highlight fades over ~0.3 s
        for j in 0..ROWS {
            let w = self.omega[j];
            let w2 = w * w;
            for i in 0..COLS {
                let idx = j * COLS + i;
                let drive = DRIVE_GAIN * onsets[i];

                // Instantaneous power the drive delivers: F is along +x, so the work rate
                // is drive * v. Positive => in phase (pumping), negative => draining. Capture
                // the signed peak while an attack is active, then let it fade.
                let power = drive * self.v[idx];
                if power.abs() > self.pump[idx].abs() {
                    self.pump[idx] = power;
                } else {
                    self.pump[idx] *= pump_decay;
                }

                let a = -w2 * self.x[idx] - damp * self.v[idx] + drive;
                self.v[idx] += a * dt;
                self.x[idx] += self.v[idx] * dt;
                // Safety clamps against numerical runaway.
                self.v[idx] = self.v[idx].clamp(-500.0, 500.0);
                self.x[idx] = self.x[idx].clamp(-50.0, 50.0);

                // Swing amplitude envelope (energy readout) -> glow, smoothed.
                let amp = (self.x[idx] * self.x[idx] + (self.v[idx] / w) * (self.v[idx] / w)).sqrt();
                let target = (amp / GLOW_SCALE).tanh();
                self.glow[idx] += (target - self.glow[idx]) * (1.0 - (-dt * 8.0).exp());
            }
        }

        // --- Telemetry: log the whole signal chain a couple of times a second ---
        self.frame += 1;
        if self.log_telemetry && self.frame % 30 == 0 {
            let spec_len = spectrum.len();
            let spec_peak = spectrum.iter().cloned().fold(0.0f32, f32::max);
            let mut onset_peak = 0.0f32;
            let mut onset_col = 0usize;
            for (c, &o) in onsets.iter().enumerate() {
                if o > onset_peak {
                    onset_peak = o;
                    onset_col = c;
                }
            }
            let x_peak = self.x.iter().cloned().fold(0.0f32, |m, v| m.max(v.abs()));
            let glow_peak = self.glow.iter().cloned().fold(0.0f32, f32::max);
            log::info!(
                target: "resonators",
                "rms={:.4} gonset={:.4} | spec_len={} spec_peak={:.4} | col_onset_peak={:.5}@col{} | x_peak={:.4} glow_peak={:.4}",
                features.rms, features.onset, spec_len, spec_peak, onset_peak, onset_col, x_peak, glow_peak
            );
        }

        // --- Lay out the grid in pixels and build instances ---
        let width = ctx.width() as f32;
        let height = ctx.height() as f32;
        let cell_w = width / COLS as f32;
        let cell_h = height / ROWS as f32;
        let arm = cell_h * 0.42; // pendulum length in pixels

        for j in 0..ROWS {
            for i in 0..COLS {
                let idx = j * COLS + i;
                let anchor_x = (i as f32 + 0.5) * cell_w;
                let anchor_y = j as f32 * cell_h + cell_h * 0.30;

                let theta = THETA_MAX * (self.x[idx] / X_SCALE).tanh();
                // Pixel y increases downward, so the bob hangs at +cos below the anchor.
                let bob_x = anchor_x + arm * theta.sin();
                let bob_y = anchor_y + arm * theta.cos();

                self.instances[idx] = InstanceRaw {
                    anchor: [anchor_x, anchor_y],
                    bob: [bob_x, bob_y],
                    glow: self.glow[idx],
                    pump: (self.pump[idx] / PUMP_SCALE).tanh(),
                    _pad: [0.0; 2],
                };
            }
        }

        ctx.queue.write_buffer(
            self.instance_buf.as_ref().unwrap(),
            0,
            bytemuck::cast_slice(&self.instances),
        );

        let uniforms = Uniforms {
            res: [width, height],
            _pad: [0.0; 2],
        };
        ctx.queue.write_buffer(
            self.uniform_buf.as_ref().unwrap(),
            0,
            bytemuck::bytes_of(&uniforms),
        );

        // --- Render ---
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
                label: Some("resonators_encoder"),
            });

        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("resonators_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: 0.015,
                            g: 0.015,
                            b: 0.025,
                            a: 1.0,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                ..Default::default()
            });
            rpass.set_pipeline(self.pipeline.as_ref().unwrap());
            rpass.set_bind_group(0, self.bind_group.as_ref().unwrap(), &[]);
            rpass.set_vertex_buffer(0, self.instance_buf.as_ref().unwrap().slice(..));
            // 18 vertices per instance: 6 string + 6 bob + 6 anchor dot.
            rpass.draw(0..18, 0..CELLS as u32);
        }

        ctx.queue.submit(std::iter::once(encoder.finish()));
        output.present();
    }
}

const SHADER_SOURCE: &str = r#"
struct Uniforms {
    res: vec2<f32>,
    _pad: vec2<f32>,
};
@group(0) @binding(0) var<uniform> u: Uniforms;

struct Instance {
    @location(0) anchor: vec2<f32>,
    @location(1) bob: vec2<f32>,
    @location(2) glow: f32,
    @location(3) pump: f32,
};

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) kind: f32,       // 0 = string, 1 = bob, 2 = anchor
    @location(1) local: vec2<f32>, // disc-local coords in [-1,1] for bob/anchor
    @location(2) glow: f32,
    @location(3) pump: f32,        // signed pump/drain, normalized [-1,1]
};

const STRING_W: f32 = 2.0;   // string half-width in px
const BOB_R: f32 = 13.0;     // bob halo radius in px
const ANCHOR_R: f32 = 4.0;   // anchor dot radius in px

fn px_to_ndc(p: vec2<f32>) -> vec4<f32> {
    let n = vec2(p.x / u.res.x * 2.0 - 1.0, 1.0 - p.y / u.res.y * 2.0);
    return vec4(n, 0.0, 1.0);
}

@vertex
fn vs_main(@builtin(vertex_index) vi: u32, inst: Instance) -> VsOut {
    var out: VsOut;
    out.glow = inst.glow;
    out.pump = inst.pump;

    // Two triangles worth of unit-quad corners.
    var quad = array<vec2<f32>, 6>(
        vec2(-1.0, -1.0), vec2( 1.0, -1.0), vec2(-1.0,  1.0),
        vec2(-1.0,  1.0), vec2( 1.0, -1.0), vec2( 1.0,  1.0),
    );

    if (vi < 6u) {
        // String: a thin quad from anchor to bob.
        out.kind = 0.0;
        out.local = vec2(0.0, 0.0);
        let c = quad[vi];
        let dir = normalize(inst.bob - inst.anchor + vec2(1e-5, 0.0));
        let nrm = vec2(-dir.y, dir.x);
        let along = (c.y * 0.5 + 0.5); // 0 at anchor, 1 at bob
        let base = mix(inst.anchor, inst.bob, along);
        let p = base + nrm * (c.x * STRING_W);
        out.pos = px_to_ndc(p);
    } else if (vi < 12u) {
        // Bob: a quad centred on the bob; fragment draws a soft disc.
        out.kind = 1.0;
        let c = quad[vi - 6u];
        out.local = c;
        let p = inst.bob + c * BOB_R;
        out.pos = px_to_ndc(p);
    } else {
        // Anchor: a small faint dot.
        out.kind = 2.0;
        let c = quad[vi - 12u];
        out.local = c;
        let p = inst.anchor + c * ANCHOR_R;
        out.pos = px_to_ndc(p);
    }
    return out;
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    if (in.kind < 0.5) {
        // String: dim, brightening slightly with the pendulum's energy.
        let c = vec3(0.18, 0.20, 0.26) * (0.5 + 0.8 * in.glow);
        return vec4(c, 0.5);
    } else if (in.kind < 1.5) {
        // Bob: warm disc with a bright core and a soft halo.
        let d = length(in.local);
        if (d > 1.0) { discard; }
        let core = smoothstep(0.55, 0.0, d);
        let halo = smoothstep(1.0, 0.0, d) * 0.45;
        let intensity = core + halo;
        let rest = vec3(0.20, 0.24, 0.34);           // calm colour at rest
        let hot = vec3(1.0, 0.62, 0.28);             // warm when swinging
        var col = mix(rest, hot, in.glow) * intensity;

        // Pump/drain highlight: yellow when an impulse adds energy (in phase),
        // red when it removes energy (out of phase). Fades over ~0.3 s.
        let yellow = vec3(1.0, 0.92, 0.25);
        let red = vec3(1.0, 0.16, 0.10);
        let mag = abs(in.pump);
        let hl = select(red, yellow, in.pump > 0.0);
        col += hl * mag * (0.6 + 0.8 * intensity);

        let a = (0.10 + 0.90 * in.glow) * intensity + 0.7 * mag * intensity;
        return vec4(col, a);
    } else {
        // Anchor: a faint fixed dot.
        let d = length(in.local);
        if (d > 1.0) { discard; }
        let g = smoothstep(1.0, 0.0, d);
        return vec4(vec3(0.25, 0.27, 0.33) * g, 0.5 * g);
    }
}
"#;
