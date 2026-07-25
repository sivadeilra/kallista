//! Spectral Plate exhibit: a Chladni plate driven by the whole spectrum.
//!
//! Pipeline each frame (all on the GPU except the tiny weight upload):
//!   1. Weights: for each plate mode (m,n) we look up how much energy the sound has near
//!      that mode's resonant frequency f_mn (from the low-latency band snapshot). A small
//!      MODE_DIM x MODE_DIM array of weights is uploaded.
//!   2. Field pass: a compute shader builds the vibration-energy field
//!         V(x,y) = sum_{m,n} w_mn * cos^2(2*pi*m*x) * cos^2(2*pi*n*y)
//!      into an R32Float texture (the plate is a torus, so the field is periodic).
//!   3. Density passes: bin grains into a grid (for volume repulsion).
//!   4. Grain pass: each grain drifts down grad(V) toward the quiet regions, is agitated in
//!      proportion to the local V (loud/vibrating spots throw sand), feels the density
//!      repulsion (grain volume), settles with friction, and wraps on the torus.
//!
//! Timbre sculpts the figure; as a note's spectrum evolves, the figure breathes.

use std::time::Instant;

use chelys_core::bridge::{AudioFeatures, NUM_BANDS};
use chelys_core::gpu::{Exhibit, GpuContext};

const PARTICLES: u32 = 400_000;
const GRID: u32 = 256; // density grid for volume repulsion
const FIELD: u32 = 512; // vibration-field texture resolution
const MODE_DIM: u32 = 8; // MODE_DIM^2 plate modes

// Mode (m,n) resonant frequency f_mn = F0 * (m^2 + LAMBDA*n^2). LAMBDA != 1 breaks the
// (m,n)/(n,m) degeneracy so the figure isn't forced into rigid 4-fold symmetry.
const F0: f32 = 25.0;
const LAMBDA: f32 = 1.37;
const BAND_LO_HZ: f32 = 40.0;
const BAND_HI_HZ: f32 = 8000.0;

// Grain dynamics (tune by feel).
const DAMPING: f32 = 4.0;
const JITTER_BASE: f32 = 0.02;
const SHAKE_K: f32 = 3.0; // onset -> shake burst
// Loudness -> drive vigor (timbre sets the figure's *shape*, loudness sets how hard it forms).
const BASE_DRIVE: f32 = 0.15;
const DRIVE_K: f32 = 8.0;
// Compress the weights so quieter harmonics still contribute: without this the loudest mode
// dominates and the figure collapses to one mode's regular grid. GAMMA < 1 lifts the rest so
// several modes interfere into organic, timbre-specific figures.
const GAMMA: f32 = 0.45;

pub struct SpectralPlate {
    mode_freq: Vec<f32>,      // f_mn for each mode (len MODE_DIM^2)
    weights: Vec<f32>,        // smoothed per-mode weights (len MODE_DIM^2)
    shake: f32,
    last_frame: Instant,
    frame: u32,
    log_telemetry: bool,

    repulsion: f32,
    want_reset: bool,
    want_screenshot: bool,
    shot_index: u32,
    capture: Option<Capture>,
    capture_pending: bool,

    particle_buf: Option<wgpu::Buffer>,
    density_buf: Option<wgpu::Buffer>,
    weight_buf: Option<wgpu::Buffer>,
    phase_buf: Option<wgpu::Buffer>,
    uniform_buf: Option<wgpu::Buffer>,
    field_tex: Option<wgpu::Texture>,
    field_view: Option<wgpu::TextureView>,

    field_pipeline: Option<wgpu::ComputePipeline>,
    clear_pipeline: Option<wgpu::ComputePipeline>,
    deposit_pipeline: Option<wgpu::ComputePipeline>,
    update_pipeline: Option<wgpu::ComputePipeline>,
    render_pipeline: Option<wgpu::RenderPipeline>,

