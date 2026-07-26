//! Chelys Ostinato — rhythm perception (detection milestone).
//!
//! A headless probe: it runs the rhythm analyzer over live audio or a WAV and prints the
//! detected tempo (BPM), its strength, and an ASCII sparkline of the whole tempogram, so we can
//! verify the perception locks onto whatever rhythm is played — before building any visuals.
//!
//! Usage:
//!   chelys-ostinato                         # live, from the default input device
//!   chelys-ostinato --input clip.wav        # from a file (loops)
//!   chelys-ostinato --input clip.wav --exit-after 14

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use chelys_core::analysis;
use chelys_core::audio::AudioCapture;
use chelys_core::bridge::{FeatureBuffer, RingBuffer};
use chelys_core::file_audio::FileAudio;
use chelys_core::rhythm::{BPM_HI, BPM_LO, TEMPO_BINS};

const RING_CAPACITY: usize = 32768;

#[derive(Default)]
struct Config {
    input: Option<String>,
    exit_after: Option<f32>,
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
            } else if arg == "--interval" {
                c.interval = it.next().and_then(|s| s.parse().ok()).unwrap_or(0.5);
            } else if let Some(v) = arg.strip_prefix("--interval=") {
                c.interval = v.parse().unwrap_or(0.5);
            }
        }
        c
    }
}

fn main() {
    env_logger::init();
    let cfg = Config::from_args();

    let ring = Arc::new(RingBuffer::new(RING_CAPACITY));
    let features = Arc::new(FeatureBuffer::new());
    let spectrum_buf = Arc::new(Mutex::new(Vec::new()));
    let tempogram_buf = Arc::new(Mutex::new(Vec::new()));

    // Keep the audio source alive for the duration of the run.
    let mut _audio: Option<AudioCapture> = None;
    let mut _file: Option<FileAudio> = None;
    let sample_rate = if let Some(path) = cfg.input.clone() {
        let fa = FileAudio::open(&path, Arc::clone(&ring), true).expect("open input WAV");
        let sr = fa.sample_rate;
        _file = Some(fa);
        println!("source: file {path} ({sr} Hz)");
        sr
    } else {
        let a = AudioCapture::open(Arc::clone(&ring)).expect("open audio capture");
        let sr = a.info.sample_rate;
        _audio = Some(a);
        println!("source: live input ({sr} Hz)");
        sr
    };

    let _analysis = analysis::spawn_analysis_thread_with_rhythm(
        Arc::clone(&ring),
        Arc::clone(&features),
        Arc::clone(&spectrum_buf),
        Arc::clone(&tempogram_buf),
        sample_rate,
    );

    println!("tempo range: {BPM_LO:.0}-{BPM_HI:.0} BPM  ({TEMPO_BINS} bins)");
    println!("watching... (Ctrl+C to stop)\n");

    let start = Instant::now();
    loop {
        if let Some(limit) = cfg.exit_after {
            if start.elapsed().as_secs_f32() >= limit {
                break;
            }
        }
        std::thread::sleep(Duration::from_secs_f32(cfg.interval));

        let f = features.read();
        let tg = tempogram_buf
            .lock()
            .map(|v| v.clone())
            .unwrap_or_default();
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

/// Render a 0..1 array as a compact ASCII sparkline of `cols` columns.
fn sparkline(v: &[f32], cols: usize) -> String {
    if v.is_empty() {
        return " ".repeat(cols);
    }
    let levels = [' ', '.', ':', '-', '=', '+', '*', '#', '%', '@'];
    let mut s = String::with_capacity(cols);
    for c in 0..cols {
        // Average the source bins that fall into this column.
        let lo = c * v.len() / cols;
        let hi = ((c + 1) * v.len() / cols).max(lo + 1).min(v.len());
        let mut m = 0.0f32;
        for &x in &v[lo..hi] {
            if x > m {
                m = x;
            }
        }
        let idx = ((m.clamp(0.0, 1.0)) * (levels.len() - 1) as f32).round() as usize;
        s.push(levels[idx]);
    }
    s
}
