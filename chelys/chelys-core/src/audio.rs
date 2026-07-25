//! Audio capture via cpal (WASAPI on Windows, with ASIO as a future option).
//!
//! Opens the default input device, captures mono samples at the device's preferred
//! sample rate, and pushes them into a lock-free ring buffer that the analysis thread
//! can drain without blocking the audio callback.

use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{Device, Host, SampleFormat, Stream, StreamConfig};
use log::{error, info};
use std::sync::Arc;

use crate::bridge::RingBuffer;

/// Information about the active audio capture session.
pub struct AudioInfo {
    pub device_name: String,
    pub sample_rate: u32,
    pub channels: u16,
}

/// A running audio capture stream. Dropping this stops capture.
pub struct AudioCapture {
    _stream: Stream,
    pub info: AudioInfo,
}

impl AudioCapture {
    /// Open the default input device and begin capturing into `ring`.
    ///
    /// The ring buffer receives mono f32 samples (channel 0 if the device is stereo).
    /// This function blocks briefly while the device is configured, then returns
    /// immediately; audio flows on a dedicated real-time thread managed by cpal.
    pub fn open(ring: Arc<RingBuffer>) -> Result<Self, String> {
        let host: Host = cpal::default_host();
        info!("Audio host: {}", host.id().name());

        let device: Device = host
            .default_input_device()
            .ok_or("No default input device found")?;

        let device_name = device
            .name()
            .unwrap_or_else(|_| "(unknown)".into());
        info!("Input device: {}", device_name);

        let supported = device
            .supported_input_configs()
            .map_err(|e| format!("Failed to query input configs: {e}"))?;

        // Log available configurations.
        let configs: Vec<_> = supported.collect();
        for cfg in &configs {
            info!(
                "  supported: channels={}, sample_rate={}..{}, format={:?}",
                cfg.channels(),
                cfg.min_sample_rate().0,
                cfg.max_sample_rate().0,
                cfg.sample_format(),
            );
        }

        let default_config = device
            .default_input_config()
            .map_err(|e| format!("Failed to get default input config: {e}"))?;

        let sample_rate = default_config.sample_rate().0;
        let channels = default_config.channels();
        let sample_format = default_config.sample_format();

        info!(
            "Using: {} ch, {} Hz, {:?}",
            channels, sample_rate, sample_format
        );

        let config: StreamConfig = default_config.into();
        let ch = channels as usize;

        let err_fn = |e: cpal::StreamError| error!("Audio stream error: {e}");

        let stream = match sample_format {
            SampleFormat::F32 => {
                let ring = Arc::clone(&ring);
                device
                    .build_input_stream(
                        &config,
                        move |data: &[f32], _: &cpal::InputCallbackInfo| {
                            // Extract channel 0 (mono) from interleaved samples.
                            for frame in data.chunks(ch) {
                                if let Some(&s) = frame.first() {
                                    ring.push(s);
                                }
                            }
                        },
                        err_fn,
                        None,
                    )
                    .map_err(|e| format!("Failed to build f32 input stream: {e}"))?
            }
            SampleFormat::I16 => {
                let ring = Arc::clone(&ring);
                device
                    .build_input_stream(
                        &config,
                        move |data: &[i16], _: &cpal::InputCallbackInfo| {
                            for frame in data.chunks(ch) {
                                if let Some(&s) = frame.first() {
                                    ring.push(s as f32 / 32768.0);
                                }
                            }
                        },
                        err_fn,
                        None,
                    )
                    .map_err(|e| format!("Failed to build i16 input stream: {e}"))?
            }
            SampleFormat::I32 => {
                let ring = Arc::clone(&ring);
                device
                    .build_input_stream(
                        &config,
                        move |data: &[i32], _: &cpal::InputCallbackInfo| {
                            for frame in data.chunks(ch) {
                                if let Some(&s) = frame.first() {
                                    ring.push(s as f32 / 2_147_483_648.0);
                                }
                            }
                        },
                        err_fn,
                        None,
                    )
                    .map_err(|e| format!("Failed to build i32 input stream: {e}"))?
            }
            _ => return Err(format!("Unsupported sample format: {sample_format:?}")),
        };

        stream.play().map_err(|e| format!("Failed to start stream: {e}"))?;
        info!("Audio capture running.");

        Ok(AudioCapture {
            _stream: stream,
            info: AudioInfo {
                device_name,
                sample_rate,
                channels,
            },
        })
    }
}
