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

        Application.Run(new GpuSketchForm(new GpuSinnetSketch()));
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
