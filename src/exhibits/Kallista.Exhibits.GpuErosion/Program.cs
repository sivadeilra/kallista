namespace Kallista.Exhibits.GpuErosion;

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

        Application.Run(new GpuSketchForm(new GpuErosionSketch()));
    }

    /// <summary>
    /// Headless capture harness. Usage:
    /// --capture &lt;reading&gt; &lt;palette&gt; &lt;land&gt; &lt;outDir&gt; [frames...]
    /// Failures are written to the log AND left as a sentinel file, because a
    /// harness that swallows exceptions quietly is worse than no harness at all.
    /// </summary>
    static void RunCapture(string[] args)
    {
        string reading = args.Length >= 2 ? args[1] : "Relief";
        string palette = args.Length >= 3 ? args[2] : "Canyon";
        string land = args.Length >= 4 ? args[3] : "Plateau";
        string outDir = args.Length >= 5 ? args[4] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_erosion.log");

        long[] shots = args.Length >= 6
            ? args.Skip(5).Select(long.Parse).ToArray()
            : new long[] { 30, 240, 700, 1500 };

        try
        {
            var sketch = new GpuErosionSketch();
            Configure(sketch, "Reading", reading);
            Configure(sketch, "Palette", palette);
            Configure(sketch, "Land", land);

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(40, 30),
                ClientSize = new Size(1000, 1000),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin {reading}/{palette}/{land}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir,
                        $"erosion_{land.ToLowerInvariant()}_{reading.ToLowerInvariant()}_{palette.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
                    host.RequestScreenshot(path);
                    nextShot++;
                }
                else if (nextShot >= shots.Length && f.FrameCount >= shots[^1] + 30)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount}\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {reading}/{land}: {ex}\n");
            File.WriteAllText(Path.Combine(outDir, "_erosion.FAILED"), ex.ToString());
        }
    }

    static void Configure(GpuErosionSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = Array.FindIndex(opt.Choices.ToArray(), c => string.Equals(c, choice, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) opt.OnSelected?.Invoke(idx);
    }
}
