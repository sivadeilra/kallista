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
        File.WriteAllText(log, "Mandala audio probe: grain bed + bowls + stereo\n" +
            "expect: pan<0 => L louder than R; pan>0 => R louder; width raises L/R difference\n\n");

        // (label, grain, seconds, strikeSize (>=0 fires), strikePan, grainPan, grainWidth)
        (string label, float grain, double sec, float strike, float sPan, float gPan, float gWidth)[] segments =
        {
            ("silence",        0.00f, 1.5, -1f, 0f,  0.0f, 0.3f),
            ("grain centre",   0.40f, 2.0, -1f, 0f,  0.0f, 0.3f),
            ("grain LEFT",     0.40f, 2.0, -1f, 0f, -0.9f, 0.3f),
            ("grain RIGHT",    0.40f, 2.0, -1f, 0f,  0.9f, 0.3f),
            ("grain WIDE",     0.40f, 2.0, -1f, 0f,  0.0f, 1.0f),
            ("bowl LEFT",      0.10f, 3.0, 0.5f, -0.9f, 0.0f, 0.3f),
            ("bowl RIGHT",     0.10f, 3.0, 0.5f,  0.9f, 0.0f, 0.3f),
            ("silence tail",   0.00f, 2.0, -1f, 0f,  0.0f, 0.3f),
        };

        const int block = 1024;
        float[] buf = new float[block * 2];
        using var writer = new WaveFileWriter(wavPath, synth.WaveFormat);

        foreach (var (label, grain, sec, strike, sPan, gPan, gWidth) in segments)
        {
            synth.SetGrain(grain, true, gPan, gWidth);
            if (strike >= 0f) synth.Strike(strike, sPan);
            int totalFrames = (int)(sec * sr);
            int done = 0;
            double sumL = 0, sumR = 0; double peak = 0; long nSamp = 0;
            while (done < totalFrames)
            {
                int frames = Math.Min(block, totalFrames - done);
                synth.Read(buf, 0, frames * 2);
                writer.WriteSamples(buf, 0, frames * 2);
                for (int i = 0; i < frames; i++)
                {
                    float l = buf[i * 2], r = buf[i * 2 + 1];
                    sumL += l * l; sumR += r * r; nSamp++;
                    double a = Math.Max(Math.Abs(l), Math.Abs(r));
                    if (a > peak) peak = a;
                }
                done += frames;
            }
            double rmsL = Math.Sqrt(sumL / Math.Max(1, nSamp));
            double rmsR = Math.Sqrt(sumR / Math.Max(1, nSamp));
            File.AppendAllText(log, $"{label,-14} RMS_L={rmsL:0.0000}  RMS_R={rmsR:0.0000}  L/R={(rmsR > 1e-6 ? rmsL / rmsR : 0):0.00}  peak={peak:0.000}\n");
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