    field_bg: Option<wgpu::BindGroup>,
    grain_bg: Option<wgpu::BindGroup>,
    render_bg: Option<wgpu::BindGroup>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Params {
    res: [f32; 2],
    dt: f32,
    damping: f32,
    repulsion: f32,
    drive: f32,
    jitter: f32,
    field_size: f32,
    mode_dim: u32,
    frame: u32,
    count: u32,
    grid: u32,
}

/// Automated capture harness: every `interval` seconds, save a numbered frame and append a
/// CSV row correlating it with the audio features, all in one timestamped run folder.
struct Capture {
    interval: f32,
    timer: f32,
    elapsed: f32,
    dir: std::path::PathBuf,
    log: std::fs::File,
    index: u32,
}

impl SpectralPlate {
    pub fn new(_sample_rate: u32) -> Self {
        let mut mode_freq = Vec::with_capacity((MODE_DIM * MODE_DIM) as usize);
        for m in 1..=MODE_DIM {
            for n in 1..=MODE_DIM {
                mode_freq.push(F0 * ((m * m) as f32 + LAMBDA * (n * n) as f32));
            }
        }
        SpectralPlate {
            mode_freq,
            weights: vec![0.0; (MODE_DIM * MODE_DIM) as usize],
            shake: 0.0,
            last_frame: Instant::now(),
            frame: 0,
            log_telemetry: std::env::var("KALLISTA_PLATE_LOG").is_ok(),
            repulsion: 0.05,
            want_reset: false,
            want_screenshot: false,
            shot_index: 0,
            capture: None,
            capture_pending: false,
            particle_buf: None,
            density_buf: None,
            weight_buf: None,
            phase_buf: None,
            uniform_buf: None,
            field_tex: None,
            field_view: None,
            field_pipeline: None,
            clear_pipeline: None,
            deposit_pipeline: None,
            update_pipeline: None,
            render_pipeline: None,
            field_bg: None,
            grain_bg: None,
            render_bg: None,
        }
    }

    pub fn reset(&mut self) {
        self.want_reset = true;
    }
    pub fn request_screenshot(&mut self) {
        self.want_screenshot = true;
    }
    pub fn nudge_repulsion(&mut self, delta: f32) {
        self.repulsion = (self.repulsion + delta).clamp(0.0, 0.5);
        log::warn!(target: "plate", "repulsion = {:.3}", self.repulsion);
    }

    /// Turn on the automated capture harness (a frame + a correlated CSV row every
    /// `interval` seconds, into a fresh timestamped run folder).
    pub fn enable_capture(&mut self, interval: f32) {
        use std::io::Write;
        let base = std::env::var("KALLISTA_CAPTURES").unwrap_or_else(|_| "captures".into());
        let ts = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let dir = std::path::PathBuf::from(base).join(format!("plate_run_{ts}"));
        if let Err(e) = std::fs::create_dir_all(&dir) {
            log::error!(target: "plate", "cannot create capture dir {}: {e}", dir.display());
            return;
        }
        let mut log = match std::fs::File::create(dir.join("capture_log.csv")) {
            Ok(f) => f,
            Err(e) => {
                log::error!(target: "plate", "cannot create capture log: {e}");
                return;
            }
        };
        let _ = writeln!(log, "index,file,t_sec,rms,onset,w_max,w_sum");
        log::warn!(target: "plate", "capture run -> {} (every {:.1}s)", dir.display(), interval);
        self.capture = Some(Capture {
            interval,
            timer: 0.0,
            elapsed: 0.0,
            dir,
            log,
            index: 0,
        });
    }

    /// Map the band snapshot onto per-mode weights. The weights are *normalized* to the
    /// spectral shape (relative harmonic content = timbre), so loudness doesn't just scale
    /// the same figure -- a brighter tone genuinely reshapes it. Held steady when quiet.
    fn update_weights(&mut self, bands: &[f32; NUM_BANDS], rms: f32, dt: f32) {
        if rms < 0.01 {
            return; // hold the current figure through silence
        }
        let ln_lo = BAND_LO_HZ.ln();
        let ln_hi = BAND_HI_HZ.ln();
        let n = self.mode_freq.len();
        let mut peak = 1e-6f32;
        let mut raw = [0.0f32; (MODE_DIM * MODE_DIM) as usize];
        for i in 0..n {
            let f = self.mode_freq[i];
            let t = ((f.ln() - ln_lo) / (ln_hi - ln_lo)).clamp(0.0, 1.0);
            let b = ((t * NUM_BANDS as f32) as usize).min(NUM_BANDS - 1);
            raw[i] = bands[b];
            if raw[i] > peak {
                peak = raw[i];
            }
        }
        let k = 1.0 - (-dt / 0.03).exp();
        for i in 0..n {
            let target = (raw[i] / peak).powf(GAMMA); // compressed spectral shape in 0..1
            self.weights[i] += (target - self.weights[i]) * k;
        }
    }

