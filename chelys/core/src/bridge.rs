//! Lock-free data bridge between the audio callback and the render/analysis thread.
//!
//! Two structures:
//! - `RingBuffer`: a single-producer, single-consumer ring buffer for raw audio samples.
//!   The audio callback pushes; the analysis side drains.
//! - `FeatureBuffer`: a small fixed struct of audio features, written by analysis,
//!   read by the render thread. Uses a sequence lock for tear-free reads without blocking.

use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

// ---- Ring buffer (SPSC, lock-free) ----

/// A fixed-capacity ring buffer for f32 audio samples.
/// One thread pushes (audio callback), one thread drains (analysis).
/// If the buffer is full, new samples overwrite the oldest (the audio must not block).
pub struct RingBuffer {
    buf: Box<[std::cell::UnsafeCell<f32>]>,
    capacity: usize,
    write_pos: AtomicU32,
    read_pos: AtomicU32,
}

// Safety: the ring buffer is designed for single-producer (audio callback) and
// single-consumer (analysis thread) use. The atomic positions ensure visibility.
unsafe impl Send for RingBuffer {}
unsafe impl Sync for RingBuffer {}

impl RingBuffer {
    /// Create a ring buffer with the given capacity (should be a power of two).
    pub fn new(capacity: usize) -> Self {
        let capacity = capacity.next_power_of_two();
        let buf: Vec<std::cell::UnsafeCell<f32>> =
            (0..capacity).map(|_| std::cell::UnsafeCell::new(0.0)).collect();
        RingBuffer {
            buf: buf.into_boxed_slice(),
            capacity,
            write_pos: AtomicU32::new(0),
            read_pos: AtomicU32::new(0),
        }
    }

    /// Push one sample. Called from the audio callback — must never block.
    /// If the buffer is full, the oldest sample is silently dropped.
    pub fn push(&self, sample: f32) {
        let w = self.write_pos.load(Ordering::Relaxed);
        let r = self.read_pos.load(Ordering::Acquire);
        let mask = (self.capacity - 1) as u32;

        // If full, advance read pointer (drop oldest).
        if w.wrapping_sub(r) >= self.capacity as u32 {
            self.read_pos.store(r.wrapping_add(1), Ordering::Release);
        }

        let idx = (w & mask) as usize;
        // Safety: single producer, index is within bounds.
        unsafe { *self.buf[idx].get() = sample; }
        self.write_pos.store(w.wrapping_add(1), Ordering::Release);
    }

    /// Drain all available samples into `out`. Returns the number of samples written.
    /// Called from the analysis thread.
    pub fn drain(&self, out: &mut Vec<f32>) -> usize {
        let w = self.write_pos.load(Ordering::Acquire);
        let r = self.read_pos.load(Ordering::Relaxed);
        let mask = (self.capacity - 1) as u32;

        let available = w.wrapping_sub(r) as usize;
        out.clear();
        out.reserve(available);

        for i in 0..available as u32 {
            let idx = (r.wrapping_add(i) & mask) as usize;
            // Safety: single consumer, index is within bounds, producer won't
            // overwrite these slots because we haven't advanced read_pos yet.
            let s = unsafe { *self.buf[idx].get() };
            out.push(s);
        }

        self.read_pos.store(w, Ordering::Release);
        available
    }
}

// ---- Feature buffer (sequence-locked, tear-free) ----

/// Number of log-spaced bands in the low-latency spectral snapshot (`AudioFeatures::bands`).
pub const NUM_BANDS: usize = 64;

/// Audio features extracted by the analysis thread, consumed by the render thread.
/// Updated once per analysis frame (~60-120 Hz), read once per render frame.
#[derive(Clone, Copy, Debug)]
#[repr(C)]
pub struct AudioFeatures {
    /// RMS amplitude (0..~1).
    pub rms: f32,
    /// Peak amplitude in the current window.
    pub peak: f32,
    /// Estimated fundamental pitch in Hz (0 if unpitched / silent).
    pub pitch_hz: f32,
    /// Pitch confidence (0..1).
    pub pitch_confidence: f32,
    /// Spectral centroid in Hz (brightness).
    pub spectral_centroid: f32,
    /// Onset strength (0 = steady, >0 = transient detected).
    pub onset: f32,
    /// Dominant frequency (Hz) — the single loudest spectral peak over a short (~43 ms)
    /// window. A raw, low-latency "what is the plate being shaken at" reading.
    pub dominant_hz: f32,
    /// Estimated tempo in BPM (0 if no rhythm detected). Peak of the tempogram.
    pub tempo_bpm: f32,
    /// Strength/confidence of the tempo estimate (0..1). Low = no clear pulse.
    pub tempo_strength: f32,
    /// Low-latency log-banded magnitude spectrum (short-window FFT) for timbral drive.
    pub bands: [f32; NUM_BANDS],
}

impl Default for AudioFeatures {
    fn default() -> Self {
        AudioFeatures {
            rms: 0.0,
            peak: 0.0,
            pitch_hz: 0.0,
            pitch_confidence: 0.0,
            spectral_centroid: 0.0,
            onset: 0.0,
            dominant_hz: 0.0,
            tempo_bpm: 0.0,
            tempo_strength: 0.0,
            bands: [0.0; NUM_BANDS],
        }
    }
}

/// A sequence-locked buffer for `AudioFeatures`. The writer (analysis thread) bumps
/// a sequence number before and after writing; the reader (render thread) retries if
/// it catches a torn write. No mutex, no allocation, no blocking.
pub struct FeatureBuffer {
    seq: AtomicU64,
    data: std::cell::UnsafeCell<AudioFeatures>,
}

unsafe impl Send for FeatureBuffer {}
unsafe impl Sync for FeatureBuffer {}

impl FeatureBuffer {
    pub fn new() -> Self {
        FeatureBuffer {
            seq: AtomicU64::new(0),
            data: std::cell::UnsafeCell::new(AudioFeatures::default()),
        }
    }

    /// Write new features. Called from the analysis thread only.
    pub fn write(&self, features: AudioFeatures) {
        // Odd sequence = write in progress.
        let s = self.seq.load(Ordering::Relaxed);
        self.seq.store(s.wrapping_add(1), Ordering::Release);
        // Safety: single writer.
        unsafe { *self.data.get() = features; }
        self.seq.store(s.wrapping_add(2), Ordering::Release);
    }

    /// Read the latest features. Retries if a write is in progress.
    /// Called from the render thread.
    pub fn read(&self) -> AudioFeatures {
        loop {
            let s1 = self.seq.load(Ordering::Acquire);
            if s1 & 1 != 0 {
                // Write in progress — spin (extremely brief; one struct copy).
                std::hint::spin_loop();
                continue;
            }
            // Safety: single writer, and s1 is even so no write is in progress.
            let data = unsafe { *self.data.get() };
            let s2 = self.seq.load(Ordering::Acquire);
            if s1 == s2 {
                return data;
            }
            // Sequence changed — retry.
            std::hint::spin_loop();
        }
    }
}
