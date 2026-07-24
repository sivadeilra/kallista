namespace Kallista.Exhibits.GpuQuincunx;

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

        Application.Run(new GpuSketchForm(new GpuQuincunxSketch()));
    }

    /// <summary>
    /// Headless capture harness. Drives a chosen Board and dumps PNG snapshots at fixed frame
    /// counts (so the settled distribution can be inspected). Usage:
    ///   Kallista.Exhibits.GpuQuincunx.exe --capture &lt;board&gt; [outDir]
    /// where &lt;board&gt; is Bell|Skew|Twin|Walls.
    /// </summary>
    static void RunCapture(string[] args)
    {
        string board = args.Length >= 2 ? args[1] : "Bell";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_capture.log");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(log, $"  UNHANDLED: {e.ExceptionObject}\n");

        try
        {
            var sketch = new GpuQuincunxSketch();
            Configure(sketch, "Board", board);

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

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin quincunx {board}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            long[] shots = { 150, 450, 700 };
            int nextShot = 0;
            host.FrameRendered += f =>
            {
                if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
                {
                    string path = Path.Combine(outDir, $"quincunx_{board.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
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
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {board}: {ex}\n");
        }
    }

    static void Configure(GpuQuincunxSketch sketch, string optionName, string choice)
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
