//! Rhythm perception: a fixed-rate onset function and a tempogram.
//!
//! The main [`crate::analysis::Analyzer`] runs at an irregular cadence (driven by however
//! many samples happen to be available), which is fine for spectra but useless for rhythm,
//! where *timing* is everything. So the rhythm analyzer keeps its own fixed-hop STFT and emits
//! one onset-strength sample per hop at a steady rate (~94 Hz). It then autocorrelates that
//! onset stream across a bank of candidate periods (50-200 BPM) to build a **tempogram** — the
//! rhythmic twin of a spectrum. No tempo is imposed: whichever period the player's onsets
//! reinforce simply grows a peak, wherever it falls in the range, and tracks them as they drift.

use std::sync::Arc;

use rustfft::{num_complex::Complex, Fft, FftPlanner};

/// STFT window for the onset detector.
const WIN: usize = 1024;
/// Hop between onset-function samples. 512 at 48 kHz = ~10.7 ms -> ODF rate ~93.75 Hz.
const HOP: usize = 512;

/// How much onset history to keep (samples of the ODF). ~11 s at 93.75 Hz.
const ODF_HIST: usize = 1024;
/// How many recent ODF samples the autocorrelation actually uses (~8.2 s).
const ODF_USABLE: usize = 768;

/// Tempo axis: number of bins and the BPM range they span.
pub const TEMPO_BINS: usize = 180;
pub const BPM_LO: f32 = 50.0;
pub const BPM_HI: f32 = 200.0;

/// Recompute the (relatively expensive) tempogram at most every this many new ODF samples.
const TEMPOGRAM_EVERY: u32 = 4; // ~43 ms -> ~23 Hz update rate

/// Perceptual tempo preference: a gentle log-Gaussian bias toward a comfortable tactus, used
/// only when *choosing* the reported beat among the tempogram's octave-related peaks (the
/// tempogram itself is left raw). Centered near 100 BPM so pure pulses report their natural
/// level instead of collapsing to the slowest bin.
const PREF_BPM: f32 = 100.0;
const PREF_SIGMA: f32 = 0.6; // in log-tempo units
/// Inertia: keep the current lock if the peak near it is at least this fraction as salient as
/// the global best (prevents octave flips and neighbour twitching).
const HYST: f32 = 0.82;

/// Noise gate: the tempogram is scale-invariant (it normalizes by its own energy), so without
/// a gate it paints phantom peaks from room/cable noise when nobody is playing. We track the
/// signal level and a slowly-adapting quiet baseline, and fade the tempogram out unless the
/// level is several times that baseline. Ratio-based, so it is independent of input gain.
const ABS_FLOOR: f32 = 1e-4; // absolute RMS floor so a dead-silent input can't divide to nonsense
const GATE_LO_MULT: f32 = 2.5; // level must exceed floor * this before the gate begins to open
const GATE_HI_MULT: f32 = 6.0; // ...and reach floor * this to open fully

/// BPM at a given tempogram bin.
fn bpm_of(b: usize) -> f32 {
    BPM_LO + (BPM_HI - BPM_LO) * b as f32 / (TEMPO_BINS - 1) as f32
}
/// Nearest tempogram bin for a given BPM.
fn bin_of(bpm: f32) -> usize {
    let t = (bpm - BPM_LO) / (BPM_HI - BPM_LO);
    (t * (TEMPO_BINS - 1) as f32)
        .round()
        .clamp(0.0, (TEMPO_BINS - 1) as f32) as usize
}

pub struct RhythmAnalyzer {
    odf_rate: f32,

    // Fixed-hop STFT state.
    window: Vec<f32>,
    fft: Arc<dyn Fft<f32>>,
    fft_buf: Vec<Complex<f32>>,
    fft_scratch: Vec<Complex<f32>>,
    prev_mag: Vec<f32>,
    /// Raw sample history and the index of the next hop's start within it.
    history: Vec<f32>,
    next_hop: usize,

    // Onset detection function ring (most recent last).
    odf: Vec<f32>,
    hops_since_tempogram: u32,

    // Published results.
    tempogram: Vec<f32>, // smoothed, normalized 0..1
    tempo_bpm: f32,
    tempo_strength: f32,
    last_bpm: f32, // previous reported tempo, for inertia

