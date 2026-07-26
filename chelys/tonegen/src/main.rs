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

    // --- Rhythmic test clips (percussive bass plucks) for tempo detection ---
    // Steady tempos, an accelerando, a swung feel, a son clave, and a random control that
    // should NOT lock. Longer clips so the tempogram has several beats of context.
    let rdur = 14.0;
    write(&dir, "click_120", &rhythm(&steady(120.0, rdur), rdur));
    write(&dir, "click_90", &rhythm(&steady(90.0, rdur), rdur));
    write(&dir, "accel_80_140", &rhythm(&accel(80.0, 140.0, rdur), rdur));
    write(&dir, "swing_120", &rhythm(&swing(120.0, rdur), rdur));
    write(&dir, "clave_120", &rhythm(&clave(120.0, rdur), rdur));
    write(&dir, "rand_onsets", &rhythm(&random_onsets(rdur, 3.0), rdur));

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

// ---- Rhythm test signals ----

/// Render a list of onset times (seconds) as short percussive bass plucks: a broadband click
/// transient plus a fast-decaying low tone, so the onset detector sees clear attacks.
fn rhythm(onsets: &[f32], dur: f32) -> Vec<f32> {
    let n = (SR as f32 * dur) as usize;
    let mut out = vec![0.0f32; n];
    let pf = 90.0; // pluck pitch (Hz)
    let decay = 0.12; // tone decay time constant (s)
    let mut seed: u32 = 0x1234_5678;
    let mut noise = || {
        seed ^= seed << 13;
        seed ^= seed >> 17;
        seed ^= seed << 5;
        (seed & 0x00ff_ffff) as f32 / 0x0080_0000 as f32 - 1.0
    };
    let tone_len = (decay * 6.0 * SR as f32) as usize;
    let click_len = (0.003 * SR as f32) as usize; // 3 ms broadband attack
    for &t0 in onsets {
        let start = (t0 * SR as f32) as usize;
        for j in 0..tone_len {
            let idx = start + j;
            if idx >= n {
                break;
            }
            let t = j as f32 / SR as f32;
            let env = (-t / decay).exp();
            let tone = (TAU * pf * t).sin()
                + 0.5 * (TAU * 2.0 * pf * t).sin()
                + 0.3 * (TAU * 3.0 * pf * t).sin();
            let click = if j < click_len {
                (1.0 - j as f32 / click_len as f32) * noise()
            } else {
                0.0
            };
            out[idx] += env * tone + 0.6 * click;
        }
    }
    normalize(&mut out);
    envelope(&mut out);
    out
}

/// Onset times for a steady tempo.
fn steady(bpm: f32, dur: f32) -> Vec<f32> {
    let period = 60.0 / bpm;
    let mut t = 0.0;
    let mut v = Vec::new();
    while t < dur {
        v.push(t);
        t += period;
    }
    v
}

/// Onset times for a linear tempo ramp (accelerando), stepping by the current period.
fn accel(bpm0: f32, bpm1: f32, dur: f32) -> Vec<f32> {
    let mut t = 0.0;
    let mut v = Vec::new();
    while t < dur {
        v.push(t);
        let frac = (t / dur).clamp(0.0, 1.0);
        let bpm = bpm0 + (bpm1 - bpm0) * frac;
        t += 60.0 / bpm;
    }
    v
}

/// Onset times for a swung feel: a downbeat plus a swung eighth at 2/3 of the beat.
fn swing(bpm: f32, dur: f32) -> Vec<f32> {
    let beat = 60.0 / bpm;
    let mut t = 0.0;
    let mut v = Vec::new();
    while t < dur {
        v.push(t);
        let off = t + beat * (2.0 / 3.0);
        if off < dur {
            v.push(off);
        }
        t += beat;
    }
    v
}

/// Onset times for a son clave (3-2) over a 16-sixteenth cycle (two 4/4 bars).
fn clave(bpm: f32, dur: f32) -> Vec<f32> {
    let beat = 60.0 / bpm;
    let six = beat / 4.0;
    let pattern = [0usize, 3, 6, 10, 12];
    let cycle = 16.0 * six;
    let mut base = 0.0;
    let mut v = Vec::new();
    while base < dur {
        for &p in &pattern {
            let t = base + p as f32 * six;
            if t < dur {
                v.push(t);
            }
        }
        base += cycle;
    }
    v
}

/// Random (Poisson) onset times — a control with no periodicity; the tempogram should stay flat.
fn random_onsets(dur: f32, rate_hz: f32) -> Vec<f32> {
    let mut seed: u32 = 0x9e37_79b9;
    let mut next = || {
        seed ^= seed << 13;
        seed ^= seed >> 17;
        seed ^= seed << 5;
        (seed & 0x00ff_ffff) as f32 / 0x0100_0000 as f32
    };
    let mut t = 0.0;
    let mut v = Vec::new();
    while t < dur {
        v.push(t);
        let u = next().max(1e-3);
        t += -u.ln() / rate_hz;
    }
    v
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
