//! Chelys Spectral Plate — a Chladni plate driven by the *whole* spectrum at once.
//!
//! Where the single-mode Chladni decodes one pitch into one standing wave, this exhibit
//! excites a whole bank of plate modes, each weighted by how much energy your sound has at
//! that mode's frequency. The vibration field is a superposition, V(x,y) = sum w_mn * phi_mn^2,
//! and the sand gathers where V is low. Your *timbre* — not just your note — sculpts the
//! figure, and as a note's spectrum evolves (bright attack -> mellow tail) the figure breathes.
//!
//! Driven from the low-latency band snapshot (short-window FFT), with no pitch decode and no
//! mode smoothing, so the response is as immediate as the audio path allows.

mod exhibit;

use std::sync::Arc;

use chelys_core::analysis;
use chelys_core::audio::AudioCapture;
use chelys_core::bridge::{FeatureBuffer, RingBuffer};
use chelys_core::file_audio::FileAudio;
use chelys_core::gpu::{Exhibit, GpuContext};

use winit::application::ApplicationHandler;
use winit::event::WindowEvent;
use winit::event_loop::{ActiveEventLoop, EventLoop};
use winit::window::{Window, WindowAttributes, WindowId};

const RING_CAPACITY: usize = 32768;

/// Command-line configuration.
#[derive(Default)]
struct Config {
    capture: Option<f32>,
    input: Option<String>,
    exit_after: Option<f32>,
}

impl Config {
    fn from_args() -> Self {
        let mut c = Config::default();
        let mut it = std::env::args().skip(1);
        while let Some(arg) = it.next() {
            if let Some(rest) = arg.strip_prefix("--capture") {
                c.capture = Some(rest.strip_prefix('=').and_then(|s| s.parse().ok()).unwrap_or(3.0));
            } else if arg == "--input" {
                c.input = it.next();
            } else if let Some(v) = arg.strip_prefix("--input=") {
                c.input = Some(v.to_string());
            } else if arg == "--exit-after" {
                c.exit_after = it.next().and_then(|s| s.parse().ok());
            } else if let Some(v) = arg.strip_prefix("--exit-after=") {
                c.exit_after = v.parse().ok();
            }
        }
        c
    }
}

struct App {
    config: Config,
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    _audio: Option<AudioCapture>,
    _file_audio: Option<FileAudio>,
    _analysis_thread: Option<std::thread::JoinHandle<()>>,
    gpu: Option<GpuContext>,
    exhibit: Option<exhibit::SpectralPlate>,
    window: Option<Arc<Window>>,
    start: std::time::Instant,
}

impl App {
    fn new(config: Config) -> Self {
        App {
            config,
            ring: Arc::new(RingBuffer::new(RING_CAPACITY)),
            features: Arc::new(FeatureBuffer::new()),
            spectrum_buf: Arc::new(std::sync::Mutex::new(Vec::new())),
            _audio: None,
            _file_audio: None,
            _analysis_thread: None,
            gpu: None,
            exhibit: None,
            window: None,
            start: std::time::Instant::now(),
        }
    }
}

impl ApplicationHandler for App {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.window.is_some() {
            return;
        }

        let attrs = WindowAttributes::default()
            .with_title("Chelys · Spectral Plate")
            .with_inner_size(winit::dpi::LogicalSize::new(1024, 1024));

        let window = Arc::new(event_loop.create_window(attrs).expect("Failed to create window"));
        self.window = Some(window.clone());

        let gpu = pollster::block_on(GpuContext::new(window.clone()))
            .expect("Failed to initialize GPU");

        // Audio source: a WAV file (headless experiments) or the live input device.
        let sample_rate = if let Some(path) = self.config.input.clone() {
            let fa = FileAudio::open(&path, Arc::clone(&self.ring), true)
                .expect("Failed to open input WAV");
            let sr = fa.sample_rate;
            self._file_audio = Some(fa);
            sr
        } else {
            let audio = AudioCapture::open(Arc::clone(&self.ring)).expect("Failed to open audio capture");
            let sr = audio.info.sample_rate;
            self._audio = Some(audio);
            sr
        };

        let analysis_handle = analysis::spawn_analysis_thread(
            Arc::clone(&self.ring),
            Arc::clone(&self.features),
            Arc::clone(&self.spectrum_buf),
            sample_rate,
        );

        let mut exhibit = exhibit::SpectralPlate::new(sample_rate);
        if let Some(secs) = self.config.capture {
            exhibit.enable_capture(secs);
        }
        exhibit.initialize(&gpu);

        self.start = std::time::Instant::now();
        self.gpu = Some(gpu);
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
            WindowEvent::CloseRequested => event_loop.exit(),
            WindowEvent::Resized(size) => {
                if let Some(gpu) = &mut self.gpu {
                    gpu.resize(size.width, size.height);
                    if let Some(exhibit) = &mut self.exhibit {
                        exhibit.resize(gpu, size.width, size.height);
                    }
                }
            }
            WindowEvent::RedrawRequested => {
                // Auto-exit after a fixed duration (headless capture runs).
                if let Some(limit) = self.config.exit_after {
                    if self.start.elapsed().as_secs_f32() >= limit {
                        event_loop.exit();
                        return;
                    }
                }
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
                    match event.logical_key.as_ref() {
                        Key::Named(NamedKey::Escape) => event_loop.exit(),
                        Key::Named(NamedKey::Space) => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.request_screenshot();
                            }
                        }
                        Key::Character("r") | Key::Character("R") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.reset();
                            }
                        }
                        Key::Character("]") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.nudge_repulsion(0.01);
                            }
                        }
                        Key::Character("[") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.nudge_repulsion(-0.01);
                            }
                        }
                        _ => {}
                    }
                }
            }
            _ => {}
        }
    }
}

fn main() {
    env_logger::init();
    let config = Config::from_args();
    let event_loop = EventLoop::new().expect("Failed to create event loop");
    event_loop.set_control_flow(winit::event_loop::ControlFlow::Poll);
    let mut app = App::new(config);
    event_loop.run_app(&mut app).expect("Event loop error");
}
