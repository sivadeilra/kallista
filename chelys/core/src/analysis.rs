//! Real-time audio analysis: FFT, RMS, pitch detection, onset detection.
//!
//! Runs on its own thread (not the audio callback). Drains raw samples from the
//! ring buffer, applies a window, computes an FFT, and extracts features into the
//! `FeatureBuffer` for the render thread to read.

use std::sync::Arc;

use rustfft::{num_complex::Complex, Fft, FftPlanner};

use crate::bridge::{AudioFeatures, FeatureBuffer, RingBuffer, NUM_BANDS};

/// FFT size — 4096 samples at 48 kHz gives ~85 ms windows with ~11 Hz bin resolution.
/// Good frequency resolution for bass fundamentals (low E = 41 Hz = bin ~4).
const FFT_SIZE: usize = 4096;

/// Hop size — how many new samples before we run a new FFT.
/// 1024 at 48 kHz = ~21 ms, so ~47 analysis frames/sec.
const HOP_SIZE: usize = 1024;

/// Short FFT for the low-latency band snapshot — 2048 samples (~43 ms) trades some
/// bass resolution for roughly half the window latency of the main FFT.
const FAST_FFT_SIZE: usize = 2048;

/// Long FFT for high-resolution low-frequency analysis. 16384 samples at 48 kHz is a ~341 ms
/// window with ~2.9 Hz bins — sharp enough to separate bass harmonics on a log axis, at the
/// cost of more latency (only used where the low end must be crisp, e.g. the fountain).
pub const LOW_FFT_SIZE: usize = 16384;

/// Only compute the long-FFT spectrum up to this frequency (the low end that needs sharpening).
const LOW_CAP_HZ: f32 = 340.0;

/// Band edges for the log-spaced timbral snapshot.
const BAND_LO_HZ: f32 = 40.0;
const BAND_HI_HZ: f32 = 8000.0;

/// The analysis engine. Holds the FFT window, scratch buffers, and state for
/// onset detection (which needs the previous spectrum).
pub struct Analyzer {
    sample_rate: f32,
    window: Vec<f32>,
    /// Accumulated input samples (ring-buffer drain target).
    inbox: Vec<f32>,
    /// The analysis window buffer (FFT_SIZE samples).
    frame: Vec<f32>,
    /// Previous frame's magnitude spectrum (for onset / spectral flux).
    prev_magnitudes: Vec<f32>,
    /// Planned FFT (reused every frame; no per-frame allocation of the plan).
    fft: Arc<dyn Fft<f32>>,
    /// Scratch buffer for the complex FFT in/out (in-place).
    fft_buf: Vec<Complex<f32>>,
    /// Scratch buffer rustfft needs for its algorithm.
    fft_scratch: Vec<Complex<f32>>,
    /// Short FFT + Hann window for the low-latency band snapshot.
    fast_fft: Arc<dyn Fft<f32>>,
    fast_window: Vec<f32>,
    fast_buf: Vec<Complex<f32>>,
    fast_scratch: Vec<Complex<f32>>,
    /// Long FFT for high-resolution low-frequency analysis (constant-Q-ish low end).
    long_fft: Arc<dyn Fft<f32>>,
    long_window: Vec<f32>,
    long_buf: Vec<Complex<f32>>,
    long_scratch: Vec<Complex<f32>>,
    /// Published high-resolution magnitude spectrum for low bins (0..low_bins).
    low_spectrum: Vec<f32>,
    low_bins: usize,
    /// Whether to compute the long-FFT low spectrum (only the fountain needs it).
    enable_low: bool,
    /// Fixed-rate onset function + tempogram (only computed when enabled).
    rhythm: crate::rhythm::RhythmAnalyzer,
    enable_rhythm: bool,
}

