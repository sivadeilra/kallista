namespace Kallista.Exhibits.GpuChorus;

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

        Application.Run(new GpuSketchForm(new GpuChorusSketch()));
    }

    /// <summary>
    /// Telemetry tap for the voice. Drives the DroneSynth headless (no audio device) through a
    /// scripted coherence sweep, writes the result to a WAV, and logs -- per plateau -- the mean
    /// RMS and the envelope modulation depth (coefficient of variation of windowed RMS). The
    /// detune-collapse is working if the modulation depth FALLS as coherence r rises: beating at
    /// low r (spread partials) resolving to a steady tone at high r (partials in unison).
    /// </summary>
    static void RunAudioProbe(string[] args)
    {
        string outDir = args.Length >= 2 ? args[1] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string wavPath = Path.Combine(outDir, "chorus_audio_probe.wav");
        string log = Path.Combine(outDir, "_audio_probe.log");

        var synth = new DroneSynth { Tremolo = false, Level = 0.5f };
        int sr = synth.WaveFormat.SampleRate;
        (float r, double sec)[] segments =
        {
            (0.03f, 3), (0.30f, 3), (0.60f, 3), (0.90f, 3), (0.99f, 3), (0.30f, 3), (0.03f, 3),
        };

        File.WriteAllText(log, "Chorus audio probe: detune-collapse verification\n" +
            "expect: envelope modulation (cov) FALLS and stays audible as r rises\n\n");

        const int block = 1024;
        float[] buf = new float[block * 2];
        using var writer = new WaveFileWriter(wavPath, synth.WaveFormat);

        foreach (var (r, sec) in segments)
        {
            synth.SetControl(r, 0f, true);
            int totalFrames = (int)(sec * sr);
            int done = 0;
            var rmsWindows = new List<double>();
            double peak = 0;
            while (done < totalFrames)
            {
                int frames = Math.Min(block, totalFrames - done);
                synth.Read(buf, 0, frames * 2);
                writer.WriteSamples(buf, 0, frames * 2);
                double s = 0;
                for (int i = 0; i < frames; i++)
                {
                    float v = buf[i * 2];
                    s += v * v;
                    double a = Math.Abs(v);
                    if (a > peak) peak = a;
                }
                rmsWindows.Add(Math.Sqrt(s / frames));
                done += frames;
            }

            // Discard the first third (parameter settling), then measure modulation depth.
            var stable = rmsWindows.Skip(rmsWindows.Count / 3).ToList();
            double mean = stable.Average();
            double sd = Math.Sqrt(stable.Select(x => (x - mean) * (x - mean)).Average());
            double cov = mean > 1e-9 ? sd / mean : 0;
            double detune = 0.03 * (1.0 - r);
            File.AppendAllText(log,
                $"r={r:0.00}  detune={detune:0.0000}  meanRMS={mean:0.0000}  peak={peak:0.000}  envMod(cov)={cov:0.0000}\n");
        }

        File.AppendAllText(log, $"\nWAV: {wavPath}\n");
    }

    /// <summary>
    /// Headless capture harness. Drives a chosen Coupling mode, renders it in a small
    /// window and dumps PNG snapshots at fixed frame counts so the tuning can be inspected
    /// offline. Usage:
    ///   Kallista.Exhibits.GpuChorus.exe --capture &lt;coupling&gt; [outDir]
    /// where &lt;coupling&gt; is Local|Ring|Wide.
    /// </summary>
    static void RunCapture(string[] args)
    {
        string coupling = args.Length >= 2 ? args[1] : "Ring";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_capture.log");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(log, $"  UNHANDLED: {e.ExceptionObject}\n");

        try
        {
            var sketch = new GpuChorusSketch();
            Configure(sketch, "Coupling", coupling);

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

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin chorus {coupling}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 200, 600, 1400 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"chorus_{coupling.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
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
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {coupling}: {ex}\n");
        }
    }

    static void Configure(GpuChorusSketch sketch, string optionName, string choice)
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
