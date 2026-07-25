//! GPU initialization and the exhibit trait.
//!
//! Sets up a wgpu device and surface bound to a winit window. Exhibits implement
//! the `Exhibit` trait to receive audio features and render each frame.

use crate::bridge::AudioFeatures;

/// The trait that every Chelys visual exhibit implements.
pub trait Exhibit {
    /// Human-readable title for the window.
    fn title(&self) -> &str;

    /// Called once when the GPU device is ready. Create pipelines, buffers, textures.
    fn initialize(&mut self, ctx: &GpuContext);

    /// Called when the window is resized. Rebuild size-dependent resources.
    fn resize(&mut self, ctx: &GpuContext, width: u32, height: u32);

    /// Render one frame. `features` is the latest audio analysis snapshot.
    /// `spectrum` is the most recent FFT magnitude spectrum (may be empty on the first frame).
    fn render(
        &mut self,
        ctx: &GpuContext,
        features: &AudioFeatures,
        spectrum: &[f32],
    );
}

/// Holds the live wgpu device, queue, surface, and current surface configuration.
/// Passed to exhibits so they can create their own GPU resources.
pub struct GpuContext {
    pub device: wgpu::Device,
    pub queue: wgpu::Queue,
    pub surface: wgpu::Surface<'static>,
    pub surface_config: wgpu::SurfaceConfiguration,
}

impl GpuContext {
    /// Create the GPU context bound to the given window.
    pub async fn new(window: std::sync::Arc<winit::window::Window>) -> Result<Self, String> {
        let size = window.inner_size();

        let instance = wgpu::Instance::new(&wgpu::InstanceDescriptor {
            backends: wgpu::Backends::PRIMARY,
            ..Default::default()
        });

        let surface = instance
            .create_surface(window.clone())
            .map_err(|e| format!("Failed to create surface: {e}"))?;

        let adapter = instance
            .request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                compatible_surface: Some(&surface),
                force_fallback_adapter: false,
            })
            .await
            .ok_or("No suitable GPU adapter found")?;

        log::info!("GPU adapter: {}", adapter.get_info().name);

        let (device, queue) = adapter
            .request_device(&wgpu::DeviceDescriptor {
                label: Some("chelys"),
                required_features: wgpu::Features::empty(),
                required_limits: wgpu::Limits::default(),
                memory_hints: wgpu::MemoryHints::Performance,
            }, None)
            .await
            .map_err(|e| format!("Failed to create device: {e}"))?;

        let surface_caps = surface.get_capabilities(&adapter);
        let format = surface_caps
            .formats
            .iter()
            .find(|f| f.is_srgb())
            .copied()
            .unwrap_or(surface_caps.formats[0]);

        let surface_config = wgpu::SurfaceConfiguration {
            // COPY_SRC lets exhibits read the frame back for screenshots.
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
            format,
            width: size.width.max(1),
            height: size.height.max(1),
            // Low-latency presentation for a responsive instrument: prefer the lowest-latency
            // mode the surface offers, and keep only one frame in flight.
            present_mode: wgpu::PresentMode::AutoNoVsync,
            alpha_mode: surface_caps.alpha_modes[0],
            view_formats: vec![],
            desired_maximum_frame_latency: 1,
        };
        surface.configure(&device, &surface_config);

        Ok(GpuContext {
            device,
            queue,
            surface,
            surface_config,
        })
    }

    /// Reconfigure the surface after a resize.
    pub fn resize(&mut self, width: u32, height: u32) {
        if width > 0 && height > 0 {
            self.surface_config.width = width;
            self.surface_config.height = height;
            self.surface.configure(&self.device, &self.surface_config);
        }
    }

    pub fn width(&self) -> u32 {
        self.surface_config.width
    }

    pub fn height(&self) -> u32 {
        self.surface_config.height
    }

    pub fn format(&self) -> wgpu::TextureFormat {
        self.surface_config.format
    }
}
