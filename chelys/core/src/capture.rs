//! Reusable frame-capture harness: a timer that fires every `interval` seconds, a run
//! folder with a CSV log, and a helper to read a rendered frame back from the GPU and write
//! it as a PNG. Lets any exhibit be driven from a clip and record correlated frames.

use std::io::Write;
use std::path::PathBuf;

use crate::gpu::GpuContext;

/// A timed frame-capture session writing into a fresh timestamped run folder.
pub struct FrameCapture {
    interval: f32,
    timer: f32,
    /// Wall-clock seconds since capture began (recorded per frame in the CSV).
    pub elapsed: f32,
    dir: PathBuf,
    log: std::fs::File,
    index: u32,
}

impl FrameCapture {
    /// Create a run folder `<KALLISTA_CAPTURES|captures>/<prefix>_run_<ts>/` with a CSV log
    /// whose first line is `header`. Returns None if the folder or log can't be created.
    pub fn new(prefix: &str, interval: f32, header: &str) -> Option<Self> {
        let base = std::env::var("KALLISTA_CAPTURES").unwrap_or_else(|_| "captures".into());
        let ts = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let dir = PathBuf::from(base).join(format!("{prefix}_run_{ts}"));
        if let Err(e) = std::fs::create_dir_all(&dir) {
            log::error!("capture: cannot create {}: {e}", dir.display());
            return None;
        }
        let mut log = match std::fs::File::create(dir.join("capture_log.csv")) {
            Ok(f) => f,
            Err(e) => {
                log::error!("capture: cannot create log: {e}");
                return None;
            }
        };
        let _ = writeln!(log, "{header}");
        log::warn!("capture run -> {} (every {:.1}s)", dir.display(), interval);
        Some(FrameCapture {
            interval,
            timer: 0.0,
            elapsed: 0.0,
            dir,
            log,
            index: 0,
        })
    }

    /// Advance the timer; returns true on the frames that should be captured.
    pub fn tick(&mut self, dt: f32) -> bool {
        self.timer += dt;
        self.elapsed += dt;
        if self.timer >= self.interval {
            self.timer = 0.0;
            true
        } else {
            false
        }
    }

    /// The next frame's index, file name, and full path (advances the index).
    pub fn next_path(&mut self) -> (u32, String, PathBuf) {
        let idx = self.index;
        let name = format!("frame_{idx:04}.png");
        self.index += 1;
        let path = self.dir.join(&name);
        (idx, name, path)
    }

    /// Append a pre-formatted CSV row.
    pub fn log_row(&mut self, row: &str) {
        let _ = writeln!(self.log, "{row}");
        let _ = self.log.flush();
    }
}

/// Map a readback buffer (a BGRA/RGBA copy of the frame) and write it as a PNG. Blocks
/// briefly on the GPU. `padded_bpr` is the row stride used for the texture-to-buffer copy.
pub fn write_png(
    ctx: &GpuContext,
    buf: &wgpu::Buffer,
    w: u32,
    h: u32,
    padded_bpr: u32,
    path: &std::path::Path,
) -> bool {
    let slice = buf.slice(..);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |r| {
        let _ = tx.send(r);
    });
    let _ = ctx.device.poll(wgpu::Maintain::Wait);
    if !matches!(rx.recv(), Ok(Ok(()))) {
        log::error!("capture: buffer map failed");
        return false;
    }
    let data = slice.get_mapped_range();
    let bgra = matches!(
        ctx.format(),
        wgpu::TextureFormat::Bgra8UnormSrgb | wgpu::TextureFormat::Bgra8Unorm
    );
    let mut rgba = vec![0u8; (w * h * 4) as usize];
    for y in 0..h as usize {
        let row_off = y * padded_bpr as usize;
        for x in 0..w as usize {
            let s = row_off + x * 4;
            let d = (y * w as usize + x) * 4;
            if bgra {
                rgba[d] = data[s + 2];
                rgba[d + 1] = data[s + 1];
                rgba[d + 2] = data[s];
                rgba[d + 3] = data[s + 3];
            } else {
                rgba[d] = data[s];
                rgba[d + 1] = data[s + 1];
                rgba[d + 2] = data[s + 2];
                rgba[d + 3] = data[s + 3];
            }
        }
    }
    drop(data);
    buf.unmap();

    let file = match std::fs::File::create(path) {
        Ok(f) => f,
        Err(e) => {
            log::error!("capture: cannot create {}: {e}", path.display());
            return false;
        }
    };
    let mut enc = png::Encoder::new(std::io::BufWriter::new(file), w, h);
    enc.set_color(png::ColorType::Rgba);
    enc.set_depth(png::BitDepth::Eight);
    match enc.write_header().and_then(|mut wr| wr.write_image_data(&rgba)) {
        Ok(()) => true,
        Err(e) => {
            log::error!("capture: png encode failed: {e}");
            false
        }
    }
}