impl Analyzer {
    pub fn new(sample_rate: u32) -> Self {
        // Hann window.
        let window: Vec<f32> = (0..FFT_SIZE)
            .map(|i| {
                let t = i as f32 / (FFT_SIZE - 1) as f32;
                0.5 * (1.0 - (2.0 * std::f32::consts::PI * t).cos())
            })
            .collect();

        let mut planner = FftPlanner::<f32>::new();
        let fft = planner.plan_fft_forward(FFT_SIZE);
        let scratch_len = fft.get_inplace_scratch_len();

        let fast_fft = planner.plan_fft_forward(FAST_FFT_SIZE);
        let fast_scratch_len = fast_fft.get_inplace_scratch_len();
        let fast_window: Vec<f32> = (0..FAST_FFT_SIZE)
            .map(|i| {
                let t = i as f32 / (FAST_FFT_SIZE - 1) as f32;
                0.5 * (1.0 - (2.0 * std::f32::consts::PI * t).cos())
            })
            .collect();

        let long_fft = planner.plan_fft_forward(LOW_FFT_SIZE);
        let long_scratch_len = long_fft.get_inplace_scratch_len();
        let long_window: Vec<f32> = (0..LOW_FFT_SIZE)
            .map(|i| {
                let t = i as f32 / (LOW_FFT_SIZE - 1) as f32;
                0.5 * (1.0 - (2.0 * std::f32::consts::PI * t).cos())
            })
            .collect();
        let low_bin_hz = sample_rate as f32 / LOW_FFT_SIZE as f32;
        let low_bins = (((LOW_CAP_HZ / low_bin_hz).ceil() as usize) + 2).min(LOW_FFT_SIZE / 2 + 1);

        Analyzer {
            sample_rate: sample_rate as f32,
            window,
            inbox: Vec::with_capacity(HOP_SIZE * 4),
            frame: vec![0.0; FFT_SIZE],
            prev_magnitudes: vec![0.0; FFT_SIZE / 2 + 1],
            fft,
            fft_buf: vec![Complex::new(0.0, 0.0); FFT_SIZE],
            fft_scratch: vec![Complex::new(0.0, 0.0); scratch_len],
            fast_fft,
            fast_window,
            fast_buf: vec![Complex::new(0.0, 0.0); FAST_FFT_SIZE],
            fast_scratch: vec![Complex::new(0.0, 0.0); fast_scratch_len],
            long_fft,
            long_window,
            long_buf: vec![Complex::new(0.0, 0.0); LOW_FFT_SIZE],
            long_scratch: vec![Complex::new(0.0, 0.0); long_scratch_len],
            low_spectrum: vec![0.0; low_bins],
            low_bins,
            enable_low: false,
            rhythm: crate::rhythm::RhythmAnalyzer::new(sample_rate),
            enable_rhythm: false,
        }
    }