    // Noise gate state.
    level: f32, // fast EMA of per-hop RMS
    floor: f32, // slowly-adapting quiet baseline
    gate: f32,  // smoothed 0..1 "is anything being played"
}

impl RhythmAnalyzer {
    pub fn new(sample_rate: u32) -> Self {
        let window: Vec<f32> = (0..WIN)
            .map(|i| {
                let t = i as f32 / (WIN - 1) as f32;
                0.5 * (1.0 - (2.0 * std::f32::consts::PI * t).cos())
            })
            .collect();
        let mut planner = FftPlanner::<f32>::new();
        let fft = planner.plan_fft_forward(WIN);
        let scratch_len = fft.get_inplace_scratch_len();
        RhythmAnalyzer {
            odf_rate: sample_rate as f32 / HOP as f32,
            window,
            fft,
            fft_buf: vec![Complex::new(0.0, 0.0); WIN],
            fft_scratch: vec![Complex::new(0.0, 0.0); scratch_len],
            prev_mag: vec![0.0; WIN / 2 + 1],
            history: Vec::with_capacity(WIN * 4),
            next_hop: 0,
            odf: Vec::with_capacity(ODF_HIST),
            hops_since_tempogram: 0,
            tempogram: vec![0.0; TEMPO_BINS],
            tempo_bpm: 0.0,
            tempo_strength: 0.0,
            last_bpm: 0.0,
            level: 0.0,
            floor: ABS_FLOOR,
            gate: 0.0,
        }
    }

    pub fn tempogram(&self) -> &[f32] {
        &self.tempogram
    }
    pub fn tempo_bpm(&self) -> f32 {
        self.tempo_bpm
    }
    pub fn tempo_strength(&self) -> f32 {
        self.tempo_strength
    }

    /// Feed newly arrived raw samples. Processes as many fixed hops as are available.
    pub fn push_samples(&mut self, samples: &[f32]) {
        if samples.is_empty() {
            return;
        }
        self.history.extend_from_slice(samples);

        while self.next_hop + WIN <= self.history.len() {
            self.process_hop(self.next_hop);
            self.next_hop += HOP;
        }

        // Trim consumed history to keep memory bounded, keeping the tail we still need.
        if self.next_hop >= WIN * 4 {
            let drop = self.next_hop - WIN; // keep the last WIN samples for continuity
            self.history.drain(..drop);
            self.next_hop -= drop;
        }
    }

    /// Compute one onset-function sample from the window starting at `start`.
    fn process_hop(&mut self, start: usize) {
        // Signal level + adaptive noise floor for the gate.
        let mut e2 = 0.0f32;
        for &s in &self.history[start..start + WIN] {
            e2 += s * s;
        }
        let rms = (e2 / WIN as f32).sqrt();
        // Attack fast, release slow: the gate should reflect whether we're in a *playing
        // passage*, holding open across the gaps between plucks and only closing after a second
        // or two of real silence. A fast level would instead pump the whole skyline per pluck.
        let a = if rms > self.level { 0.30 } else { 0.008 };
        self.level += (rms - self.level) * a;
        // The floor is the *quiet* baseline. Follow it down instantly, but only let it rise
        // while the gate is closed (i.e. we're not playing) -- otherwise a long steady groove
        // slowly lifts the floor into itself and the gate closes on the player.
        if self.level < self.floor {
            self.floor = self.level;
        } else if self.gate < 0.15 {
            self.floor += (self.level - self.floor) * 0.02;
        }
        self.floor = self.floor.max(ABS_FLOOR);
        let lo = self.floor * GATE_LO_MULT;
        let hi = self.floor * GATE_HI_MULT;
        let g = ((self.level - lo) / (hi - lo).max(1e-9)).clamp(0.0, 1.0);
        let g = g * g * (3.0 - 2.0 * g); // smoothstep
        self.gate += (g - self.gate) * 0.2;

        for (dst, (&s, &w)) in self
            .fft_buf
            .iter_mut()
            .zip(self.history[start..start + WIN].iter().zip(&self.window))
        {
            dst.re = s * w;
            dst.im = 0.0;
        }
        self.fft
            .process_with_scratch(&mut self.fft_buf, &mut self.fft_scratch);

        // Log-compressed spectral flux (half-wave rectified). Compression keeps a single loud
        // bass note from swamping the crisp broadband attacks we want to track.
        let mut flux = 0.0f32;
        for (k, prev) in self.prev_mag.iter_mut().enumerate() {
            let c = self.fft_buf[k];
            let mag = (c.re * c.re + c.im * c.im).sqrt();
            let comp = (1.0 + mag).ln();
            let diff = comp - *prev;
            if diff > 0.0 {
                flux += diff;
            }
            *prev = comp;
        }

        if self.odf.len() == ODF_HIST {
            self.odf.remove(0);
        }
        self.odf.push(flux);

        self.hops_since_tempogram += 1;
        if self.hops_since_tempogram >= TEMPOGRAM_EVERY {
            self.hops_since_tempogram = 0;
            self.update_tempogram();
        }
    }

