namespace Kallista.Exhibits.GpuChorus;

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

        Application.Run(new GpuSketchForm(new GpuChorusSketch()));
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
