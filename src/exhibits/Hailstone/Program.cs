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
                    formOpt.OnSelected(1); // Concentric (Grow)
                    sketch.FastForwardGenesisForCapture(11.5f); // Show multi-branch 360-deg electrostatic opening!
                } else if (phase == 3) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_genesis_grow.png"));
                } else if (phase == 4) {
                    formOpt.OnSelected(2); // Concentric (Full)
                    sketch.SnapMorph();
                } else if (phase == 6) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_concentric_full.png"));
                } else if (phase == 7) {
                    formOpt.OnSelected(3); // Morph Concentric -> Watershed, capture at 50% midpoint!
                    sketch.SetMorphMidpointForCapture(0.50f, 0.18f, 0.14f);
                } else if (phase == 9) {
                    sketch.SetMorphMidpointForCapture(0.50f, 0.18f, 0.14f);
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_tween_mid.png"));
                } else if (phase == 10) {
                    formOpt.OnSelected(5); // Altitude
                    sketch.SnapMorph();
                } else if (phase == 12) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_altitude.png"));
                } else if (phase == 13) {
                    formOpt.OnSelected(6); // Dyadic
                    sketch.SnapMorph();
                } else if (phase == 15) {
                    host.RequestScreenshot(Path.Combine(outDir, "hailstone_dyadic.png"));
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
