namespace Kallista.Exhibits.GpuCircleLimit;

using System.Drawing;
using System.Linq;
using Kallista.Canvas;
using Kallista.Gpu;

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

        Application.Run(new GpuSketchForm(new GpuCircleLimitSketch()));
    }

    /// <summary>
    /// Headless capture harness. Renders a chosen {p,q} tiling and dumps PNG snapshots at
    /// fixed frame counts. Usage:
    ///   Kallista.Exhibits.GpuCircleLimit.exe --capture &lt;tiling&gt; [outDir]
    /// where &lt;tiling&gt; is a Tiling choice such as 7,3 or 5,4.
    /// </summary>
    static void RunCapture(string[] args)
    {
        string tiling = args.Length >= 2 ? args[1] : "7,3";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_capture.log");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(log, $"  UNHANDLED: {e.ExceptionObject}\n");

        try
        {
            var sketch = new GpuCircleLimitSketch();
            Configure(sketch, "Tiling", tiling);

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

            string tag = tiling.Replace(",", "_");
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin circlelimit {tiling}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 30, 200, 500 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"circlelimit_{tag}_{shots[nextShot]:0000}.png");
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
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {tiling}: {ex}\n");
        }
    }

    static void Configure(GpuCircleLimitSketch sketch, string optionName, string choice)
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
