using System.Drawing;
using Kallista.Canvas;
using Kallista.Gpu;

static class Program {
    [STAThread]
    static void Main(string[] args) {
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--capture") {
            RunCapture(args);
            return;
        }

        Application.Run(new GpuSketchForm(new GpuCausticSketch()));
    }

    private static void RunCapture(string[] args) {
        string outDir = args.Length >= 2 ? args[1] : @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_caustic.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] Caustic capture start\n");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try {
            RunCaptureCore(outDir, log);
        } catch (Exception ex) {
            File.AppendAllText(log, $"FATAL: {ex}\n");
            Environment.ExitCode = 1;
        }
    }

    private static void RunCaptureCore(string outDir, string log) {
        GpuCausticSketch sketch = new();
        IConfigurableSketch cfg = sketch;
        SketchOption benchOpt = cfg.Options.First(o => o.Name == "Bench");
        SketchSlider soundSlider = cfg.Sliders.First(s => s.Name == "Sound");
        soundSlider.OnChanged(0.0);
        // Hold drift at 0 during capture so temporal integration converges 35+ crisp frames per scene!
        sketch.SetDriftForCapture(0.0f);

        D3D11SketchHost host = new(sketch) { Dock = DockStyle.Fill };
        Form form = new() {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(60, 60),
            ClientSize = new Size(1280, 800),
        };
        form.Controls.Add(host);

        int phase = 0;
        System.Windows.Forms.Timer timer = new() { Interval = 680 };
        timer.Tick += (_, _) => {
            try {
                phase++;
                if (phase == 2) {
                    host.RequestScreenshot(Path.Combine(outDir, "caustic_0_newton.png"));
                } else if (phase == 3) {
                    benchOpt.OnSelected(1);
                } else if (phase == 5) {
                    host.RequestScreenshot(Path.Combine(outDir, "caustic_1_catastrophe.png"));
                } else if (phase == 6) {
                    benchOpt.OnSelected(2);
                } else if (phase == 8) {
                    host.RequestScreenshot(Path.Combine(outDir, "caustic_2_raindrop.png"));
                } else if (phase == 9) {
                    benchOpt.OnSelected(3);
                } else if (phase == 11) {
                    host.RequestScreenshot(Path.Combine(outDir, "caustic_3_nephroid.png"));
                } else if (phase == 12) {
                    benchOpt.OnSelected(4);
                } else if (phase == 14) {
                    host.RequestScreenshot(Path.Combine(outDir, "caustic_4_whispering.png"));
                } else if (phase == 16) {
                    File.AppendAllText(log, "  capture complete OK\n");
                    timer.Stop();
                    form.Close();
                }
            } catch (Exception ex) {
                File.AppendAllText(log, $"ERROR: {ex}\n");
                Environment.ExitCode = 1;
                timer.Stop();
                form.Close();
            }
        };

        host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");
        form.Shown += (_, _) => timer.Start();
        Application.Run(form);
    }
}