    fn do_reset(&mut self, ctx: &GpuContext) {
        let mut init = Vec::<f32>::with_capacity(PARTICLES as usize * 4);
        let mut s: u32 = 0x1357_9bdf ^ self.frame.wrapping_mul(2654435761);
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

    fn save_screenshot(&mut self, ctx: &GpuContext, buf: &wgpu::Buffer, w: u32, h: u32, padded_bpr: u32) {
        let dir = std::path::PathBuf::from(
            std::env::var("KALLISTA_CAPTURES").unwrap_or_else(|_| "captures".into()),
        );
        let _ = std::fs::create_dir_all(&dir);
        let ts = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        self.shot_index += 1;
        let path = dir.join(format!("plate_{ts}_{:03}.png", self.shot_index));
        if Self::write_png(ctx, buf, w, h, padded_bpr, &path) {
            log::warn!(target: "plate", "saved screenshot: {}", path.display());
        }
    }

    /// Map the readback buffer and write it out as a PNG at `path`. Blocks briefly.
    fn write_png(
        ctx: &GpuContext,
        buf: &wgpu::Buffer,
        w: u32,
        h: u32,
        padded_bpr: u32,
        path: &std::path::Path,
    ) -> bool {
        let slice = buf.slice(..);
        let (tx, rx) = std::sync::mpsc::channel();
        slice.map_async(wgpu::MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        let _ = ctx.device.poll(wgpu::Maintain::Wait);
        if !matches!(rx.recv(), Ok(Ok(()))) {
            log::error!(target: "plate", "screenshot buffer map failed");
            return false;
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

        let file = match std::fs::File::create(path) {
            Ok(f) => f,
            Err(e) => {
                log::error!(target: "plate", "cannot create {}: {e}", path.display());
                return false;
            }
        };
        let mut enc = png::Encoder::new(std::io::BufWriter::new(file), w, h);
        enc.set_color(png::ColorType::Rgba);
        enc.set_depth(png::BitDepth::Eight);
        match enc.write_header().and_then(|mut wr| wr.write_image_data(&rgba)) {
            Ok(()) => true,
            Err(e) => {
                log::error!(target: "plate", "png encode failed: {e}");
                false
            }
        }
    }
}

impl Exhibit for SpectralPlate {
    fn title(&self) -> &str {
        "Chelys · Spectral Plate"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        // Particle buffer, seeded with random positions.
        let mut init = Vec::<f32>::with_capacity(PARTICLES as usize * 4);
        let mut s: u32 = 0x2468_ace0;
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
        let particle_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("plate_particles"),
            size: (init.len() * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: true,
        });
        particle_buf
            .slice(..)
            .get_mapped_range_mut()
            .copy_from_slice(bytemuck::cast_slice(&init));
        particle_buf.unmap();

        let density_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("plate_density"),
            size: (GRID * GRID) as u64 * 4,
            usage: wgpu::BufferUsages::STORAGE,
            mapped_at_creation: false,
        });

        let weight_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("plate_weights"),
            size: (MODE_DIM * MODE_DIM) as u64 * 4,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        // Fixed random phase per mode (2 floats: x and y), so modes don't all line up and
        // the figure isn't forced into a rigid symmetric grid.
        let mut phases = Vec::<f32>::with_capacity((MODE_DIM * MODE_DIM) as usize * 2);
        let mut ps: u32 = 0x51ed_270b;
        let mut pnext = || {
            ps ^= ps << 13;
            ps ^= ps >> 17;
            ps ^= ps << 5;
            (ps & 0x00ff_ffff) as f32 / 0x0100_0000 as f32 * std::f32::consts::TAU
        };
        for _ in 0..(MODE_DIM * MODE_DIM) {
            phases.push(pnext());
            phases.push(pnext());
        }
        let phase_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("plate_phases"),
            size: (phases.len() * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        ctx.queue
            .write_buffer(&phase_buf, 0, bytemuck::cast_slice(&phases));

        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("plate_params"),
            size: std::mem::size_of::<Params>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        // Vibration-energy field texture (written by the field pass, read by grains).
        let field_tex = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("plate_field"),
            size: wgpu::Extent3d {
                width: FIELD,
                height: FIELD,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rg32Float,
            usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::TEXTURE_BINDING,
            view_formats: &[],
        });
        let field_view = field_tex.create_view(&wgpu::TextureViewDescriptor::default());

        let field_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("plate_field_shader"),
            source: wgpu::ShaderSource::Wgsl(FIELD_SRC.into()),
        });
        let grain_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("plate_grain_shader"),
            source: wgpu::ShaderSource::Wgsl(GRAIN_SRC.into()),
        });
        let render_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("plate_render_shader"),
            source: wgpu::ShaderSource::Wgsl(RENDER_SRC.into()),
        });

        // Field bind group layout: weights (ro), params, V (storage write).
        let field_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("plate_field_bgl"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage { read_only: true },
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
                    ty: wgpu::BindingType::StorageTexture {
                        access: wgpu::StorageTextureAccess::WriteOnly,
                        format: wgpu::TextureFormat::Rg32Float,
                        view_dimension: wgpu::TextureViewDimension::D2,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 3,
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

        // Grain bind group layout: particles (rw), params, density (rw), V (texture read).
        let grain_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("plate_grain_bgl"),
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
                wgpu::BindGroupLayoutEntry {
                    binding: 3,
                    visibility: wgpu::ShaderStages::COMPUTE,
                    ty: wgpu::BindingType::Texture {
                        sample_type: wgpu::TextureSampleType::Float { filterable: false },
                        view_dimension: wgpu::TextureViewDimension::D2,
                        multisampled: false,
                    },
                    count: None,
                },
            ],
        });

        // Render bind group layout: particles (ro, vertex) + params.
        let render_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("plate_render_bgl"),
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
                wgpu::BindGroupLayoutEntry {
                    binding: 2,
                    visibility: wgpu::ShaderStages::VERTEX,
                    ty: wgpu::BindingType::Texture {
                        sample_type: wgpu::TextureSampleType::Float { filterable: false },
                        view_dimension: wgpu::TextureViewDimension::D2,
                        multisampled: false,
                    },
                    count: None,
                },
            ],
        });

        let field_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("plate_field_bg"),
            layout: &field_bgl,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: weight_buf.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: uniform_buf.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 2,
                    resource: wgpu::BindingResource::TextureView(&field_view),
                },
                wgpu::BindGroupEntry {
                    binding: 3,
                    resource: phase_buf.as_entire_binding(),
                },
            ],
        });
        let grain_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("plate_grain_bg"),
            layout: &grain_bgl,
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
                wgpu::BindGroupEntry {
                    binding: 3,
                    resource: wgpu::BindingResource::TextureView(&field_view),
                },
            ],
        });
        let render_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("plate_render_bg"),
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
                wgpu::BindGroupEntry {
                    binding: 2,
                    resource: wgpu::BindingResource::TextureView(&field_view),
                },
            ],
        });

        let field_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("plate_field_pl"),
            bind_group_layouts: &[&field_bgl],
            push_constant_ranges: &[],
        });
        let field_pipeline = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some("plate_field"),
            layout: Some(&field_layout),
            module: &field_shader,
            entry_point: Some("cs_field"),
            compilation_options: Default::default(),
            cache: None,
        });

        let grain_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("plate_grain_pl"),
            bind_group_layouts: &[&grain_bgl],
            push_constant_ranges: &[],
        });
        let make_grain = |entry: &str, label: &str| {
            device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
                label: Some(label),
                layout: Some(&grain_layout),
                module: &grain_shader,
                entry_point: Some(entry),
                compilation_options: Default::default(),
                cache: None,
            })
        };
        let clear_pipeline = make_grain("cs_clear", "plate_clear");
        let deposit_pipeline = make_grain("cs_deposit", "plate_deposit");
        let update_pipeline = make_grain("cs_update", "plate_update");

        let render_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("plate_render_pl"),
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
            label: Some("plate_render"),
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
        self.weight_buf = Some(weight_buf);
        self.phase_buf = Some(phase_buf);
        self.uniform_buf = Some(uniform_buf);
        self.field_tex = Some(field_tex);
        self.field_view = Some(field_view);
        self.field_pipeline = Some(field_pipeline);
        self.clear_pipeline = Some(clear_pipeline);
        self.deposit_pipeline = Some(deposit_pipeline);
        self.update_pipeline = Some(update_pipeline);
        self.render_pipeline = Some(render_pipeline);
        self.field_bg = Some(field_bg);
        self.grain_bg = Some(grain_bg);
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

        // Spectrum -> per-mode weights, then upload.
        self.update_weights(&features.bands, features.rms, dt);
        ctx.queue.write_buffer(
            self.weight_buf.as_ref().unwrap(),
            0,
            bytemuck::cast_slice(&self.weights),
        );

        // Attack shake.
        self.shake = (self.shake * (-dt / 0.15).exp()).max(features.onset * SHAKE_K);

        // Loudness sets the drive vigor; timbre (the weights) sets the figure shape.
        let drive = BASE_DRIVE + (features.rms * DRIVE_K).clamp(0.0, 6.0);

        // Telemetry snapshot (also used by the capture harness).
        let w_max = self.weights.iter().cloned().fold(0.0f32, f32::max);
        let w_sum: f32 = self.weights.iter().sum();

        // Capture harness: tick the timer and decide whether this frame is a capture frame.
        let mut do_capture = false;
        if let Some(cap) = self.capture.as_mut() {
            cap.timer += dt;
            cap.elapsed += dt;
            if cap.timer >= cap.interval {
                cap.timer = 0.0;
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
                target: "plate",
                "rms={:.4} onset={:.4} | w_max={:.4} w_sum={:.4} shake={:.3} repel={:.3}",
                features.rms, features.onset, w_max, w_sum, self.shake, self.repulsion
            );
        }

        let params = Params {
            res: [ctx.width() as f32, ctx.height() as f32],
            dt,
            damping: DAMPING,
            repulsion: self.repulsion,
            drive,
            jitter: JITTER_BASE + self.shake,
            field_size: FIELD as f32,
            mode_dim: MODE_DIM,
            frame: self.frame,
            count: PARTICLES,
            grid: GRID,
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
                label: Some("plate_encoder"),
            });

        // Field pass.
        {
            let mut cpass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
                label: Some("plate_field_pass"),
                timestamp_writes: None,
            });
            cpass.set_pipeline(self.field_pipeline.as_ref().unwrap());
            cpass.set_bind_group(0, self.field_bg.as_ref().unwrap(), &[]);
            let g = (FIELD + 7) / 8;
            cpass.dispatch_workgroups(g, g, 1);
        }

        // Density + grain passes.
        {
            let mut cpass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
                label: Some("plate_grain_pass"),
                timestamp_writes: None,
            });
            cpass.set_bind_group(0, self.grain_bg.as_ref().unwrap(), &[]);
            let cell_groups = (GRID * GRID + 63) / 64;
            let part_groups = (PARTICLES + 63) / 64;
            cpass.set_pipeline(self.clear_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(cell_groups, 1, 1);
            cpass.set_pipeline(self.deposit_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(part_groups, 1, 1);
            cpass.set_pipeline(self.update_pipeline.as_ref().unwrap());
            cpass.dispatch_workgroups(part_groups, 1, 1);
        }

        // Render.
        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("plate_render_pass"),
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

        let shot = if self.want_screenshot {
            self.want_screenshot = false;
            let w = ctx.width();
            let h = ctx.height();
            let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT;
            let padded_bpr = ((w * 4 + align - 1) / align) * align;
            let buf = ctx.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("plate_screenshot"),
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
                    use std::io::Write;
                    let idx = cap.index;
                    cap.index += 1;
                    let fname = format!("frame_{idx:04}.png");
                    let path = cap.dir.join(&fname);
                    if Self::write_png(ctx, &buf, w, h, padded_bpr, &path) {
                        let _ = writeln!(
                            cap.log,
                            "{idx},{fname},{:.2},{:.4},{:.4},{:.4},{:.4}",
                            cap.elapsed, features.rms, features.onset, w_max, w_sum
                        );
                        let _ = cap.log.flush();
                    }
                }
            } else {
                self.save_screenshot(ctx, &buf, w, h, padded_bpr);
            }
        }

        output.present();
    }
}

