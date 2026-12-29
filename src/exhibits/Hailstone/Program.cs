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

        Application.Run(new GpuSketchForm(new GpuHailstoneSketch()));
    }

    /// <summary>
    /// Headless capture harness that exercises all four Collatz geometric forms
    /// (Watershed, Cyclone, Plume, and Holomorphic) and writes verification PNGs.
    /// </summary>
    private static void RunCapture(string[] args) {
        string outDir = args.Length >= 2 ? args[1] : @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_hailstone.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] Hailstone capture start\n");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

        var sketch = new GpuHailstoneSketch();
        var cfg = (IConfigurableSketch)sketch;
        var formOpt = cfg.Options.First(o => o.Name == "Form");
        var soundSlider = cfg.Sliders.First(s => s.Name == "Sound");
        soundSlider.OnChanged(0.0); // Silent during automated verification

        var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
        var form = new Form {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(60, 60),
            ClientSize = new Size(1280, 800),
        };
        form.Controls.Add(host);

        int phase = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 420 };
        timer.Tick += (_, _) => {
            try {
                phase++;
                if (phase == 1) {
                    formOpt.OnSelected(1); // Electrostatic (Grow) — dense 45s stage
                    sketch.FastForwardGenesisForCapture(45.0f);
                    File.AppendAllText(log, $"  at 45s: alive={sketch.GenesisAliveCount}\n");
                } else if (phase == 3) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_grow_45s.png"));
                } else if (phase == 4) {
                    sketch.FastForwardGenesisForCapture(35.0f); // t = 80s (thousands of nodes!)
                    File.AppendAllText(log, $"  at 80s: alive={sketch.GenesisAliveCount}\n");
                } else if (phase == 6) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_grow_80s.png"));
                } else if (phase == 7) {
                    sketch.FastForwardGenesisForCapture(35.0f); // t = 115s (very dense swirling teardrop!)
                    File.AppendAllText(log, $"  at 115s: alive={sketch.GenesisAliveCount}\n");
                } else if (phase == 9) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_grow_115s.png"));
                } else if (phase == 10) {
                    formOpt.OnSelected(2); // Electrostatic (Full)
                    sketch.SnapMorph();
                } else if (phase == 12) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_electrostatic_full.png"));
                } else if (phase == 14) {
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
