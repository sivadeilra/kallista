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

        Application.Run(new GpuSketchForm(new GpuSoapBubbleSketch()));
    }

    private static void RunCapture(string[] args) {
        string outDir = args.Length >= 2 ? args[1] : @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_soapbubble.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] SoapBubble capture start\n");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try {
            RunCaptureCore(outDir, log);
        } catch (Exception ex) {
            File.AppendAllText(log, $"FATAL: {ex}\n");
            Environment.ExitCode = 1;
        }
    }

    private static void RunCaptureCore(string outDir, string log) {
        GpuSoapBubbleSketch sketch = new();
        IConfigurableSketch cfg = sketch;
        SketchOption formOpt = cfg.Options.First(o => o.Name == "Form");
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
        System.Windows.Forms.Timer timer = new() { Interval = 380 };
        timer.Tick += (_, _) => {
            try {
                phase++;
                if (phase == 1) {
                    // 1. Settled ~22-cell cluster BEFORE pop
                    formOpt.OnSelected(2);
                    sketch.SetPaused(true);
                    File.AppendAllText(log, $"  1_before_pop: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, cells={sketch.ActiveCellCount}, films={sketch.ActiveFilmCount}\n");
                } else if (phase == 3) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_1_before_pop.png"));
                } else if (phase == 4) {
                    // 2. Trigger pop & step 90ms so ruptured seam is half-unzipped with Culick droplets & recoiling walls!
                    sketch.TriggerPopForCapture();
                    sketch.FastForwardForCapture(0.09f, enablePop: false);
                    File.AppendAllText(log, $"  2_mid_pop: cells={sketch.ActiveCellCount}, films={sketch.ActiveFilmCount}, pops={sketch.PopCount}\n");
                } else if (phase == 6) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_2_mid_pop.png"));
                } else if (phase == 7) {
                    // 3. Step 1.4s further so the united chamber settles into its new Plateau conformation!
                    sketch.FastForwardForCapture(1.40f, enablePop: false);
                    File.AppendAllText(log, $"  3_settled_after_pop: cells={sketch.ActiveCellCount}, films={sketch.ActiveFilmCount}\n");
                } else if (phase == 9) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_3_after_pop.png"));
                } else if (phase == 10) {
                    // 4. Live Foam steady-state (~26s in)
                    sketch.SetPaused(false);
                    formOpt.OnSelected(0);
                    sketch.FastForwardForCapture(26.0f, enablePop: true);
                    sketch.SetPaused(true);
                    File.AppendAllText(log, $"  4_live_steady: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, cells={sketch.ActiveCellCount}, films={sketch.ActiveFilmCount}, pops={sketch.PopCount}\n");
                } else if (phase == 12) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_4_live_steady.png"));
                } else if (phase == 13) {
                    // 5. Vaulted Dome (3D)
                    sketch.SetPaused(false);
                    formOpt.OnSelected(4);
                    sketch.SetPaused(true);
                    File.AppendAllText(log, $"  5_dome_3d: N={sketch.CurrentN}, cells={sketch.ActiveCellCount}, films={sketch.ActiveFilmCount}\n");
                } else if (phase == 15) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_5_dome3d.png"));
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