const FIELD_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    dt: f32, damping: f32,
    repulsion: f32, drive: f32, jitter: f32, field_size: f32,
    mode_dim: u32, frame: u32, count: u32, grid: u32,
};

@group(0) @binding(0) var<storage, read> weights: array<f32>;
@group(0) @binding(1) var<uniform> P: Params;
@group(0) @binding(2) var vfield: texture_storage_2d<rg32float, write>;
@group(0) @binding(3) var<storage, read> phases: array<vec2<f32>>;

const TAU: f32 = 6.28318530718;

@compute @workgroup_size(8, 8)
fn cs_field(@builtin(global_invocation_id) gid: vec3<u32>) {
    let fs = u32(P.field_size);
    if (gid.x >= fs || gid.y >= fs) { return; }
    let x = (f32(gid.x) + 0.5) / P.field_size;
    let y = (f32(gid.y) + 0.5) / P.field_size;

    let M = P.mode_dim;
    var v = 0.0;
    var best = 0.0;
    var best_f = 82.0;
    for (var m: u32 = 1u; m <= M; m = m + 1u) {
        for (var n: u32 = 1u; n <= M; n = n + 1u) {
            let idx = (m - 1u) * M + (n - 1u);
            let w = weights[idx];
            let ph = phases[idx];
            let cx = cos(TAU * f32(m) * x + ph.x);
            let cy = cos(TAU * f32(n) * y + ph.y);
            let contrib = w * cx * cx * cy * cy;
            v = v + contrib;
            if (contrib > best) {
                best = contrib;
                best_f = 25.0 * (f32(m) * f32(m) + 1.37 * f32(n) * f32(n));
            }
        }
    }
    // Hue = normalized log-frequency of the dominant mode here (a spatial timbre map).
    let hue = clamp((log(best_f) - log(40.0)) / (log(8000.0) - log(40.0)), 0.0, 1.0);
    textureStore(vfield, vec2<i32>(i32(gid.x), i32(gid.y)), vec4<f32>(v, hue, 0.0, 0.0));
}
"#;

