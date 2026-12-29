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

        GpuSoapBubbleSketch sketch = new();
        IConfigurableSketch cfg = sketch;
        SketchOption formOpt = cfg.Options.First(o => o.Name == "Form");
        SketchOption topoOpt = cfg.Options.First(o => o.Name == "Topology");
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
                    // Early Live Genesis (~N = 50..70)
                    sketch.FastForwardGenesisForCapture(6.5f);
                    File.AppendAllText(log, $"  genesis_early: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, ropes={sketch.ActiveRopeCount}\n");
                } else if (phase == 3) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_genesis_early.png"));
                } else if (phase == 4) {
                    // Mid Live Genesis (~N = 240+)
                    sketch.FastForwardGenesisForCapture(11.0f);
                    File.AppendAllText(log, $"  genesis_mid: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, ropes={sketch.ActiveRopeCount}\n");
                } else if (phase == 6) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_genesis_mid.png"));
                } else if (phase == 7) {
                    // Rose Window (N = 360, Plateau 120-deg cells)
                    formOpt.OnSelected(2);
                    File.AppendAllText(log, $"  rose_360: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, ropes={sketch.ActiveRopeCount}\n");
                } else if (phase == 9) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_rose_360.png"));
                } else if (phase == 10) {
                    // Pairwise Catenaries comparison at N = 120
                    topoOpt.OnSelected(1);
                    formOpt.OnSelected(1);
                    File.AppendAllText(log, $"  pairwise_120: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, ropes={sketch.ActiveRopeCount}\n");
                } else if (phase == 12) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_pairwise_120.png"));
                } else if (phase == 13) {
                    // Vaulted Dome (3D)
                    topoOpt.OnSelected(0);
                    formOpt.OnSelected(4);
                    File.AppendAllText(log, $"  dome_3d: N={sketch.CurrentN}, spokes={sketch.ActiveSpokeCount}, ropes={sketch.ActiveRopeCount}\n");
                } else if (phase == 15) {
                    host.RequestScreenshot(Path.Combine(outDir, "soap_dome_3d.png"));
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
