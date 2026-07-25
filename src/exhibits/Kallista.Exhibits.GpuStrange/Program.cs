namespace Kallista.Exhibits.GpuStrange;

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

        Application.Run(new GpuSketchForm(new GpuStrangeSketch()));
    }

    /// <summary>Headless capture harness. Usage: --capture &lt;attractor&gt; [outDir].</summary>
    static void RunCapture(string[] args)
    {
        string attractor = args.Length >= 2 ? args[1] : "Lorenz";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_strange.log");

        try
        {
            var sketch = new GpuStrangeSketch();
            Configure(sketch, "Attractor", attractor);

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(80, 80),
                ClientSize = new Size(700, 700),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin strange {attractor}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 200, 400, 700, 1000 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"strange_{attractor.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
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
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {attractor}: {ex}\n");
        }
    }

    static void Configure(GpuStrangeSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = Array.FindIndex(opt.Choices.ToArray(), c => string.Equals(c, choice, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) opt.OnSelected?.Invoke(idx);
    }
}