const GRAIN_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    dt: f32, damping: f32,
    repulsion: f32, drive: f32, jitter: f32, field_size: f32,
    mode_dim: u32, frame: u32, count: u32, grid: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
};

@group(0) @binding(0) var<storage, read_write> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;
@group(0) @binding(2) var<storage, read_write> density: array<atomic<u32>>;
@group(0) @binding(3) var vfield: texture_2d<f32>;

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

fn cell_index(cx: i32, cy: i32) -> u32 {
    let g = i32(P.grid);
    let wx = ((cx % g) + g) % g;
    let wy = ((cy % g) + g) % g;
    return u32(wy * g + wx);
}

fn load_v(ix: i32, iy: i32) -> f32 {
    let fs = i32(P.field_size);
    let wx = ((ix % fs) + fs) % fs;
    let wy = ((iy % fs) + fs) % fs;
    return textureLoad(vfield, vec2<i32>(wx, wy), 0).x;
}

@compute @workgroup_size(64)
fn cs_clear(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.grid * P.grid) { return; }
    atomicStore(&density[i], 0u);
}

@compute @workgroup_size(64)
fn cs_deposit(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }
    let pos = particles[i].pos;
    let cx = i32(floor(pos.x * f32(P.grid)));
    let cy = i32(floor(pos.y * f32(P.grid)));
    atomicAdd(&density[cell_index(cx, cy)], 1u);
}

