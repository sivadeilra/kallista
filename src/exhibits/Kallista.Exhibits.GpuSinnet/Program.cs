namespace Kallista.Exhibits.GpuSinnet;

using System.Drawing;
using System.Linq;
using Kallista.Canvas;
using Kallista.Gpu;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--capture")
        {
            RunCapture(args);
            return;
        }

        if (args.Length >= 1 && args[0] == "--stress")
        {
            RunStress(args);
            return;
        }

        Application.Run(new GpuSketchForm(new GpuSinnetSketch()));
    }

    /// <summary>Compose many panels across the whole density range, with no GPU involved.</summary>
    static void RunStress(string[] args)
    {
        int iters = args.Length >= 2 && int.TryParse(args[1], out var n) ? n : 4000;
        var rng = new Random(12345);
        int worst = 0;
        float lowestY = 0f;
        int kings = 0, accords = 0;
        for (int i = 0; i < iters; i++)
        {
            float d = (i % 101) / 100f;
            int mode = i % 5;
            int arc = i % 6;
            try
            {
                var pat = SinnetPattern.Compose(rng, d, mode, i % 3, arc, i % 4, i % 4);
                if (pat.Recipe.Contains("king")) kings++;
                if (pat.Recipe.Contains("accord")) accords++;
                int nodes = 0;
                for (int c = 0; c < SinnetPattern.Cords; c++)
                {
                    nodes += pat.Paths[c].Count;
                    foreach (var nd in pat.Paths[c])
                    {
                        if (float.IsNaN(nd.X) || float.IsNaN(nd.Y)) throw new Exception($"NaN node on cord {c}");
                        if (nd.Y < lowestY) lowestY = nd.Y;
                        if (nd.Y < pat.BottomY - 0.09f) throw new Exception($"cord {c} ran {pat.BottomY - nd.Y:0.000} past the hem (format {pat.Format})");
                    }
                }
                if (nodes > worst) worst = nodes;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL at iter {i} density {d:0.00} mode {mode} scene {arc}: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
        Console.WriteLine($"OK {iters} compositions, max nodes {worst}, lowest y {lowestY:0.000}, "
                        + $"{accords} accords in {kings} king scenes");
    }

    /// <summary>Headless capture harness. Usage: --capture &lt;pattern&gt; [palette] [material] [reading] [outDir].</summary>
    static void RunCapture(string[] args)
    {
        string pattern = args.Length >= 2 ? args[1] : "Composed";
        string palette = args.Length >= 3 ? args[2] : "Linen";
        string material = args.Length >= 4 ? args[3] : "Jute";
        string reading = args.Length >= 5 ? args[4] : "Material";
        double density = args.Length >= 6 && double.TryParse(args[5], out var dv) ? dv : 0.55;
        string outDir = args.Length >= 7 ? args[6] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_sinnet.log");

        try
        {
            var sketch = new GpuSinnetSketch();
            Configure(sketch, "Pattern", pattern);
            Configure(sketch, "Palette", palette);
            Configure(sketch, "Material", material);
            Configure(sketch, "Reading", reading);
            if (args.Length >= 8) Configure(sketch, "Scene", args[7]);
            if (args.Length >= 9) Configure(sketch, "Mount", args[8]);
            if (args.Length >= 10) Configure(sketch, "Format", args[9]);
            ((IConfigurableSketch)sketch).Sliders.First(s => s.Name == "Density").OnChanged?.Invoke(density);

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(60, 40),
                ClientSize = new Size(760, 900),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin sinnet {pattern}/{palette}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 90, 200, 330, 460 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"sinnet_{pattern.ToLowerInvariant()}_{palette.ToLowerInvariant()}_d{density:0.00}_{shots[nextShot]:0000}.png");
                    host.RequestScreenshot(path);
                    nextShot++;
                }
                else if (nextShot >= shots.Length && f.FrameCount >= shots[^1] + 40)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount}\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {pattern}: {ex}\n");
        }
    }

    static void Configure(GpuSinnetSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = Array.FindIndex(opt.Choices.ToArray(), c => string.Equals(c, choice, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) opt.OnSelected?.Invoke(idx);
    }
}
