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

// Density-grid resolution for the O(N) inter-grain repulsion (models grain volume, so a
// nodal line has finite capacity and can't swallow all the sand).
const GRID: u32 = 256;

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

    // Live, key-controlled parameters.
    repulsion: f32,
    world: u32, // 0 = bounded, 1 = toroidal
    want_reset: bool,
    want_screenshot: bool,
    shot_index: u32,
    capture: Option<chelys_core::capture::FrameCapture>,
    capture_pending: bool,

    // GPU resources.
    particle_buf: Option<wgpu::Buffer>,
    density_buf: Option<wgpu::Buffer>,
    uniform_buf: Option<wgpu::Buffer>,
    clear_pipeline: Option<wgpu::ComputePipeline>,
    deposit_pipeline: Option<wgpu::ComputePipeline>,
    update_pipeline: Option<wgpu::ComputePipeline>,
    render_pipeline: Option<wgpu::RenderPipeline>,
    compute_bg: Option<wgpu::BindGroup>,
    render_bg: Option<wgpu::BindGroup>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Params {
    mode: f32,
    repulsion: f32,
    drive: f32,
    jitter: f32,
    dt: f32,
    damping: f32,
    time: f32,
    world: f32, // 0 = square bounded plate, 1 = toroidal plate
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
            repulsion: 0.05,
            world: 1, // start toroidal
            want_reset: false,
            want_screenshot: false,
            shot_index: 0,
            capture: None,
            capture_pending: false,
            particle_buf: None,
            density_buf: None,
            uniform_buf: None,
            clear_pipeline: None,
            deposit_pipeline: None,
            update_pipeline: None,
            render_pipeline: None,
            compute_bg: None,
            render_bg: None,
        }
    }

    fn mode_from_hz(&self, hz: f32) -> f32 {
        let t = ((hz.ln() - F_MIN.ln()) / (F_MAX.ln() - F_MIN.ln())).clamp(0.0, 1.0);
        MODE_MIN + t * (MODE_MAX - MODE_MIN)
    }

    /// Re-scatter all the sand (requested by the R key).
    pub fn reset(&mut self) {
        self.want_reset = true;
    }

    /// Save a PNG of the next frame (requested by the Space key).
    pub fn request_screenshot(&mut self) {
        self.want_screenshot = true;
    }

    /// Toggle between the square bounded plate and the toroidal plate (T key).
    pub fn toggle_world(&mut self) {
        self.world = 1 - self.world;
        let name = if self.world == 0 { "bounded" } else { "toroidal" };
        log::warn!(target: "chladni", "world = {name}");
    }

    /// Nudge the repulsion strength up or down ([ and ] keys). Bottoms out at zero.
    pub fn nudge_repulsion(&mut self, delta: f32) {
        self.repulsion = (self.repulsion + delta).clamp(0.0, 0.5);
        log::warn!(target: "chladni", "repulsion = {:.3}", self.repulsion);
    }

    /// Turn on the automated capture harness (a frame + a correlated CSV row every
    /// `interval` seconds).
    pub fn enable_capture(&mut self, interval: f32) {
        self.capture = chelys_core::capture::FrameCapture::new(
            "chladni",
            interval,
            "index,file,t_sec,rms,dominant_hz,mode,drive",
        );
    }

    /// Regenerate random particle positions and upload them.
    fn do_reset(&mut self, ctx: &GpuContext) {
        let mut init = Vec::<f32>::with_capacity(PARTICLES as usize * 4);
        let mut s: u32 = 0x9e37_79b9 ^ self.frame.wrapping_mul(2654435761);
        let mut next = || {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            (s & 0x00ff_ffff) as f32 / 0x0100_0000 as f32
        };
        for _ in 0..PARTICLES {
            init.push(next());
            init.push(next());
            init.push(0.0);
            init.push(0.0);
        }
        ctx.queue.write_buffer(
            self.particle_buf.as_ref().unwrap(),
            0,
            bytemuck::cast_slice(&init),
        );
    }

    /// Map the readback buffer and write it out as a PNG. Blocks briefly (screenshot only).
    fn save_screenshot(
        &mut self,
        ctx: &GpuContext,
        buf: &wgpu::Buffer,
        w: u32,
        h: u32,
        padded_bpr: u32,
    ) {
        let slice = buf.slice(..);
        let (tx, rx) = std::sync::mpsc::channel();
        slice.map_async(wgpu::MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        let _ = ctx.device.poll(wgpu::Maintain::Wait);
        if !matches!(rx.recv(), Ok(Ok(()))) {
            log::error!(target: "chladni", "screenshot buffer map failed");
            return;
        }

        let data = slice.get_mapped_range();
        let bgra = matches!(
            ctx.format(),
            wgpu::TextureFormat::Bgra8UnormSrgb | wgpu::TextureFormat::Bgra8Unorm
        );
        let mut rgba = vec![0u8; (w * h * 4) as usize];
        for y in 0..h as usize {
            let row_off = y * padded_bpr as usize;
            for x in 0..w as usize {
                let s = row_off + x * 4;
                let d = (y * w as usize + x) * 4;
                if bgra {
                    rgba[d] = data[s + 2];
                    rgba[d + 1] = data[s + 1];
                    rgba[d + 2] = data[s];
                    rgba[d + 3] = data[s + 3];
                } else {
                    rgba[d] = data[s];
                    rgba[d + 1] = data[s + 1];
                    rgba[d + 2] = data[s + 2];
                    rgba[d + 3] = data[s + 3];
                }
            }
        }
        drop(data);
        buf.unmap();

        let dir = std::path::PathBuf::from(
            std::env::var("KALLISTA_CAPTURES").unwrap_or_else(|_| "captures".into()),
        );
        let _ = std::fs::create_dir_all(&dir);
        let ts = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        self.shot_index += 1;
        let path = dir.join(format!("chladni_{ts}_{:03}.png", self.shot_index));

        let file = match std::fs::File::create(&path) {
            Ok(f) => f,
            Err(e) => {
                log::error!(target: "chladni", "cannot create {}: {e}", path.display());
                return;
            }
        };
        let mut enc = png::Encoder::new(std::io::BufWriter::new(file), w, h);
        enc.set_color(png::ColorType::Rgba);
        enc.set_depth(png::BitDepth::Eight);
        match enc.write_header().and_then(|mut wr| wr.write_image_data(&rgba)) {
            Ok(()) => log::warn!(target: "chladni", "saved screenshot: {}", path.display()),
            Err(e) => log::error!(target: "chladni", "png encode failed: {e}"),
        }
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

        // Density grid (atomic u32 counts), rebuilt every frame for the repulsion pass.
        let density_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("chladni_density"),
            size: (GRID * GRID) as u64 * std::mem::size_of::<u32>() as u64,
            usage: wgpu::BufferUsages::STORAGE,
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

        // Compute bind group: read-write particles + uniform + read-write density grid.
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
                wgpu::BindGroupLayoutEntry {
                    binding: 2,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: false },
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
                wgpu::BindGroupEntry {
                    binding: 2,
                    resource: density_buf.as_entire_binding(),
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
        let make_compute = |entry: &str, label: &str| {
            device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
                label: Some(label),
                layout: Some(&compute_layout),
                module: &compute_shader,
                entry_point: Some(entry),
                compilation_options: Default::default(),
                cache: None,
            })
        };
        let clear_pipeline = make_compute("cs_clear", "chladni_clear");
        let deposit_pipeline = make_compute("cs_deposit", "chladni_deposit");
        let update_pipeline = make_compute("cs_main", "chladni_update");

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
        self.density_buf = Some(density_buf);
        self.uniform_buf = Some(uniform_buf);
        self.clear_pipeline = Some(clear_pipeline);
        self.deposit_pipeline = Some(deposit_pipeline);
        self.update_pipeline = Some(update_pipeline);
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

        if self.want_reset {
            self.do_reset(ctx);
            self.want_reset = false;
        }

        // Dominant frequency -> target mode when the note is audible; otherwise hold the
        // figure. This is a raw, low-latency reading (the loudest partial over ~43 ms), more
        // physical than a decoded pitch: the plate simply follows whatever shakes it hardest.
        if features.rms > 0.008 && features.dominant_hz > 30.0 && features.dominant_hz < 1200.0 {
            self.target_mode = self.mode_from_hz(features.dominant_hz);
        }
        // Smooth toward the target, fast enough to follow bends (~50 ms).
        let k = 1.0 - (-dt / 0.05).exp();
        self.mode += (self.target_mode - self.mode) * k;

        // Attack shake envelope (decays over ~0.15 s).
        self.shake = (self.shake * (-dt / 0.15).exp()).max(features.onset * SHAKE_K);

        let drive = BASE_DRIVE + (features.rms * DRIVE_K).clamp(0.0, DRIVE_MAX);
        let jitter = JITTER_BASE + self.shake;

        // Capture harness: tick and mark this frame for a correlated capture.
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
        if self.log_telemetry && self.frame % 30 == 0 {
            log::info!(
                target: "chladni",
                "rms={:.4} dom={:.1}Hz | mode={:.2} drive={:.2} jitter={:.3}",
                features.rms, features.dominant_hz,
                self.mode, drive, jitter
            );
        }

        let params = Params {
            mode: self.mode,
            repulsion: self.repulsion,
            drive,
            jitter,
            dt,
            damping: DAMPING,
            time: 0.0,
            world: self.world as f32,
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

        // Compute: rebuild the density grid, then advance the sand.
        {
            let mut cpass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
                label: Some("chladni_compute_pass"),
                timestamp_writes: None,
            });
            cpass.set_bind_group(0, self.compute_bg.as_ref().unwrap(), &[]);
            let cell_groups = (GRID * GRID + 63) / 64;
            let part_groups = (PARTICLES + 63) / 64;
            // Clear the density grid.
            cpass.set_pipeline(self.clear_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(cell_groups, 1, 1);
            // Deposit each grain into its cell.
            cpass.set_pipeline(self.deposit_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(part_groups, 1, 1);
            // Advance grains (node drift + agitation + density repulsion).
            cpass.set_pipeline(self.update_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(part_groups, 1, 1);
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

        // Screenshot: copy the just-rendered frame into a readback buffer in the same submit.
        let shot = if self.want_screenshot {
            self.want_screenshot = false;
            let w = ctx.width();
            let h = ctx.height();
            let bpp = 4u32;
            let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT;
            let padded_bpr = ((w * bpp + align - 1) / align) * align;
            let buf = ctx.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("chladni_screenshot"),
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
                let mode = self.mode;
                if let Some(cap) = self.capture.as_mut() {
                    let (idx, name, path) = cap.next_path();
                    if chelys_core::capture::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                        let row = format!(
                            "{idx},{name},{:.2},{:.4},{:.1},{:.2},{:.2}",
                            cap.elapsed, features.rms, features.dominant_hz, mode, drive
                        );
                        cap.log_row(&row);
                    }
                }
            } else {
                self.save_screenshot(ctx, &buf, w, h, padded_bpr);
            }
        }

        output.present();
    }
}