@compute @workgroup_size(64)
fn cs_update(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if (i >= P.count) { return; }
    var p = particles[i];
    let x = p.pos.x;
    let y = p.pos.y;

    // Sample the vibration field and its gradient (finite difference on the texture).
    let ix = i32(floor(x * P.field_size));
    let iy = i32(floor(y * P.field_size));
    let vc = load_v(ix, iy);
    let vl = load_v(ix - 1, iy);
    let vr = load_v(ix + 1, iy);
    let vd = load_v(ix, iy - 1);
    let vu = load_v(ix, iy + 1);
    // True spatial gradient (per unit length): scale the texel difference by the resolution.
    let gradv = vec2<f32>(vr - vl, vu - vd) * 0.5 * P.field_size;

    var vel = p.vel;
    // Drift toward the quiet regions (down the vibration gradient).
    vel -= P.drive * gradv * P.dt;

    // Volume repulsion (density gradient).
    let cx = i32(floor(x * f32(P.grid)));
    let cy = i32(floor(y * f32(P.grid)));
    let dl = f32(atomicLoad(&density[cell_index(cx - 1, cy)]));
    let dr = f32(atomicLoad(&density[cell_index(cx + 1, cy)]));
    let dd = f32(atomicLoad(&density[cell_index(cx, cy - 1)]));
    let du = f32(atomicLoad(&density[cell_index(cx, cy + 1)]));
    let dgrad = vec2<f32>(dr - dl, du - dd) * 0.5;
    vel -= P.repulsion * dgrad * P.dt;

    // Agitation proportional to the local vibration (loud spots throw sand) + attack shake.
    let agit = P.jitter + P.drive * vc * 0.5;
    let r1 = rand01(i * 2u + P.frame * 9781u) - 0.5;
    let r2 = rand01(i * 2u + 1u + P.frame * 9781u) - 0.5;
    vel += vec2<f32>(r1, r2) * agit * P.dt * 2.5;

    vel *= exp(-P.damping * P.dt);

    let sp = length(vel);
    let maxv = 0.45;
    if (sp > maxv) { vel *= maxv / sp; }

    // Toroidal wrap.
    var pos = fract(p.pos + vel * P.dt);

    if (length(vel) < 0.001) { vel = vec2<f32>(0.0, 0.0); }

    p.pos = pos;
    p.vel = vel;
    particles[i] = p;
}
"#;

