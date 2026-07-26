//! Ostinato visual: the tempogram as a living skyline.
//!
//! x maps to tempo (BPM_LO..BPM_HI). The height/glow of the curve at each x is how strongly the
//! player's onsets repeat at that period — a "rhythm spectrum". Markers show what the machine
//! locked onto (cyan) and the beat *you* have chosen with the octave control (gold), plus the
//! metrical relatives (half/double, faint) so the whole ladder is visible. No tempo is imposed;
//! the peak forms wherever you play and tracks you.

use std::time::Instant;

use chelys_core::bridge::AudioFeatures;
use chelys_core::gpu::{Exhibit, GpuContext};
use chelys_core::rhythm::{BPM_HI, BPM_LO};

pub struct Tempogram {
    last_frame: Instant,
    start: Instant,
    /// Player-chosen metrical level: reported beat = detected_bpm * octave_mult.
    octave_mult: f32,
    /// Smoothed marker positions (normalized x) for calm motion.
    det_x_s: f32,
    sel_x_s: f32,

    want_screenshot: bool,
    shot_index: u32,
    capture: Option<chelys_core::capture::FrameCapture>,
    capture_pending: bool,
    last_bpm: f32,

    tg_buf: Option<wgpu::Buffer>,
    tg_len: usize,
    uniform_buf: Option<wgpu::Buffer>,
    pipeline: Option<wgpu::RenderPipeline>,
    bind_group: Option<wgpu::BindGroup>,
    bind_layout: Option<wgpu::BindGroupLayout>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Params {
    res: [f32; 2],
    n_bins: u32,
    _p0: u32,
    sel_x: f32,
    det_x: f32,
    half_x: f32,
    double_x: f32,
    strength: f32,
    time: f32,
    det_bpm: f32,
    sel_bpm: f32,
}

const MAX_BINS: usize = 256;

fn bpm_to_x(bpm: f32) -> f32 {
    (bpm - BPM_LO) / (BPM_HI - BPM_LO)
}

impl Tempogram {
    pub fn new() -> Self {
        Tempogram {
            last_frame: Instant::now(),
            start: Instant::now(),
            octave_mult: 1.0,
            det_x_s: 0.5,
            sel_x_s: 0.5,
            want_screenshot: false,
            shot_index: 0,
            capture: None,
            capture_pending: false,
            last_bpm: 0.0,
            tg_buf: None,
            tg_len: 0,
            uniform_buf: None,
            pipeline: None,
            bind_group: None,
            bind_layout: None,
        }
    }

    pub fn request_screenshot(&mut self) {
        self.want_screenshot = true;
    }
    pub fn enable_capture(&mut self, interval: f32) {
        self.capture = chelys_core::capture::FrameCapture::new(
            "ostinato",
            interval,
            "index,file,t_sec,det_bpm,sel_bpm,strength",
        );
    }
    /// Halve the chosen metrical level (feel a slower beat).
    pub fn octave_down(&mut self) {
        self.octave_mult = (self.octave_mult * 0.5).max(0.125);
        log::info!("octave x{:.3}", self.octave_mult);
    }
    /// Double the chosen metrical level (feel a faster beat).
    pub fn octave_up(&mut self) {
        self.octave_mult = (self.octave_mult * 2.0).min(8.0);
        log::info!("octave x{:.3}", self.octave_mult);
    }
    pub fn reset(&mut self) {
        self.octave_mult = 1.0;
    }
}

impl Exhibit for Tempogram {
    fn title(&self) -> &str {
        "Chelys · Ostinato"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        let tg_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("ostinato_tempogram"),
            size: (MAX_BINS * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("ostinato_params"),
            size: std::mem::size_of::<Params>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("ostinato_shader"),
            source: wgpu::ShaderSource::Wgsl(SHADER_SRC.into()),
        });

