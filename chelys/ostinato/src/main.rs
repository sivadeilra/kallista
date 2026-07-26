//! Chelys Ostinato — rhythm perception, made visible.
//!
//! Default: a window showing the **tempogram** — the rhythmic twin of a spectrum. x is tempo
//! (50-200 BPM); the glowing skyline is how strongly your onsets repeat at each period. A cyan
//! marker is what the machine locked onto; a gold marker is the beat *you* choose with the
//! octave control (because a stream of eighth notes is metrically ambiguous — you pick the rung).
//!
//! Controls:  ,  halve the felt beat   .  double it   R  reset octave   Space  screenshot   Esc
//!
//! Flags:  --input clip.wav   --capture[=secs]   --exit-after secs   --probe (headless text)

mod exhibit;

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use chelys_core::analysis;
use chelys_core::audio::AudioCapture;
use chelys_core::bridge::{FeatureBuffer, RingBuffer};
use chelys_core::file_audio::FileAudio;
use chelys_core::gpu::{Exhibit, GpuContext};
use chelys_core::rhythm::{BPM_HI, BPM_LO, TEMPO_BINS};

use winit::application::ApplicationHandler;
use winit::event::WindowEvent;
use winit::event_loop::{ActiveEventLoop, EventLoop};
use winit::window::{Window, WindowAttributes, WindowId};

const RING_CAPACITY: usize = 32768;

#[derive(Default, Clone)]
struct Config {
    input: Option<String>,
    exit_after: Option<f32>,
    capture: Option<f32>,
    probe: bool,
    interval: f32,
}

impl Config {
    fn from_args() -> Self {
        let mut c = Config {
            interval: 0.5,
            ..Default::default()
        };
        let mut it = std::env::args().skip(1);
        while let Some(arg) = it.next() {
            if arg == "--input" {
                c.input = it.next();
            } else if let Some(v) = arg.strip_prefix("--input=") {
                c.input = Some(v.to_string());
            } else if arg == "--exit-after" {
                c.exit_after = it.next().and_then(|s| s.parse().ok());
            } else if let Some(v) = arg.strip_prefix("--exit-after=") {
                c.exit_after = v.parse().ok();
            } else if let Some(rest) = arg.strip_prefix("--capture") {
                c.capture = Some(rest.strip_prefix('=').and_then(|s| s.parse().ok()).unwrap_or(3.0));
            } else if arg == "--probe" {
                c.probe = true;
            } else if arg == "--interval" {
                c.interval = it.next().and_then(|s| s.parse().ok()).unwrap_or(0.5);
            } else if let Some(v) = arg.strip_prefix("--interval=") {
                c.interval = v.parse().unwrap_or(0.5);
            }
        }
        c
    }
}

/// Open the audio source (file or live) and spawn the rhythm analysis thread.
fn start_audio(
    cfg: &Config,
    ring: &Arc<RingBuffer>,
    features: &Arc<FeatureBuffer>,
) -> (
    u32,
    Option<AudioCapture>,
    Option<FileAudio>,
    Arc<Mutex<Vec<f32>>>,
    std::thread::JoinHandle<()>,
) {
    let spectrum_buf = Arc::new(Mutex::new(Vec::new()));
    let tempogram_buf = Arc::new(Mutex::new(Vec::new()));

    let mut audio = None;
    let mut file = None;
    let sample_rate = if let Some(path) = cfg.input.clone() {
        let fa = FileAudio::open(&path, Arc::clone(ring), true).expect("open input WAV");
        let sr = fa.sample_rate;
        file = Some(fa);
        sr
    } else {
        let a = AudioCapture::open(Arc::clone(ring)).expect("open audio capture");
        let sr = a.info.sample_rate;
        audio = Some(a);
        sr
    };

    let handle = analysis::spawn_analysis_thread_with_rhythm(
        Arc::clone(ring),
        Arc::clone(features),
        spectrum_buf,
        Arc::clone(&tempogram_buf),
        sample_rate,
    );
    (sample_rate, audio, file, tempogram_buf, handle)
}

struct App {
    config: Config,
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    tempogram_buf: Option<Arc<Mutex<Vec<f32>>>>,
    _audio: Option<AudioCapture>,
    _file: Option<FileAudio>,
    _analysis: Option<std::thread::JoinHandle<()>>,
    gpu: Option<GpuContext>,
    exhibit: Option<exhibit::Tempogram>,
    window: Option<Arc<Window>>,
    start: Instant,
}

impl App {
    fn new(config: Config) -> Self {
        App {
            config,
            ring: Arc::new(RingBuffer::new(RING_CAPACITY)),
            features: Arc::new(FeatureBuffer::new()),
            tempogram_buf: None,
            _audio: None,
            _file: None,
            _analysis: None,
            gpu: None,
            exhibit: None,
            window: None,
            start: Instant::now(),
        }
    }
}