const RENDER_SRC: &str = r#"
struct Params {
    res: vec2<f32>,
    dt: f32, damping: f32,
    repulsion: f32, drive: f32, jitter: f32, field_size: f32,
    mode_dim: u32, frame: u32, count: u32, grid: u32,
};

struct Particle {
    pos: vec2<f32>,
    vel: vec2<f32>,
};

@group(0) @binding(0) var<storage, read> particles: array<Particle>;
@group(0) @binding(1) var<uniform> P: Params;
@group(0) @binding(2) var vfield: texture_2d<f32>;

struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) speed: f32,
    @location(1) hue: f32,
};

@vertex
fn vs_main(@builtin(vertex_index) vi: u32) -> VsOut {
    let p = particles[vi];
    let res = P.res;
    let s = min(res.x, res.y);
    let px = (res.x - s) * 0.5 + p.pos.x * s;
    let py = (res.y - s) * 0.5 + p.pos.y * s;
    var out: VsOut;
    out.pos = vec4<f32>(px / res.x * 2.0 - 1.0, 1.0 - py / res.y * 2.0, 0.0, 1.0);
    out.speed = length(p.vel);
    // Local dominant-frequency hue, sampled from the field.
    let fs = i32(P.field_size);
    let ix = clamp(i32(floor(p.pos.x * P.field_size)), 0, fs - 1);
    let iy = clamp(i32(floor(p.pos.y * P.field_size)), 0, fs - 1);
    out.hue = textureLoad(vfield, vec2<i32>(ix, iy), 0).y;
    return out;
}

fn hsv2rgb(h: f32, s: f32, v: f32) -> vec3<f32> {
    let k = vec3<f32>(1.0, 2.0 / 3.0, 1.0 / 3.0);
    let p = abs(fract(vec3<f32>(h, h, h) + k) * 6.0 - vec3<f32>(3.0, 3.0, 3.0));
    let rgb = clamp(p - vec3<f32>(1.0, 1.0, 1.0), vec3<f32>(0.0), vec3<f32>(1.0));
    return v * mix(vec3<f32>(1.0, 1.0, 1.0), rgb, s);
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4<f32> {
    let settle = clamp(1.0 - in.speed * 3.0, 0.0, 1.0);
    // Low frequency -> deep blue, high -> warm red (a thermal timbre map).
    let h = 0.66 * (1.0 - in.hue);
    let col = hsv2rgb(h, 0.62, 1.0);
    let a = 0.06 + 0.16 * settle;
    return vec4<f32>(col, a);
}
"#;