const COMPUTE_SRC: &str = r#"
struct Params {
    mode: f32, repulsion: f32, drive: f32, jitter: f32,
    dt: f32, damping: f32, time: f32, world: f32,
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
@group(0) @binding(2) var<storage, read_write> density: array<atomic<u32>>;

const GRID: u32 = 256u;

fn cell_index(cx: i32, cy: i32) -> u32 {
    let g = i32(GRID);
    let wx = ((cx % g) + g) % g;
    let wy = ((cy % g) + g) % g;
    return u32(wy * g + wx);
}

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

// Zero the density grid.
@compute @workgroup_size(64)
fn cs_clear(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= GRID * GRID) { return; }
    atomicStore(&density[i], 0u);
}

// Deposit each grain into its density cell.
@compute @workgroup_size(64)
fn cs_deposit(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }
    let pos = particles[i].pos;
    let cx = i32(floor(pos.x * f32(GRID)));
    let cy = i32(floor(pos.y * f32(GRID)));
    atomicAdd(&density[cell_index(cx, cy)], 1u);
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }

    var p = particles[i];
    let x = p.pos.x;
    let y = p.pos.y;

    // Standing-wave field A and its gradient, chosen by world type.
    var a: f32;
    var da: vec2<f32>;
    if (P.world < 0.5) {
        // Square bounded plate: continuous half-wave field (nodes meet the free edges).
        let kx = 3.14159265 * P.mode;
        let ky = 3.14159265 * (P.mode + 1.0);
        a = cos(kx * x) * cos(ky * y) + cos(ky * x) * cos(kx * y);
        da = vec2<f32>(
            -kx * sin(kx * x) * cos(ky * y) - ky * sin(ky * x) * cos(kx * y),
            -ky * cos(kx * x) * sin(ky * y) - kx * cos(ky * x) * sin(kx * y),
        );
    } else {
        // Toroidal plate: cross-fade between integer modes so the field is seamless across
        // the wrap yet morphs smoothly as the pitch bends.
        let m = floor(P.mode);
        let f = P.mode - m;
        let g0 = field(m, x, y);
        let g1 = field(m + 1.0, x, y);
        a = mix(g0.x, g1.x, f);
        da = mix(g0.yz, g1.yz, f);
    }
    let grad = 2.0 * a * da; // gradient of A^2

    var vel = p.vel;
    // Drift toward nodes (down the A^2 gradient), scaled by how hard the plate is driven.
    vel -= P.drive * grad * P.dt;

    // Volume repulsion: push down the density gradient, away from crowding. This gives the
    // grains effective size so a nodal line has finite capacity -- once the deepest node
    // (the bright figure) packs full, the excess is pushed out to the shallower nodes,
    // keeping the whole figure populated instead of collapsing onto one attractor.
    let cx = i32(floor(x * f32(GRID)));
    let cy = i32(floor(y * f32(GRID)));
    let dl = f32(atomicLoad(&density[cell_index(cx - 1, cy)]));
    let dr = f32(atomicLoad(&density[cell_index(cx + 1, cy)]));
    let dd = f32(atomicLoad(&density[cell_index(cx, cy - 1)]));
    let du = f32(atomicLoad(&density[cell_index(cx, cy + 1)]));
    let dgrad = vec2<f32>(dr - dl, du - dd) * 0.5;
    vel -= P.repulsion * dgrad * P.dt;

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

    var pos = p.pos + vel * P.dt;
    if (P.world < 0.5) {
        // Square bounded plate: reflect at the edges, losing most of the energy.
        let rest = 0.35;
        if (pos.x < 0.0) { pos.x = -pos.x; vel.x = -vel.x * rest; }
        if (pos.x > 1.0) { pos.x = 2.0 - pos.x; vel.x = -vel.x * rest; }
        if (pos.y < 0.0) { pos.y = -pos.y; vel.y = -vel.y * rest; }
        if (pos.y > 1.0) { pos.y = 2.0 - pos.y; vel.y = -vel.y * rest; }
    } else {
        // Toroidal plate: wrap, so there are no corners at all.
        pos = fract(pos);
    }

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
    mode: f32, repulsion: f32, drive: f32, jitter: f32,
    dt: f32, damping: f32, time: f32, world: f32,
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