    /// Drain the ring buffer and run analysis. Returns the spectrum magnitudes
    /// (FFT_SIZE/2+1 bins) for the most recent frame if a new frame was computed,
    /// plus the features. Returns `None` if not enough samples have accumulated.
    pub fn process(
        &mut self,
        ring: &RingBuffer,
        features: &FeatureBuffer,
    ) -> Option<Vec<f32>> {
        ring.drain(&mut self.inbox);

        // Feed the fixed-hop rhythm analyzer with the newly arrived samples (it maintains its
        // own steady time base, independent of this method's irregular cadence).
        if self.enable_rhythm {
            self.rhythm.push_samples(&self.inbox);
        }

        if self.inbox.is_empty() {
            return None;
        }

        // Append to our sliding buffer. We maintain a buffer of at least FFT_SIZE samples.
        self.frame.extend_from_slice(&self.inbox);

        // Keep enough history for the largest window we run. When the long low-frequency FFT
        // is enabled we must retain LOW_FFT_SIZE samples; otherwise FFT_SIZE is plenty.
        let keep = if self.enable_low { LOW_FFT_SIZE + HOP_SIZE } else { FFT_SIZE };
        if self.frame.len() > keep * 2 {
            let drain = self.frame.len() - keep;
            self.frame.drain(..drain);
        }

        if self.frame.len() < FFT_SIZE {
            return None;
        }

        // Take the last FFT_SIZE samples.
        let start = self.frame.len() - FFT_SIZE;
        let windowed: Vec<f32> = self.frame[start..]
            .iter()
            .zip(&self.window)
            .map(|(&s, &w)| s * w)
            .collect();

        // --- RMS and peak ---
        let mut rms_sum = 0.0f64;
        let mut peak = 0.0f32;
        for &s in &windowed {
            rms_sum += (s as f64) * (s as f64);
            let a = s.abs();
            if a > peak {
                peak = a;
            }
        }
        let rms = (rms_sum / FFT_SIZE as f64).sqrt() as f32;

        // --- FFT (real signal via full complex FFT; we keep the lower half) ---
        let magnitudes = self.compute_magnitude_spectrum(&windowed);

        // --- Spectral centroid ---
        let bin_hz = self.sample_rate / FFT_SIZE as f32;
        let mut num = 0.0f64;
        let mut den = 0.0f64;
        for (i, &m) in magnitudes.iter().enumerate() {
            let f = i as f64 * bin_hz as f64;
            num += f * m as f64;
            den += m as f64;
        }
        let spectral_centroid = if den > 1e-12 { (num / den) as f32 } else { 0.0 };

        // --- Onset detection (spectral flux, half-wave rectified) ---
        let mut flux = 0.0f32;
        for (i, (&cur, &prev)) in magnitudes.iter().zip(&self.prev_magnitudes).enumerate() {
            let _ = i;
            let diff = cur - prev;
            if diff > 0.0 {
                flux += diff;
            }
        }
        // Normalize by number of bins.
        let onset = flux / magnitudes.len() as f32;

        // --- Pitch detection (autocorrelation on the windowed signal) ---
        let (pitch_hz, pitch_confidence) = self.estimate_pitch(&windowed);

        // --- Low-latency band snapshot + dominant frequency (short window) ---
        let (bands, dominant_hz) = self.compute_bands();

        // --- High-resolution low-frequency spectrum (long window, when enabled) ---
        self.compute_low_spectrum();

        // Store previous magnitudes for next onset calc.
        self.prev_magnitudes.clear();
        self.prev_magnitudes.extend_from_slice(&magnitudes);

        features.write(AudioFeatures {
            rms,
            peak,
            pitch_hz,
            pitch_confidence,
            spectral_centroid,
            onset,
            dominant_hz,
            tempo_bpm: self.rhythm.tempo_bpm(),
            tempo_strength: self.rhythm.tempo_strength(),
            bands,
        });

        Some(magnitudes)
    }

    /// Compute the log-banded magnitude snapshot and the dominant frequency from the most
    /// recent short window. The dominant frequency is the loudest spectral peak in a musical
    /// range, parabola-interpolated for sub-bin accuracy.
    fn compute_bands(&mut self) -> ([f32; NUM_BANDS], f32) {
        let mut bands = [0.0f32; NUM_BANDS];
        if self.frame.len() < FAST_FFT_SIZE {
            return (bands, 0.0);
        }
        let start = self.frame.len() - FAST_FFT_SIZE;
        for (dst, (&s, &w)) in self
            .fast_buf
            .iter_mut()
            .zip(self.frame[start..].iter().zip(&self.fast_window))
        {
            dst.re = s * w;
            dst.im = 0.0;
        }
        self.fast_fft
            .process_with_scratch(&mut self.fast_buf, &mut self.fast_scratch);

        let bin_hz = self.sample_rate / FAST_FFT_SIZE as f32;
        let half = FAST_FFT_SIZE / 2;
        let ln_lo = BAND_LO_HZ.ln();
        let ln_hi = BAND_HI_HZ.ln();
        let norm = 2.0 / FAST_FFT_SIZE as f32;
        let mut counts = [0u32; NUM_BANDS];

        // Dominant-peak search range (musical fundamentals + low harmonics).
        let dom_hi = 1000.0f32;
        let mut peak_k = 0usize;
        let mut peak_pow = 0.0f32;

        for k in 1..half {
            let f = k as f32 * bin_hz;
            let c = self.fast_buf[k];
            let power = c.re * c.re + c.im * c.im;
            if f >= BAND_LO_HZ && f <= BAND_HI_HZ {
                let t = (f.ln() - ln_lo) / (ln_hi - ln_lo);
                let b = ((t * NUM_BANDS as f32) as usize).min(NUM_BANDS - 1);
                bands[b] += power.sqrt() * norm;
                counts[b] += 1;
            }
            if f >= BAND_LO_HZ && f <= dom_hi && power > peak_pow {
                peak_pow = power;
                peak_k = k;
            }
        }
        for b in 0..NUM_BANDS {
            if counts[b] > 0 {
                bands[b] /= counts[b] as f32;
            }
        }

        // Parabolic interpolation around the peak for a smooth sub-bin frequency.
        let dominant_hz = if peak_k > 1 && peak_k + 1 < half {
            let mag = |i: usize| -> f32 {
                let c = self.fast_buf[i];
                (c.re * c.re + c.im * c.im).sqrt()
            };
            let a = mag(peak_k - 1);
            let b = mag(peak_k);
            let c = mag(peak_k + 1);
            let denom = a - 2.0 * b + c;
            let delta = if denom.abs() > 1e-9 {
                0.5 * (a - c) / denom
            } else {
                0.0
            };
            (peak_k as f32 + delta.clamp(-0.5, 0.5)) * bin_hz
        } else {
            peak_k as f32 * bin_hz
        };

        (bands, dominant_hz)
    }