impl ApplicationHandler for App {
    fn resumed(&mut self, event_loop: &ActiveEventLoop) {
        if self.window.is_some() {
            return;
        }
        let attrs = WindowAttributes::default()
            .with_title("Chelys · Ostinato")
            .with_inner_size(winit::dpi::LogicalSize::new(1280, 720));
        let window = Arc::new(event_loop.create_window(attrs).expect("create window"));
        self.window = Some(window.clone());

        let gpu = pollster::block_on(GpuContext::new(window.clone())).expect("init GPU");

        let (_sr, audio, file, tempogram_buf, handle) =
            start_audio(&self.config, &self.ring, &self.features);
        self._audio = audio;
        self._file = file;
        self.tempogram_buf = Some(tempogram_buf);
        self._analysis = Some(handle);

        let mut exhibit = exhibit::Tempogram::new();
        if let Some(secs) = self.config.capture {
            exhibit.enable_capture(secs);
        }
        exhibit.initialize(&gpu);

        self.start = Instant::now();
        self.gpu = Some(gpu);
        self.exhibit = Some(exhibit);
    }

    fn window_event(
        &mut self,
        event_loop: &ActiveEventLoop,
        _id: WindowId,
        event: WindowEvent,
    ) {
        match event {
            WindowEvent::CloseRequested => event_loop.exit(),
            WindowEvent::Resized(size) => {
                if let Some(gpu) = &mut self.gpu {
                    gpu.resize(size.width, size.height);
                    if let Some(ex) = &mut self.exhibit {
                        ex.resize(gpu, size.width, size.height);
                    }
                }
            }
            WindowEvent::RedrawRequested => {
                if let Some(limit) = self.config.exit_after {
                    if self.start.elapsed().as_secs_f32() >= limit {
                        event_loop.exit();
                        return;
                    }
                }
                let features = self.features.read();
                let tg = self
                    .tempogram_buf
                    .as_ref()
                    .and_then(|b| b.lock().ok().map(|v| v.clone()))
                    .unwrap_or_default();
                if let (Some(gpu), Some(ex)) = (&self.gpu, &mut self.exhibit) {
                    ex.render(gpu, &features, &tg);
                }
                if let Some(w) = &self.window {
                    w.request_redraw();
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
                        Key::Character(",") | Key::Character("<") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.octave_down();
                            }
                        }
                        Key::Character(".") | Key::Character(">") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.octave_up();
                            }
                        }
                        Key::Character("r") | Key::Character("R") => {
                            if let Some(ex) = &mut self.exhibit {
                                ex.reset();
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
    let cfg = Config::from_args();
    if cfg.probe {
        run_probe(cfg);
    } else {
        let event_loop = EventLoop::new().expect("create event loop");
        event_loop.set_control_flow(winit::event_loop::ControlFlow::Poll);
        let mut app = App::new(cfg);
        event_loop.run_app(&mut app).expect("event loop");
    }
}

/// Headless text probe: print detected BPM + strength + an ASCII tempogram sparkline.
fn run_probe(cfg: Config) {
    let ring = Arc::new(RingBuffer::new(RING_CAPACITY));
    let features = Arc::new(FeatureBuffer::new());
    let (sr, _audio, _file, tempogram_buf, _handle) = start_audio(&cfg, &ring, &features);
    let _ = (_audio, _file, _handle);
    println!("source: {} Hz", sr);
    println!("tempo range: {BPM_LO:.0}-{BPM_HI:.0} BPM ({TEMPO_BINS} bins)  (Ctrl+C to stop)\n");

    let start = Instant::now();
    loop {
        if let Some(limit) = cfg.exit_after {
            if start.elapsed().as_secs_f32() >= limit {
                break;
            }
        }
        std::thread::sleep(Duration::from_secs_f32(cfg.interval));
        let f = features.read();
        let tg = tempogram_buf.lock().map(|v| v.clone()).unwrap_or_default();
        let spark = sparkline(&tg, 64);
        let lock = if f.tempo_strength > 0.25 { "LOCK" } else { "    " };
        println!(
            "t={:5.1}s {}  tempo={:6.1} BPM  str={:.3}  |{}|",
            start.elapsed().as_secs_f32(),
            lock,
            f.tempo_bpm,
            f.tempo_strength,
            spark
        );
    }
}

fn sparkline(v: &[f32], cols: usize) -> String {
    if v.is_empty() {
        return " ".repeat(cols);
    }
    let levels = [' ', '.', ':', '-', '=', '+', '*', '#', '%', '@'];
    let mut s = String::with_capacity(cols);
    for c in 0..cols {
        let lo = c * v.len() / cols;
        let hi = ((c + 1) * v.len() / cols).max(lo + 1).min(v.len());
        let mut m = 0.0f32;
        for &x in &v[lo..hi] {
            if x > m {
                m = x;
            }
        }
        let idx = (m.clamp(0.0, 1.0) * (levels.len() - 1) as f32).round() as usize;
        s.push(levels[idx]);
    }
    s
}