        let bind_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("ostinato_bgl"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: true },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                },
            ],
        });
        let bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("ostinato_bg"),
            layout: &bind_layout,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: tg_buf.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: uniform_buf.as_entire_binding(),
                },
            ],
        });

        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("ostinato_pl"),
            bind_group_layouts: &[&bind_layout],
            push_constant_ranges: &[],
        });
        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("ostinato_pipeline"),
            layout: Some(&layout),
            vertex: wgpu::VertexState {
                module: &shader,
                entry_point: Some("vs_main"),
                buffers: &[],
                compilation_options: Default::default(),
            },
            fragment: Some(wgpu::FragmentState {
                module: &shader,
                entry_point: Some("fs_main"),
                targets: &[Some(wgpu::ColorTargetState {
                    format: ctx.format(),
                    blend: None,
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

        self.tg_buf = Some(tg_buf);
        self.uniform_buf = Some(uniform_buf);
        self.pipeline = Some(pipeline);
        self.bind_group = Some(bind_group);
        self.bind_layout = Some(bind_layout);
    }

    fn resize(&mut self, _ctx: &GpuContext, _w: u32, _h: u32) {}

    fn render(&mut self, ctx: &GpuContext, features: &AudioFeatures, tempogram: &[f32]) {
        let now = Instant::now();
        let mut dt = now.duration_since(self.last_frame).as_secs_f32();
        self.last_frame = now;
        dt = dt.clamp(0.0, 1.0 / 30.0);

        // Upload the tempogram (clamped to the buffer capacity).
        let n = tempogram.len().min(MAX_BINS);
        self.tg_len = n;
        if n > 0 {
            ctx.queue.write_buffer(
                self.tg_buf.as_ref().unwrap(),
                0,
                bytemuck::cast_slice(&tempogram[..n]),
            );
        }

        // Detected note-rate beat, and the beat the player has chosen via the octave control.
        let det_bpm = features.tempo_bpm;
        let sel_bpm = det_bpm * self.octave_mult;
        let det_x = bpm_to_x(det_bpm).clamp(0.0, 1.0);
        let sel_x = bpm_to_x(sel_bpm);
        // Smooth the markers so they glide rather than snap.
        let k = 1.0 - (-dt / 0.08).exp();
        if det_bpm > 0.0 {
            self.det_x_s += (det_x - self.det_x_s) * k;
        }
        if sel_bpm > 0.0 && (0.0..=1.0).contains(&sel_x) {
            self.sel_x_s += (sel_x - self.sel_x_s) * k;
        }
        let sel_x_disp = if (0.0..=1.0).contains(&sel_x) { self.sel_x_s } else { -1.0 };
        let half_x = {
            let x = bpm_to_x(sel_bpm * 0.5);
            if (0.0..=1.0).contains(&x) { x } else { -1.0 }
        };
        let double_x = {
            let x = bpm_to_x(sel_bpm * 2.0);
            if (0.0..=1.0).contains(&x) { x } else { -1.0 }
        };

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

        let params = Params {
            res: [ctx.width() as f32, ctx.height() as f32],
            n_bins: n as u32,
            _p0: 0,
            sel_x: sel_x_disp,
            det_x: if det_bpm > 0.0 { self.det_x_s } else { -1.0 },
            half_x,
            double_x,
            strength: features.tempo_strength,
            time: self.start.elapsed().as_secs_f32(),
            det_bpm,
            sel_bpm,
        };
        ctx.queue.write_buffer(
            self.uniform_buf.as_ref().unwrap(),
            0,
            bytemuck::bytes_of(&params),
        );
        self.last_bpm = sel_bpm;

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
                label: Some("ostinato_encoder"),
            });
        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("ostinato_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: 0.01,
                            g: 0.012,
                            b: 0.02,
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
            rpass.draw(0..3, 0..1);
        }

        let shot = if self.want_screenshot {
            self.want_screenshot = false;
            let w = ctx.width();
            let h = ctx.height();
            let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT;
            let padded_bpr = ((w * 4 + align - 1) / align) * align;
            let buf = ctx.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("ostinato_screenshot"),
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
                if let Some(cap) = self.capture.as_mut() {
                    let (idx, name, path) = cap.next_path();
                    if chelys_core::capture::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                        let row = format!(
                            "{idx},{name},{:.2},{:.1},{:.1},{:.3}",
                            cap.elapsed, det_bpm, sel_bpm, features.tempo_strength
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
                let path = dir.join(format!("ostinato_{ts}_{:03}.png", self.shot_index));
                if chelys_core::capture::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                    log::warn!(target: "ostinato", "saved screenshot: {}", path.display());
                }
            }
        }

        output.present();
    }
}

const SHADER_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    n_bins: u32,
    _p0: u32,
    sel_x: f32,
    det_x: f32,
    half_x: f32,
    double_x: f32,
    strength: f32,
    time: f32,
    det_bpm: f32,
    sel_bpm: f32,
};