    /// Compute the high-resolution low-frequency magnitude spectrum from the long window.
    /// Fills `self.low_spectrum` (raw magnitudes, bins 0..low_bins). No-op until enough
    /// history has accumulated. Only runs when `enable_low` is set.
    fn compute_low_spectrum(&mut self) {
        if !self.enable_low || self.frame.len() < LOW_FFT_SIZE {
            return;
        }
        let start = self.frame.len() - LOW_FFT_SIZE;
        for (dst, (&s, &w)) in self
            .long_buf
            .iter_mut()
            .zip(self.frame[start..].iter().zip(&self.long_window))
        {
            dst.re = s * w;
            dst.im = 0.0;
        }
        self.long_fft
            .process_with_scratch(&mut self.long_buf, &mut self.long_scratch);
        for k in 0..self.low_bins {
            let c = self.long_buf[k];
            self.low_spectrum[k] = (c.re * c.re + c.im * c.im).sqrt();
        }
    }

    /// The most recent high-resolution low-frequency magnitude spectrum (raw magnitudes).
    /// Zeros until enough audio has accumulated. Bin width = sample_rate / LOW_FFT_SIZE.
    pub fn low_spectrum(&self) -> &[f32] {
        &self.low_spectrum
    }

    /// The most recent tempogram (normalized 0..1 across TEMPO_BINS spanning BPM_LO..BPM_HI).
    /// All zeros unless rhythm analysis is enabled.
    pub fn tempogram(&self) -> &[f32] {
        self.rhythm.tempogram()
    }

    /// Magnitude spectrum via a planned real-input FFT (rustfft).
    /// Returns FFT_SIZE/2+1 magnitude values.
    fn compute_magnitude_spectrum(&mut self, samples: &[f32]) -> Vec<f32> {
        let n = samples.len();

        // Load the real signal into the complex FFT buffer (imag = 0).
        for (dst, &s) in self.fft_buf.iter_mut().zip(samples) {
            dst.re = s;
            dst.im = 0.0;
        }

        self.fft
            .process_with_scratch(&mut self.fft_buf, &mut self.fft_scratch);

        // Keep the non-redundant lower half (0 .. N/2).
        let half = n / 2 + 1;
        let mut magnitudes = Vec::with_capacity(half);
        for c in &self.fft_buf[..half] {
            magnitudes.push((c.re * c.re + c.im * c.im).sqrt());
        }
        magnitudes
    }

