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

        Application.Run(new GpuSketchForm(new GpuFrostSketch()));
    }

    private static void RunCapture(string[] args) {
        string outDir = args.Length >= 2 ? args[1] : @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_frost.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] Frost capture start\n");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try {
            RunCaptureCore(outDir, log);
        } catch (Exception ex) {
            File.AppendAllText(log, $"FATAL: {ex}\n");
            Environment.ExitCode = 1;
        }
    }

    private static void RunCaptureCore(string outDir, string log) {
        GpuFrostSketch sketch = new();
        IConfigurableSketch cfg = sketch;
        SketchSlider soundSlider = cfg.Sliders.First(s => s.Name == "Sound");
        soundSlider.OnChanged(0.0);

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
        System.Windows.Forms.Timer timer = new() { Interval = 550 };
        timer.Tick += (_, _) => {
            try {
                phase++;
                if (phase == 1) {
                    sketch.PrepareCapturePreset(habitIdx: 0, lightIdx: 0, stepsToRun: 2250, seed: 1936);
                } else if (phase == 3) {
                    host.RequestScreenshot(Path.Combine(outDir, "frost_0_nakaya.png"));
                } else if (phase == 4) {
                    sketch.PrepareCapturePreset(habitIdx: 1, lightIdx: 1, stepsToRun: 2150, seed: 1902);
                } else if (phase == 6) {
                    host.RequestScreenshot(Path.Combine(outDir, "frost_1_dendrite_bentley.png"));
                } else if (phase == 7) {
                    sketch.PrepareCapturePreset(habitIdx: 2, lightIdx: 2, stepsToRun: 520, seed: 1954);
                } else if (phase == 9) {
                    host.RequestScreenshot(Path.Combine(outDir, "frost_2_plate_biref.png"));
                } else if (phase == 10) {
                    sketch.PrepareCapturePreset(habitIdx: 3, lightIdx: 0, stepsToRun: 2100, seed: 2005);
                } else if (phase == 12) {
                    host.RequestScreenshot(Path.Combine(outDir, "frost_3_twin12.png"));
                } else if (phase == 13) {
                    sketch.PrepareCapturePreset(habitIdx: 4, lightIdx: 3, stepsToRun: 780, seed: 2026);
                } else if (phase == 15) {
                    host.RequestScreenshot(Path.Combine(outDir, "frost_4_hoarfrost.png"));
                } else if (phase == 17) {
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
