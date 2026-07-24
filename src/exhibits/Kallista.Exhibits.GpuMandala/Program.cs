namespace Kallista.Exhibits.GpuMandala;

using System.Drawing;
using System.Linq;
using Kallista.Canvas;
using Kallista.Gpu;
using NAudio.Wave;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--capture")
        {
            RunCapture(args);
            return;
        }

        if (args.Length >= 1 && args[0] == "--audioprobe")
        {
            RunAudioProbe(args);
            return;
        }

        Application.Run(new GpuSketchForm(new GpuMandalaSketch()));
    }

    /// <summary>
    /// Telemetry tap for the voice. Drives the GrainBowlSynth headless (no device) through a
    /// scripted sequence -- a grain-level ramp and struck bowls of a few sizes -- writes the
    /// result to a WAV, and logs per-segment RMS/peak. Verifies that the grain bed tracks the
    /// activity level, that bowls ring and decay, and that nothing clips.
    /// </summary>
    static void RunAudioProbe(string[] args)
    {
        string outDir = args.Length >= 2 ? args[1] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string wavPath = Path.Combine(outDir, "mandala_audio_probe.wav");
        string log = Path.Combine(outDir, "_mandala_audio_probe.log");

        var synth = new GrainBowlSynth { Level = 0.7f };
        int sr = synth.WaveFormat.SampleRate;
        File.WriteAllText(log, "Mandala audio probe: grain bed + bowl strikes\n\n");

        // (label, grainLevel, seconds, strikeSize (>=0 fires one bowl at segment start))
        (string label, float grain, double sec, float strike)[] segments =
        {
            ("silence",       0.00f, 1.5, -1f),
            ("faint grain",   0.15f, 2.5, -1f),
            ("small bowl",    0.15f, 3.0, 0.15f),
            ("busy grain",    0.60f, 2.5, -1f),
            ("mid bowl",      0.20f, 3.5, 0.5f),
            ("big bowl",      0.10f, 5.0, 1.0f),
            ("silence tail",  0.00f, 2.0, -1f),
        };

        const int block = 1024;
        float[] buf = new float[block * 2];
        using var writer = new WaveFileWriter(wavPath, synth.WaveFormat);

        foreach (var (label, grain, sec, strike) in segments)
        {
            synth.SetGrain(grain, true);
            if (strike >= 0f) synth.Strike(strike);
            int totalFrames = (int)(sec * sr);
            int done = 0;
            double sumSq = 0; double peak = 0; long nSamp = 0;
            while (done < totalFrames)
            {
                int frames = Math.Min(block, totalFrames - done);
                synth.Read(buf, 0, frames * 2);
                writer.WriteSamples(buf, 0, frames * 2);
                for (int i = 0; i < frames; i++)
                {
                    float v = buf[i * 2];
                    sumSq += v * v; nSamp++;
                    double a = Math.Abs(v);
                    if (a > peak) peak = a;
                }
                done += frames;
            }
            double rms = Math.Sqrt(sumSq / Math.Max(1, nSamp));
            File.AppendAllText(log, $"{label,-14} grain={grain:0.00} strike={strike,5:0.00}  RMS={rms:0.0000}  peak={peak:0.000}\n");
        }

        File.AppendAllText(log, $"\nWAV: {wavPath}\n");
    }

    /// <summary>
    /// Headless capture harness. Drives a chosen Mode (Rain/Reveal) and dumps PNG snapshots
    /// at fixed frame counts. Usage:
    ///   Kallista.Exhibits.GpuMandala.exe --capture &lt;mode&gt; [outDir]
    /// where &lt;mode&gt; is Rain or Reveal.
    /// </summary>
    static void RunCapture(string[] args)
    {
        string mode = args.Length >= 2 ? args[1] : "Reveal";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_capture.log");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(log, $"  UNHANDLED: {e.ExceptionObject}\n");

        try
        {
            var sketch = new GpuMandalaSketch();
            Configure(sketch, "Mode", mode);
            Configure(sketch, "Sweep", "Off");

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(80, 80),
                ClientSize = new Size(600, 600),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin mandala {mode}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 60, 300, 900, 2000 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"mandala_{mode.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
                    host.RequestScreenshot(path);
                    nextShot++;
                }
                else if (nextShot >= shots.Length && f.FrameCount >= shots[^1] + 60)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount}\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {mode}: {ex}\n");
        }
    }

    static void Configure(GpuMandalaSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = 0;
        for (int i = 0; i < opt.Choices.Count; i++)
        {
            if (string.Equals(opt.Choices[i], choice, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        opt.OnSelected(idx);
    }
}
