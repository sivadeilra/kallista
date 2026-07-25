//! Chelys Spectrograph — a smooth-scrolling sonogram driven by live audio input.
//!
//! Each frame, the latest FFT magnitude spectrum is written as a single-pixel-wide
//! column into a scrolling texture. The texture is rendered as a full-screen quad
//! with the write head at the right edge, so the display scrolls left in real time.
//! Frequency runs bottom-to-top on a log scale; magnitude maps to color via a warm
//! palette (black → deep red → orange → white).

mod exhibit;

use std::sync::Arc;

use chelys_core::analysis;
use chelys_core::audio::AudioCapture;
use chelys_core::bridge::{FeatureBuffer, RingBuffer};
use chelys_core::gpu::{GpuContext, Exhibit};

use winit::application::ApplicationHandler;
use winit::event::WindowEvent;
use winit::event_loop::{ActiveEventLoop, EventLoop};
use winit::window::{Window, WindowAttributes, WindowId};

/// Ring buffer capacity: ~0.5 s at 48 kHz.
const RING_CAPACITY: usize = 32768;

struct App {
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    _audio: Option<AudioCapture>,
    _analysis_thread: Option<std::thread::JoinHandle<()>>,
    gpu: Option<GpuContext>,
    exhibit: Option<exhibit::Spectrograph>,
    window: Option<Arc<Window>>,
}

impl App {
    fn new() -> Self {
        let ring = Arc::new(RingBuffer::new(RING_CAPACITY));
        let features = Arc::new(FeatureBuffer::new());
        let spectrum_buf = Arc::new(std::sync::Mutex::new(Vec::new()));

        App {
            ring,
            features,
            spectrum_buf,
            _audio: None,
            _analysis_thread: None,
            gpu: None,
            exhibit: None,
            window: None,
        }
    }
}

impl ApplicationHandler for App {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.window.is_some() {
            return;
        }

        let attrs = WindowAttributes::default()
            .with_title("Chelys · Spectrograph")
            .with_inner_size(winit::dpi::LogicalSize::new(1280, 720));

        let window = Arc::new(event_loop.create_window(attrs).expect("Failed to create window"));
        self.window = Some(window.clone());

        // GPU.
        let gpu = pollster::block_on(GpuContext::new(window.clone()))
            .expect("Failed to initialize GPU");

        // Audio.
        let audio = AudioCapture::open(Arc::clone(&self.ring))
            .expect("Failed to open audio capture");

        let sample_rate = audio.info.sample_rate;

        // Analysis thread.
        let analysis_handle = analysis::spawn_analysis_thread(
            Arc::clone(&self.ring),
            Arc::clone(&self.features),
            Arc::clone(&self.spectrum_buf),
            sample_rate,
        );

        // Exhibit.
        let mut exhibit = exhibit::Spectrograph::new();
        exhibit.initialize(&gpu);

        self.gpu = Some(gpu);
        self._audio = Some(audio);
        self._analysis_thread = Some(analysis_handle);
        self.exhibit = Some(exhibit);
    }

    fn window_event(
        &mut self,
        event_loop: &ActiveEventLoop,
        _window_id: WindowId,
        event: WindowEvent,
    ) {
        match event {
            WindowEvent::CloseRequested => {
                event_loop.exit();
            }
            WindowEvent::Resized(size) => {
                if let Some(gpu) = &mut self.gpu {
                    gpu.resize(size.width, size.height);
                    if let Some(exhibit) = &mut self.exhibit {
                        exhibit.resize(gpu, size.width, size.height);
                    }
                }
            }
            WindowEvent::RedrawRequested => {
                let features = self.features.read();
                let spectrum = self.spectrum_buf.lock().map(|s| s.clone()).unwrap_or_default();

                if let (Some(gpu), Some(exhibit)) = (&self.gpu, &mut self.exhibit) {
                    exhibit.render(gpu, &features, &spectrum);
                }

                if let Some(window) = &self.window {
                    window.request_redraw();
                }
            }
            WindowEvent::KeyboardInput { event, .. } => {
                use winit::keyboard::{Key, NamedKey};
                if event.state.is_pressed() {
                    if let Key::Named(NamedKey::Escape) = event.logical_key {
                        event_loop.exit();
                    }
                }
            }
            _ => {}
        }
    }
}

fn main() {
    env_logger::init();

    let event_loop = EventLoop::new().expect("Failed to create event loop");
    event_loop.set_control_flow(winit::event_loop::ControlFlow::Poll);

    let mut app = App::new();
    event_loop.run_app(&mut app).expect("Event loop error");
}