@group(0) @binding(0) var<storage, read> tempogram: array<f32>;
@group(0) @binding(1) var<uniform> P: Params;

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) uv: vec2<f32>,
};

@vertex
fn vs_main(@builtin(vertex_index) vi: u32) -> VsOut {
    // Fullscreen triangle.
    var p = array<vec2<f32>, 3>(
        vec2<f32>(-1.0, -1.0),
        vec2<f32>(3.0, -1.0),
        vec2<f32>(-1.0, 3.0),
    );
    var out: VsOut;
    let c = p[vi];
    out.pos = vec4<f32>(c, 0.0, 1.0);
    out.uv = c * 0.5 + vec2<f32>(0.5, 0.5); // uv.y = 0 at the bottom
    return out;
}

fn sample_tg(x: f32) -> f32 {
    let n = P.n_bins;
    if (n < 2u) { return 0.0; }
    let fb = clamp(x, 0.0, 1.0) * f32(n - 1u);
    let b0 = u32(floor(fb));
    let b1 = min(b0 + 1u, n - 1u);
    let v = mix(tempogram[b0], tempogram[b1], fract(fb));
    // Light 3-tap spatial smoothing for a calmer skyline.
    let lo = select(b0 - 1u, 0u, b0 == 0u);
    let hi = min(b1 + 1u, n - 1u);
    return (v * 2.0 + tempogram[lo] + tempogram[hi]) * 0.25;
}

// A vertical marker line at normalized x = mx (skipped if mx < 0).
fn marker(x: f32, mx: f32, col: vec3<f32>, intensity: f32) -> vec3<f32> {
    if (mx < 0.0) { return vec3<f32>(0.0); }
    let d = abs(x - mx);
    let core = exp(-pow(d / 0.0016, 2.0));
    let glow = exp(-pow(d / 0.010, 2.0)) * 0.35;
    return col * intensity * (core + glow);
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    let x = in.uv.x;
    let y = in.uv.y;

    var col = vec3<f32>(0.01, 0.012, 0.02);

    // Faint tempo gridlines at labelled BPMs.
    let grid = array<f32, 7>(60.0, 80.0, 100.0, 120.0, 140.0, 160.0, 180.0);
    for (var i = 0; i < 7; i = i + 1) {
        let gx = (grid[i] - 50.0) / (200.0 - 50.0);
        let d = abs(x - gx);
        col += vec3<f32>(0.06, 0.08, 0.12) * exp(-pow(d / 0.0012, 2.0));
    }

    // The tempogram skyline.
    let v = clamp(sample_tg(x), 0.0, 1.0);
    let h = pow(v, 0.85) * 0.9; // a little gamma; leave headroom at the top
    if (y < h) {
        let t = y / max(h, 1e-4);
        let base = mix(vec3<f32>(0.10, 0.22, 0.42), vec3<f32>(0.35, 0.75, 1.0), t);
        col = mix(col, base, 0.92);
    }
    // Glow along the crest.
    let crest = exp(-pow((y - h) * 26.0, 2.0));
    col += vec3<f32>(0.35, 0.75, 1.0) * crest * (0.35 + 0.65 * v);

    // Metrical relatives of the chosen beat (faint amber), then the machine's raw peak (cyan),
    // then the chosen beat (gold), gently pulsing at its own rate and brightening with strength.
    col += marker(x, P.half_x, vec3<f32>(0.5, 0.42, 0.18), 0.22);
    col += marker(x, P.double_x, vec3<f32>(0.5, 0.42, 0.18), 0.22);
    col += marker(x, P.det_x, vec3<f32>(0.2, 0.85, 1.0), 0.5);
    let pulse = 0.65 + 0.35 * sin(P.time * 6.28318 * P.sel_bpm / 60.0);
    col += marker(x, P.sel_x, vec3<f32>(1.0, 0.82, 0.35), (0.45 + 0.55 * P.strength) * pulse);

    return vec4<f32>(col, 1.0);
}
"#;
