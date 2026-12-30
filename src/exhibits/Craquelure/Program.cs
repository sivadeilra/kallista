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

        Application.Run(new GpuSketchForm(new GpuCraquelureSketch()));
    }

    private static void RunCapture(string[] args) {
        string outDir = args.Length >= 2 ? args[1] : @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_craquelure.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] Craquelure capture start\n");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try {
            RunCaptureCore(outDir, log);
        } catch (Exception ex) {
            File.AppendAllText(log, $"FATAL: {ex}\n");
            Environment.ExitCode = 1;
        }
    }

    private static void RunCaptureCore(string outDir, string log) {
        GpuCraquelureSketch sketch = new();
        IConfigurableSketch cfg = sketch;
        SketchSlider soundSlider = cfg.Sliders.First(s => s.Name == "Sound");
        SketchOption viewOpt = cfg.Options.First(o => o.Name == "View");
        soundSlider.OnChanged(0.0);

        sketch.SetFreezeStepping(true);
        sketch.LoadPresetDeterministic(GlazePreset.SongGeCeladon, seed: 1087, warmupSteps: 560, settleSteps: 160);
        File.AppendAllText(log, $"  celadon: {sketch.GetDiagnosticStats()}\n");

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
        System.Windows.Forms.Timer timer = new() { Interval = 560 };
        timer.Tick += (_, _) => {
            try {
                phase++;
                if (phase == 2) {
                    host.RequestScreenshot(Path.Combine(outDir, "craq_0_celadon.png"));
                } else if (phase == 3) {
                    sketch.LoadPresetDeterministic(GlazePreset.KintsugiUrushi, seed: 1603, warmupSteps: 560, settleSteps: 160);
                    File.AppendAllText(log, $"  kintsugi: {sketch.GetDiagnosticStats()}\n");
                } else if (phase == 5) {
                    host.RequestScreenshot(Path.Combine(outDir, "craq_1_kintsugi.png"));
                } else if (phase == 6) {
                    sketch.LoadPresetDeterministic(GlazePreset.ColumnarBasalt, seed: 2026, warmupSteps: 360, settleSteps: 160);
                    File.AppendAllText(log, $"  basalt: {sketch.GetDiagnosticStats()}\n");
                } else if (phase == 8) {
                    host.RequestScreenshot(Path.Combine(outDir, "craq_2_basalt.png"));
                } else if (phase == 9) {
                    sketch.LoadPresetDeterministic(GlazePreset.BlancDeChine, seed: 1368, warmupSteps: 620, settleSteps: 160);
                    File.AppendAllText(log, $"  ivory: {sketch.GetDiagnosticStats()}\n");
                } else if (phase == 11) {
                    host.RequestScreenshot(Path.Combine(outDir, "craq_3_porcelain.png"));
                } else if (phase == 12) {
                    sketch.LoadPresetDeterministic(GlazePreset.SongGeCeladon, seed: 1087, warmupSteps: 85, settleSteps: 0);
                    File.AppendAllText(log, $"  photoelastic: {sketch.GetDiagnosticStats()}\n");
                    viewOpt.OnSelected(2); // Circular-polariscope photoelastic retardation (sigma_1 - sigma_2)!
                } else if (phase == 14) {
                    host.RequestScreenshot(Path.Combine(outDir, "craq_4_photoelastic.png"));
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