    /// Autocorrelation-based pitch estimation.
    /// Returns (frequency_hz, confidence). Confidence is the normalized
    /// autocorrelation peak height (0..1).
    fn estimate_pitch(&self, samples: &[f32]) -> (f32, f32) {
        let n = samples.len();

        // Autocorrelation for lags corresponding to 20 Hz .. 500 Hz.
        let min_lag = (self.sample_rate / 500.0) as usize;
        let max_lag = (self.sample_rate / 20.0).min(n as f32 - 1.0) as usize;

        if max_lag <= min_lag || max_lag >= n {
            return (0.0, 0.0);
        }

        // R(0) for normalization.
        let r0: f64 = samples.iter().map(|&s| (s as f64) * (s as f64)).sum();
        if r0 < 1e-12 {
            return (0.0, 0.0);
        }

        let mut best_lag = min_lag;
        let mut best_r = f64::MIN;

        for lag in min_lag..=max_lag {
            let mut r = 0.0f64;
            for i in 0..(n - lag) {
                r += samples[i] as f64 * samples[i + lag] as f64;
            }
            if r > best_r {
                best_r = r;
                best_lag = lag;
            }
        }

        let confidence = (best_r / r0).max(0.0).min(1.0) as f32;
        let freq = self.sample_rate / best_lag as f32;

        // Only report pitch if confidence is reasonable.
        if confidence > 0.3 {
            (freq, confidence)
        } else {
            (0.0, confidence)
        }
    }
}

/// Spawn the analysis loop on a dedicated thread. Returns the join handle.
pub fn spawn_analysis_thread(
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    sample_rate: u32,
) -> std::thread::JoinHandle<()> {
    std::thread::Builder::new()
        .name("chelys-analysis".into())
        .spawn(move || {
            let mut analyzer = Analyzer::new(sample_rate);
            loop {
                if let Some(magnitudes) = analyzer.process(&ring, &features) {
                    // Publish the latest spectrum for the spectrograph.
                    if let Ok(mut buf) = spectrum_buf.lock() {
                        buf.clear();
                        buf.extend_from_slice(&magnitudes);
                    }
                }
                // Sleep briefly to yield CPU. With a real FFT this is cheap, so a
                // short interval gives crisp time resolution (~500 frames/sec ceiling).
                std::thread::sleep(std::time::Duration::from_millis(2));
            }
        })
        .expect("Failed to spawn analysis thread")
}

/// Like [`spawn_analysis_thread`], but also enables rhythm analysis and publishes the tempogram
/// (normalized 0..1 across the BPM bank) into `tempogram_buf`. Tempo estimate + strength are
/// also written into `AudioFeatures`. Used by rhythm-oriented exhibits.
pub fn spawn_analysis_thread_with_rhythm(
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    tempogram_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    sample_rate: u32,
) -> std::thread::JoinHandle<()> {
    std::thread::Builder::new()
        .name("chelys-analysis".into())
        .spawn(move || {
            let mut analyzer = Analyzer::new(sample_rate);
            analyzer.enable_rhythm = true;
            loop {
                if let Some(magnitudes) = analyzer.process(&ring, &features) {
                    if let Ok(mut buf) = spectrum_buf.lock() {
                        buf.clear();
                        buf.extend_from_slice(&magnitudes);
                    }
                }
                if let Ok(mut buf) = tempogram_buf.lock() {
                    buf.clear();
                    buf.extend_from_slice(analyzer.tempogram());
                }
                std::thread::sleep(std::time::Duration::from_millis(2));
            }
        })
        .expect("Failed to spawn analysis thread")
}
pub fn spawn_analysis_thread_with_low(
    ring: Arc<RingBuffer>,
    features: Arc<FeatureBuffer>,
    spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    low_spectrum_buf: Arc<std::sync::Mutex<Vec<f32>>>,
    sample_rate: u32,
) -> std::thread::JoinHandle<()> {
    std::thread::Builder::new()
        .name("chelys-analysis".into())
        .spawn(move || {
            let mut analyzer = Analyzer::new(sample_rate);
            analyzer.enable_low = true;
            loop {
                if let Some(magnitudes) = analyzer.process(&ring, &features) {
                    if let Ok(mut buf) = spectrum_buf.lock() {
                        buf.clear();
                        buf.extend_from_slice(&magnitudes);
                    }
                    if let Ok(mut buf) = low_spectrum_buf.lock() {
                        buf.clear();
                        buf.extend_from_slice(analyzer.low_spectrum());
                    }
                }
                std::thread::sleep(std::time::Duration::from_millis(2));
            }
        })
        .expect("Failed to spawn analysis thread")
}
