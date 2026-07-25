//! Chelys Resonators — an 8×8 grid of pendulums pumped by phase-locked playing.
//!
//! Each pendulum hangs from a fixed anchor. Along the horizontal axis the pendulums
//! respond to different pitch bands; along the vertical axis they have different natural
//! periods. An attack (the plucking edge of a note) in a pendulum's band delivers a
//! fixed-direction impulse — so it only builds a wide swing if the attacks arrive at that
//! pendulum's natural frequency *and* in phase, exactly like pumping a child's swing.
//! Playing a note at a tempo therefore wakes one region of the grid; rhythm chooses the
//! row, pitch chooses the column. The grid is uniform and unlabeled: structure is revealed
//! only through play.

mod exhibit;

use std::sync::Arc;

use chelys_core::analysis;
use chelys_core::audio::AudioCapture;
use chelys_core::bridge::{FeatureBuffer, RingBuffer};
use chelys_core::gpu::{Exhibit, GpuContext};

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
    exhibit: Option<exhibit::Resonators>,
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
            .with_title("Chelys · Resonators")
            .with_inner_size(winit::dpi::LogicalSize::new(1024, 1024));

        let window = Arc::new(event_loop.create_window(attrs).expect("Failed to create window"));
        self.window = Some(window.clone());

        let gpu = pollster::block_on(GpuContext::new(window.clone()))
            .expect("Failed to initialize GPU");

        let audio = AudioCapture::open(Arc::clone(&self.ring))
            .expect("Failed to open audio capture");

        let sample_rate = audio.info.sample_rate;

        let analysis_handle = analysis::spawn_analysis_thread(
            Arc::clone(&self.ring),
            Arc::clone(&self.features),
            Arc::clone(&self.spectrum_buf),
            sample_rate,
        );

        let mut exhibit = exhibit::Resonators::new(sample_rate);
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
