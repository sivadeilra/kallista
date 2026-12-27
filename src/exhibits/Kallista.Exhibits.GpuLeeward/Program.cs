using System.Drawing;
using Kallista.Canvas;
using Kallista.Gpu;
using NAudio.Wave;

namespace Kallista.Exhibits.GpuLeeward;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--bake-assets")
        {
            AssetBaker.BakeAll(args[1], args[2]);
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--capture")
        {
            RunCapture(args);
            return;
        }

        Application.Run(new GpuSketchForm(new GpuLeewardSketch()));
    }

    /// <summary>
    /// Headless capture harness.
    /// Usage: --capture [ensemble] [palette] [camera] [seed] [reading] [sandRate] [outPrefix]
    /// </summary>
    static void RunCapture(string[] args)
    {
        string ensemble  = args.Length >= 2 ? args[1] : "Caesar & Solids";
        string palette   = args.Length >= 3 ? args[2] : "Silica & Marble";
        string camera    = args.Length >= 4 ? args[3] : "Three-Quarter";
        int seed         = args.Length >= 5 && int.TryParse(args[4], out int sv) ? sv : 1;
        string reading   = args.Length >= 6 ? args[5] : "Vitrine";
        double sandRate  = args.Length >= 7 && double.TryParse(args[6], System.Globalization.CultureInfo.InvariantCulture, out double sr) ? sr : 1.35;
        string prefix    = args.Length >= 8 ? args[7] : "leeward";
        string weather   = args.Length >= 9 ? args[8] : "Living World";
        string blurOpt   = args.Length >= 10 ? args[9] : "On";
        string medium    = args.Length >= 11 ? args[10] : "Sand";
        string cycle     = args.Length >= 12 ? args[11] : "Tableau Cycle";

        string outDir = @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_leeward.log");

        try
        {
            var sketch = new GpuLeewardSketch { EnableLiveAudio = false };
            Configure(sketch, "Ensemble", ensemble);
            Configure(sketch, "Cycle", cycle);
            Configure(sketch, "Medium", medium);
            Configure(sketch, "Weather", weather);
            Configure(sketch, "Motion Blur", blurOpt);
            Configure(sketch, "Palette", palette);
            Configure(sketch, "Camera", camera);
            Configure(sketch, "Reading", reading);
            sketch.SetSeed(seed);
            ((IConfigurableSketch)sketch).Sliders.First(s => s.Name == "Sand").OnChanged?.Invoke(sandRate);

            string wavPath = Path.Combine(outDir, $"{prefix}.wav");
            using var wavWriter = new WaveFileWriter(wavPath, sketch.AudioSynth.WaveFormat);
            float[] audioBlock = new float[768 * 2]; // 16 ms @ 48 kHz stereo per sim frame

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(60, 40),
                ClientSize = new Size(1280, 800),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin {prefix} ({ensemble} / {weather} / {palette})\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 900, 1480, 1800, 2440, 2720 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                int nRead = sketch.AudioSynth.Read(audioBlock, 0, audioBlock.Length);
                wavWriter.WriteSamples(audioBlock, 0, nRead);

                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"{prefix}_{shots[nextShot]:0000}.png");
                    File.AppendAllText(log, $"  frame {f.FrameCount,4}: {sketch.WeatherSummary}\n");
                    host.RequestScreenshot(path);
                    nextShot++;
                }
                else if (nextShot >= shots.Length && f.FrameCount >= shots[^1] + 20)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount} ({sketch.WeatherSummary})\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR: {ex}\n");
            Console.Error.WriteLine(ex);
        }
    }

    static void Configure(GpuLeewardSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = Array.FindIndex(opt.Choices.ToArray(), c => c.Contains(choice, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) opt.OnSelected?.Invoke(idx);
    }
}
