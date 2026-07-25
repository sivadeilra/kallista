//! Spectrograph exhibit: a smooth-scrolling sonogram.
//!
//! The texture is SPECTROGRAM_WIDTH pixels wide and SPECTROGRAM_HEIGHT pixels tall.
//! Each analysis frame writes one column (at the current write-head position) with
//! the log-frequency-mapped FFT magnitudes. The full-screen shader samples the texture
//! starting from the write head, so the newest data is always at the right edge.

use chelys_core::bridge::AudioFeatures;
use chelys_core::gpu::{Exhibit, GpuContext};

const SPECTROGRAM_WIDTH: u32 = 1024;
const SPECTROGRAM_HEIGHT: u32 = 512;

pub struct Spectrograph {
    pipeline: Option<wgpu::RenderPipeline>,
    texture: Option<wgpu::Texture>,
    texture_view: Option<wgpu::TextureView>,
    sampler: Option<wgpu::Sampler>,
    bind_group_layout: Option<wgpu::BindGroupLayout>,
    bind_group: Option<wgpu::BindGroup>,
    uniform_buf: Option<wgpu::Buffer>,
    write_col: u32,
    /// Staging buffer for one column of pixel data.
    column_data: Vec<u8>,
}

#[repr(C)]
#[derive(Copy, Clone, bytemuck::Pod, bytemuck::Zeroable)]
struct Uniforms {
    /// The write head position, normalized to [0, 1].
    write_head: f32,
    /// Current RMS level (for an optional level meter).
    rms: f32,
    _pad: [f32; 2],
}

impl Spectrograph {
    pub fn new() -> Self {
        Spectrograph {
            pipeline: None,
            texture: None,
            texture_view: None,
            sampler: None,
            bind_group_layout: None,
            bind_group: None,
            uniform_buf: None,
            write_col: 0,
            column_data: vec![0u8; (SPECTROGRAM_HEIGHT * 4) as usize],
        }
    }

    fn rebuild_bind_group(&mut self, device: &wgpu::Device) {
        if let (Some(layout), Some(view), Some(sampler), Some(ubuf)) = (
            &self.bind_group_layout,
            &self.texture_view,
            &self.sampler,
            &self.uniform_buf,
        ) {
            self.bind_group = Some(device.create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("spectrograph_bind_group"),
                layout,
                entries: &[
                    wgpu::BindGroupEntry {
                        binding: 0,
                        resource: wgpu::BindingResource::TextureView(view),
                    },
                    wgpu::BindGroupEntry {
                        binding: 1,
                        resource: wgpu::BindingResource::Sampler(sampler),
                    },
                    wgpu::BindGroupEntry {
                        binding: 2,
                        resource: ubuf.as_entire_binding(),
                    },
                ],
            }));
        }
    }
}

impl Exhibit for Spectrograph {
    fn title(&self) -> &str {
        "Chelys · Spectrograph"
    }

    fn initialize(&mut self, ctx: &GpuContext) {
        let device = &ctx.device;

        // Scrolling spectrogram texture (RGBA8, written one column at a time).
        let texture = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("spectrogram"),
            size: wgpu::Extent3d {
                width: SPECTROGRAM_WIDTH,
                height: SPECTROGRAM_HEIGHT,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rgba8UnormSrgb,
            usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
            view_formats: &[],
        });
        let texture_view = texture.create_view(&wgpu::TextureViewDescriptor::default());

        let sampler = device.create_sampler(&wgpu::SamplerDescriptor {
            label: Some("spectrogram_sampler"),
            address_mode_u: wgpu::AddressMode::Repeat,
            address_mode_v: wgpu::AddressMode::ClampToEdge,
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            ..Default::default()
        });

