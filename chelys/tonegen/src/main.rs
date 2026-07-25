//! chelys-tonegen — synthesize controlled test signals for the Chelys harness, so exhibits
//! can be driven and tuned without a person playing an instrument.
//!
//! Writes a set of 48 kHz mono WAVs into an output directory (default: ./testaudio):
//!   pure_E2      82.4 Hz sine (fundamental only)             -- a "dark"/pure timbre
//!   mellow_E2    82.4 Hz + a couple of weak overtones        -- a slightly warmer timbre
//!   rich_E2      82.4 Hz sawtooth-like (many overtones)      -- a "bright" timbre
//!   pure_A2 / rich_A2   the same contrast a fifth up (110 Hz)
//!   sweep        a 41 -> 330 Hz glide
//!   chord        E2 + B2 + E3 together
//! The pure/rich pairs at the SAME pitch are the key experiment: does the figure change with
//! timbre alone?

use std::f32::consts::TAU;
use std::path::PathBuf;

const SR: u32 = 48_000;

fn main() {
    let out = std::env::args()
        .nth(1)
        .unwrap_or_else(|| "testaudio".to_string());
    let dir = PathBuf::from(&out);
    std::fs::create_dir_all(&dir).expect("create output dir");

    let dur = 6.0; // seconds per clip

    write(&dir, "pure_E2", &harmonic(82.41, &[1.0], dur));
    write(&dir, "mellow_E2", &harmonic(82.41, &[1.0, 0.35, 0.12], dur));
    write(&dir, "rich_E2", &saw(82.41, 16, dur));
    write(&dir, "pure_A2", &harmonic(110.0, &[1.0], dur));
    write(&dir, "rich_A2", &saw(110.0, 16, dur));
    write(&dir, "sweep", &sweep(41.2, 330.0, dur));
    write(&dir, "chord", &chord(&[82.41, 123.47, 164.81], dur));

    println!("Wrote test tones to {}", dir.display());
}

/// A tone with the given harmonic amplitudes (index 0 = fundamental).
fn harmonic(f0: f32, amps: &[f32], dur: f32) -> Vec<f32> {
    let n = (SR as f32 * dur) as usize;
    let mut out = vec![0.0f32; n];
    for (i, s) in out.iter_mut().enumerate() {
        let t = i as f32 / SR as f32;
        let mut v = 0.0;
        for (h, &a) in amps.iter().enumerate() {
            let f = f0 * (h + 1) as f32;
            v += a * (TAU * f * t).sin();
        }
        *s = v;
    }
    normalize(&mut out);
    envelope(&mut out);
    out
}

/// A band-limited sawtooth (many overtones, 1/h falloff) — a bright timbre.
fn saw(f0: f32, harmonics: usize, dur: f32) -> Vec<f32> {
    let n = (SR as f32 * dur) as usize;
    let mut out = vec![0.0f32; n];
    let nyq = SR as f32 / 2.0;
    for (i, s) in out.iter_mut().enumerate() {
        let t = i as f32 / SR as f32;
        let mut v = 0.0;
        for h in 1..=harmonics {
            let f = f0 * h as f32;
            if f >= nyq {
                break;
            }
            v += (1.0 / h as f32) * (TAU * f * t).sin();
        }
        *s = v;
    }
    normalize(&mut out);
    envelope(&mut out);
    out
}

fn sweep(f_lo: f32, f_hi: f32, dur: f32) -> Vec<f32> {
    let n = (SR as f32 * dur) as usize;
    let mut out = vec![0.0f32; n];
    let mut phase = 0.0f32;
    for (i, s) in out.iter_mut().enumerate() {
        let t = i as f32 / n as f32;
        let f = f_lo * (f_hi / f_lo).powf(t); // exponential glide
        phase += TAU * f / SR as f32;
        *s = phase.sin();
    }
    normalize(&mut out);
    envelope(&mut out);
    out
}

fn chord(freqs: &[f32], dur: f32) -> Vec<f32> {
    let n = (SR as f32 * dur) as usize;
    let mut out = vec![0.0f32; n];
    for (i, s) in out.iter_mut().enumerate() {
        let t = i as f32 / SR as f32;
        let mut v = 0.0;
        for &f in freqs {
            // a few overtones each so the chord has body
            v += (TAU * f * t).sin() + 0.4 * (TAU * 2.0 * f * t).sin();
        }
        *s = v;
    }
    normalize(&mut out);
    envelope(&mut out);
    out
}

fn normalize(buf: &mut [f32]) {
    let peak = buf.iter().fold(0.0f32, |m, &v| m.max(v.abs()));
    if peak > 1e-9 {
        let g = 0.9 / peak;
        for v in buf.iter_mut() {
            *v *= g;
        }
    }
}

/// Short fade in/out to avoid clicks at the ends.
fn envelope(buf: &mut [f32]) {
    let fade = (SR as usize / 50).min(buf.len() / 2); // 20 ms
    let n = buf.len();
    for i in 0..fade {
        let g = i as f32 / fade as f32;
        buf[i] *= g;
        buf[n - 1 - i] *= g;
    }
}

fn write(dir: &std::path::Path, name: &str, samples: &[f32]) {
    let spec = hound::WavSpec {
        channels: 1,
        sample_rate: SR,
        bits_per_sample: 32,
        sample_format: hound::SampleFormat::Float,
    };
    let path = dir.join(format!("{name}.wav"));
    let mut w = hound::WavWriter::create(&path, spec).expect("create wav");
    for &s in samples {
        w.write_sample(s).expect("write sample");
    }
    w.finalize().expect("finalize wav");
    println!("  {}", path.display());
}
