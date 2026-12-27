using System.Drawing;
using Kallista.Canvas;
using Kallista.Gpu;
using NAudio.Wave;

namespace Kallista.Exhibits.GpuLittoral;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--capture")
        {
            RunCapture(args);
            return;
        }

        Application.Run(new GpuSketchForm(new GpuLittoralSketch()));
    }

    static void RunCapture(string[] args)
    {
        string ensemble = args.Length >= 2 ? args[1] : "Caesar & Solids";
        string palette  = args.Length >= 3 ? args[2] : "Atlantic Slate";
        string camera   = args.Length >= 4 ? args[3] : "Surf Quarter";
        int seed        = args.Length >= 5 && int.TryParse(args[4], out int sv) ? sv : 1;
        string cycle    = args.Length >= 6 ? args[5] : "Brisk Cycle";
        string prefix   = args.Length >= 7 ? args[6] : "littoral";

        string outDir = @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_littoral.log");

        try
        {
            var sketch = new GpuLittoralSketch { EnableLiveAudio = false };
            Configure(sketch, "Ensemble", ensemble);
            Configure(sketch, "Palette", palette);
            Configure(sketch, "Camera", camera);
            Configure(sketch, "Cycle", cycle);
            sketch.SetSeed(seed);

            string wavPath = Path.Combine(outDir, $"{prefix}.wav");
            using var wavWriter = new WaveFileWriter(wavPath, sketch.AudioSynth.WaveFormat);
            float[] audioBlock = new float[768 * 2];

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

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin {prefix} ({ensemble} / {palette} / {cycle})\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = args.Length >= 8
                ? args[7].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray()
                : new long[] { 260, 400, 1480, 2120, 2460 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                int nRead = sketch.AudioSynth.Read(audioBlock, 0, audioBlock.Length);
                wavWriter.WriteSamples(audioBlock, 0, nRead);

                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"{prefix}_{shots[nextShot]:0000}.png");
                    File.AppendAllText(log, $"  frame {f.FrameCount,4}: {sketch.ShoreSummary}\n");
                    host.RequestScreenshot(path);
                    nextShot++;
                }
                else if (nextShot >= shots.Length && f.FrameCount >= shots[^1] + 20)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount} ({sketch.ShoreSummary})\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"ERROR: {ex}\n");
            Environment.ExitCode = 1;
        }
    }

    static void Configure(IConfigurableSketch sketch, string name, string choice)
    {
        var opt = sketch.Options.FirstOrDefault(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (opt is null) return;
        for (int i = 0; i < opt.Choices.Count; i++)
        {
            if (opt.Choices[i].Equals(choice, StringComparison.OrdinalIgnoreCase))
            {
                opt.OnSelected?.Invoke(i);
                return;
            }
        }
    }
}