        let uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("spectrograph_uniforms"),
            size: std::mem::size_of::<Uniforms>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });

        let bind_group_layout =
            device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("spectrograph_bgl"),
                entries: &[
                    wgpu::BindGroupLayoutEntry {
                        binding: 0,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Texture {
                            sample_type: wgpu::TextureSampleType::Float { filterable: true },
                            view_dimension: wgpu::TextureViewDimension::D2,
                            multisampled: false,
                        },
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 1,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering),
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 2,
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

        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("spectrograph_pl"),
            bind_group_layouts: &[&bind_group_layout],
            push_constant_ranges: &[],
        });

        let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("spectrograph_shader"),
            source: wgpu::ShaderSource::Wgsl(SHADER_SOURCE.into()),
        });

        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("spectrograph_pipeline"),
            layout: Some(&pipeline_layout),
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
                    blend: Some(wgpu::BlendState::REPLACE),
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

        self.texture = Some(texture);
        self.texture_view = Some(texture_view);
        self.sampler = Some(sampler);
        self.uniform_buf = Some(uniform_buf);
        self.bind_group_layout = Some(bind_group_layout);
        self.pipeline = Some(pipeline);

        self.rebuild_bind_group(device);
    }

    fn resize(&mut self, _ctx: &GpuContext, _width: u32, _height: u32) {
        // The spectrogram texture is fixed size; the shader stretches it to fit.
    }

    fn render(
        &mut self,
        ctx: &GpuContext,
        features: &AudioFeatures,
        spectrum: &[f32],
    ) {
        // --- Write one column of spectrum data into the scrolling texture ---
        if !spectrum.is_empty() {
            let nbins = spectrum.len();

            // Normalize FFT magnitudes by window size so the dB scale is stable
            // regardless of FFT length (rustfft leaves output unnormalized).
            let norm = 2.0 / nbins as f32;

            // Map log-frequency to texture rows. Row 0 = bottom = low freq.
            for row in 0..SPECTROGRAM_HEIGHT {
                // Log-frequency mapping: map row [0, HEIGHT) to frequency bin.
                let t = row as f32 / SPECTROGRAM_HEIGHT as f32; // 0 at bottom, 1 at top
                // Map to log scale: bin = nbins^t (so bottom = bin 1, top = bin nbins).
                let bin_f = (nbins as f32).powf(t);
                let bin = (bin_f as usize).min(nbins - 1).max(1);

                // Magnitude to dB, then to 0..1 range.
                let mag = spectrum[bin] * norm;
                let db = if mag > 1e-10 {
                    20.0 * mag.log10()
                } else {
                    -120.0
                };
                // Map the useful signal band to 0..1. Below the noise floor stays black;
                // the ceiling leaves headroom so loud notes don't clip to pure white.
                const DB_FLOOR: f32 = -70.0;
                const DB_CEIL: f32 = -6.0;
                let mut val = ((db - DB_FLOOR) / (DB_CEIL - DB_FLOOR)).clamp(0.0, 1.0);
                // Gamma > 1 darkens the mid-tones, so only real energy glows.
                val = val.powf(1.8);

                // Warm palette: black → deep red → orange → yellow → white.
                let (r, g, b) = warm_palette(val);

                let offset = (row * 4) as usize;
                self.column_data[offset] = r;
                self.column_data[offset + 1] = g;
                self.column_data[offset + 2] = b;
                self.column_data[offset + 3] = 255;
            }

            ctx.queue.write_texture(
                wgpu::TexelCopyTextureInfo {
                    texture: self.texture.as_ref().unwrap(),
                    mip_level: 0,
                    origin: wgpu::Origin3d {
                        x: self.write_col,
                        y: 0,
                        z: 0,
                    },
                    aspect: wgpu::TextureAspect::All,
                },
                &self.column_data,
                wgpu::TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(4), // One pixel wide.
                    rows_per_image: Some(SPECTROGRAM_HEIGHT),
                },
                wgpu::Extent3d {
                    width: 1,
                    height: SPECTROGRAM_HEIGHT,
                    depth_or_array_layers: 1,
                },
            );

            self.write_col = (self.write_col + 1) % SPECTROGRAM_WIDTH;
        }

        // --- Update uniforms ---
        let uniforms = Uniforms {
            write_head: self.write_col as f32 / SPECTROGRAM_WIDTH as f32,
            rms: features.rms,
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
                label: Some("spectrograph_encoder"),
            });

        {
            let mut rpass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("spectrograph_pass"),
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
            rpass.set_pipeline(self.pipeline.as_ref().unwrap());
            rpass.set_bind_group(0, self.bind_group.as_ref().unwrap(), &[]);
            rpass.draw(0..6, 0..1); // Full-screen quad (two triangles, no vertex buffer).
        }

        ctx.queue.submit(std::iter::once(encoder.finish()));
        output.present();
    }
}

/// Black → deep red → orange → yellow → white.
fn warm_palette(t: f32) -> (u8, u8, u8) {
    let (r, g, b) = if t < 0.33 {
        let s = t / 0.33;
        (s * 0.6, 0.0, s * 0.05)
    } else if t < 0.66 {
        let s = (t - 0.33) / 0.33;
        (0.6 + s * 0.4, s * 0.5, 0.05 * (1.0 - s))
    } else {
        let s = (t - 0.66) / 0.34;
        (1.0, 0.5 + s * 0.5, s * 0.8)
    };
    (
        (r * 255.0) as u8,
        (g * 255.0) as u8,
        (b * 255.0) as u8,
    )
}

const SHADER_SOURCE: &str = r#"
struct Uniforms {
    write_head: f32,
    rms: f32,
    _pad: vec2<f32>,
};

@group(0) @binding(0) var spec_tex: texture_2d<f32>;
@group(0) @binding(1) var spec_sampler: sampler;
@group(0) @binding(2) var<uniform> u: Uniforms;

struct VertexOutput {
    @builtin(position) position: vec4<f32>,
    @location(0) uv: vec2<f32>,
};

// Full-screen triangle pair from vertex ID (no vertex buffer needed).
@vertex
fn vs_main(@builtin(vertex_index) vi: u32) -> VertexOutput {
    var pos = array<vec2<f32>, 6>(
        vec2(-1.0, -1.0), vec2( 1.0, -1.0), vec2(-1.0,  1.0),
        vec2(-1.0,  1.0), vec2( 1.0, -1.0), vec2( 1.0,  1.0),
    );
    var uv = array<vec2<f32>, 6>(
        vec2(0.0, 1.0), vec2(1.0, 1.0), vec2(0.0, 0.0),
        vec2(0.0, 0.0), vec2(1.0, 1.0), vec2(1.0, 0.0),
    );
    var out: VertexOutput;
    out.position = vec4(pos[vi], 0.0, 1.0);
    out.uv = uv[vi];
    return out;
}

@fragment
fn fs_main(in: VertexOutput) -> @location(0) vec4<f32> {
    // Scroll: offset the U coordinate so the write head is at the right edge.
    let u_coord = fract(in.uv.x + u.write_head);
    let color = textureSample(spec_tex, spec_sampler, vec2(u_coord, in.uv.y));

    // Subtle vignette.
    let q = in.uv - vec2(0.5);
    let vig = smoothstep(1.1, 0.4, length(q) * 1.5);

    return vec4(color.rgb * vig, 1.0);
}
"#;
