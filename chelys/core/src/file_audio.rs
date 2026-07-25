//! File-based audio source: reads a WAV file and pumps its samples into the ring buffer at
//! real time, so the whole analysis + exhibit pipeline can run headless (no live input).
//! This is what lets experiments be driven from audio clips instead of a person playing.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use crate::bridge::RingBuffer;

/// A running file-audio playback thread. Dropping this does not stop playback; keep it alive.
pub struct FileAudio {
    _thread: std::thread::JoinHandle<()>,
    pub sample_rate: u32,
    /// Set true once the clip has finished (only meaningful when not looping).
    pub done: Arc<AtomicBool>,
}

impl FileAudio {
    /// Open a WAV file and begin feeding its (mono-downmixed) samples into `ring` in real time.
    pub fn open(path: &str, ring: Arc<RingBuffer>, looping: bool) -> Result<Self, String> {
        let reader = hound::WavReader::open(path).map_err(|e| format!("open {path}: {e}"))?;
        let spec = reader.spec();
        let channels = spec.channels.max(1) as usize;
        let sample_rate = spec.sample_rate;

        // Decode all samples to f32, then downmix to mono.
        let interleaved: Vec<f32> = match spec.sample_format {
            hound::SampleFormat::Float => reader
                .into_samples::<f32>()
                .map(|s| s.unwrap_or(0.0))
                .collect(),
            hound::SampleFormat::Int => {
                let denom = (1i64 << (spec.bits_per_sample - 1)) as f32;
                reader
                    .into_samples::<i32>()
                    .map(|s| s.unwrap_or(0) as f32 / denom)
                    .collect()
            }
        };
        let mono: Vec<f32> = interleaved
            .chunks(channels)
            .map(|f| f.iter().copied().sum::<f32>() / channels as f32)
            .collect();

        log::info!(
            "File audio: {path} ({} Hz, {} ch, {} mono samples, {:.1}s)",
            sample_rate,
            channels,
            mono.len(),
            mono.len() as f32 / sample_rate as f32
        );

        let done = Arc::new(AtomicBool::new(false));
        let done_thread = Arc::clone(&done);

        // Feed the ring in ~10 ms chunks, paced to wall-clock time so downstream features
        // behave exactly as they would for live input.
        let chunk = (sample_rate as usize / 100).max(1);
        let period = Duration::from_secs_f64(chunk as f64 / sample_rate as f64);

        let thread = std::thread::Builder::new()
            .name("chelys-file-audio".into())
            .spawn(move || {
                let mut pos = 0usize;
                let mut next = Instant::now();
                loop {
                    let end = (pos + chunk).min(mono.len());
                    for &s in &mono[pos..end] {
                        ring.push(s);
                    }
                    pos = end;
                    if pos >= mono.len() {
                        if looping {
                            pos = 0;
                        } else {
                            done_thread.store(true, Ordering::Release);
                            return;
                        }
                    }
                    next += period;
                    let now = Instant::now();
                    if next > now {
                        std::thread::sleep(next - now);
                    } else {
                        next = now;
                    }
                }
            })
            .map_err(|e| format!("spawn file-audio thread: {e}"))?;

        Ok(FileAudio {
            _thread: thread,
            sample_rate,
            done,
        })
    }
}