    /// Autocorrelate the recent onset function across the BPM bank and update the tempogram.
    fn update_tempogram(&mut self) {
        let n = self.odf.len();
        if n < 64 {
            return;
        }
        let w = n.min(ODF_USABLE);
        let base = n - w;

        // Enhance: subtract the local mean and half-wave rectify so sustained energy doesn't
        // count, only the fluctuations (onsets) do.
        let mean = self.odf[base..].iter().sum::<f32>() / w as f32;
        let mut e = vec![0.0f32; w];
        let mut energy = 0.0f32;
        for i in 0..w {
            let v = (self.odf[base + i] - mean).max(0.0);
            e[i] = v;
            energy += v * v;
        }
        if energy < 1e-6 {
            // Silence / no onsets: let the tempogram fade toward zero.
            for t in self.tempogram.iter_mut() {
                *t *= 0.9;
            }
            self.tempo_strength *= 0.9;
            return;
        }

        let smooth = 0.35; // EMA factor for a stable but responsive display
        for b in 0..TEMPO_BINS {
            let bpm = bpm_of(b);
            let lag = (self.odf_rate * 60.0 / bpm).round() as usize;
            let mut r = 0.0f32;
            if lag < w {
                for i in lag..w {
                    r += e[i] * e[i - lag];
                }
                r /= energy;
            }
            let r = r.clamp(0.0, 1.0);
            // Apply the noise gate so silence/noise can't normalize up into phantom peaks.
            let r = r * self.gate;
            self.tempogram[b] += (r - self.tempogram[b]) * smooth;
        }
        self.pick_tempo();
    }

    /// Choose the reported tempo from the tempogram: a perceptual preference selects among the
    /// octave-related peaks, and inertia holds the current lock to avoid flip-flopping.
    fn pick_tempo(&mut self) {
        let pref = |bpm: f32| {
            let l = (bpm / PREF_BPM).ln() / PREF_SIGMA;
            (-0.5 * l * l).exp()
        };
        let mut best_b = 0usize;
        let mut best_sal = 0.0f32;
        for b in 0..TEMPO_BINS {
            let sal = self.tempogram[b] * pref(bpm_of(b));
            if sal > best_sal {
                best_sal = sal;
                best_b = b;
            }
        }
        // Lost the pulse: report the weak best and allow fresh acquisition next time.
        if best_sal < 0.05 {
            self.tempo_bpm = bpm_of(best_b);
            self.tempo_strength = self.tempogram[best_b];
            self.last_bpm = 0.0;
            return;
        }
        // Inertia: if the peak near our last lock is still nearly as salient, stay there.
        let mut chosen = best_b;
        if self.last_bpm > 0.0 {
            let lb = bin_of(self.last_bpm);
            let lo = lb.saturating_sub(3);
            let hi = (lb + 3).min(TEMPO_BINS - 1);
            let mut lb_best = lb;
            let mut lb_sal = 0.0f32;
            for b in lo..=hi {
                let s = self.tempogram[b] * pref(bpm_of(b));
                if s > lb_sal {
                    lb_sal = s;
                    lb_best = b;
                }
            }
            if lb_sal >= HYST * best_sal {
                chosen = lb_best;
            }
        }
        self.tempo_bpm = bpm_of(chosen);
        self.tempo_strength = self.tempogram[chosen];
        self.last_bpm = self.tempo_bpm;
    }
}
