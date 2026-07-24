namespace Kallista.Exhibits.GpuLenia;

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

        Application.Run(new GpuSketchForm(new GpuLeniaSketch()));
    }

    /// <summary>
    /// Headless capture harness. Drives a chosen Population/Relation, renders it in an
    /// off-screen window and dumps PNG snapshots at fixed frame counts so the tuning can
    /// be inspected offline. Usage:
    ///   Kallista.Exhibits.GpuLenia.exe --capture &lt;relation&gt; [outDir]
    /// where &lt;relation&gt; is Rivals|Hunter|Symbiotes|Nested, or "solo".
    /// </summary>
    static void RunCapture(string[] args)
    {
        string relation = args.Length >= 2 ? args[1] : "Symbiotes";
        string outDir = args.Length >= 3 ? args[2] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_capture.log");
        File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] launch {relation}\n");

        // Force UI-thread exceptions to propagate here instead of popping a modal dialog
        // (which would hang a headless -Wait run).
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(log, $"  UNHANDLED: {e.ExceptionObject}\n");

        try
        {
            RunCaptureCore(relation, outDir, log);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR {relation}: {ex}\n");
        }
    }

    static void RunCaptureCore(string relation, string outDir, string log)
    {
        var sketch = new GpuLeniaSketch();
        if (relation.Equals("solo", StringComparison.OrdinalIgnoreCase))
        {
            Configure(sketch, "Population", "Solo");
        }
        else
        {
            Configure(sketch, "Population", "Duo");
            Configure(sketch, "Relation", relation);
        }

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

        File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin {relation}\n");
        host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

        long[] shots = { 120, 320, 700 };
        int nextShot = 0;
        host.FrameRendered += f =>
        {
            if (nextShot < shots.Length && f.FrameCount >= shots[nextShot])
            {
                string path = Path.Combine(outDir, $"{relation.ToLowerInvariant()}_{shots[nextShot]:0000}.png");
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

    static void Configure(GpuLeniaSketch sketch, string optionName, string choice)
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
