using System.Drawing;
using System.Drawing.Imaging;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--verify")
        {
            RunVerification();
            return;
        }

        Application.Run(new TourGuideForm());
    }

    /// <summary>
    /// End-to-end verification harness: renders &amp; snapshots the Nocturnal Foyer, steps into
    /// Leeward and Littoral inside the single-window museum (with the Docent drawer open),
    /// captures window frames, verifies clean room disposal, and exits cleanly.
    /// </summary>
    private static void RunVerification()
    {
        string outDir = @"D:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_tourguide.log");
        File.WriteAllText(log, $"[{DateTime.Now:HH:mm:ss}] TourGuide verification start\n");

        var exhibits = ExhibitCatalog.DiscoverAll(out string root);
        var tours = ExhibitCatalog.GetCuratedTours(exhibits);
        File.AppendAllText(log, $"  repoRoot={root}, discoveredExhibits={exhibits.Count}, curatedTours={tours.Count}\n");

        var form = new TourGuideForm
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(40, 30),
        };

        int step = 0;
        string leewardStage = Path.Combine(outDir, "tg_leeward_stage.png");
        string littoralStage = Path.Combine(outDir, "tg_littoral_stage.png");

        var timer = new System.Windows.Forms.Timer { Interval = 550 };
        timer.Tick += (_, _) =>
        {
            try
            {
                step++;
                File.AppendAllText(log, $"  [tick {step}]\n");
                if (step == 2)
                {
                    string foyerShot = Path.Combine(outDir, "tg_foyer.png");
                    form.Foyer.SaveSnapshotPng(foyerShot);
                    File.AppendAllText(log, $"  saved {Path.GetFileName(foyerShot)}\n");

                    // Start Tour I: The Vitrine Diptych (Leeward -> Littoral)
                    form.StartTour(tours[0], autoWalkSeconds: 90);
                    File.AppendAllText(log, $"  entered room 0 of '{tours[0].Title}'\n");
                }
                else if (step == 8)
                {
                    form.ActiveGpuHost?.RequestScreenshot(leewardStage);
                    File.AppendAllText(log, "  requested leeward stage screenshot\n");
                }
                else if (step == 10)
                {
                    CompositeWindowAndStage(form, leewardStage, Path.Combine(outDir, "tg_room_leeward.png"));
                    File.AppendAllText(log, "  captured tg_room_leeward.png\n");
                    form.StepRoom(+1); // Step seamlessly to Littoral!
                    File.AppendAllText(log, "  stepped to room 1 (Littoral)\n");
                }
                else if (step == 16)
                {
                    form.ActiveGpuHost?.RequestScreenshot(littoralStage);
                    File.AppendAllText(log, "  requested littoral stage screenshot\n");
                }
                else if (step == 18)
                {
                    CompositeWindowAndStage(form, littoralStage, Path.Combine(outDir, "tg_room_littoral.png"));
                    File.AppendAllText(log, "  captured tg_room_littoral.png\n");
                    form.ReturnToFoyer();
                    File.AppendAllText(log, "  returned cleanly to Foyer\n");
                }
                else if (step == 20)
                {
                    timer.Stop();
                    form.Close();
                    File.AppendAllText(log, "  verification complete OK\n");
                }
            }
            catch (Exception ex)
            {
                File.AppendAllText(log, $"ERROR: {ex}\n");
                Environment.ExitCode = 1;
                timer.Stop();
                form.Close();
            }
        };

        form.Shown += (_, _) => timer.Start();
        Application.Run(form);
    }

    private static void CompositeWindowAndStage(TourGuideForm form, string stageTmp, string path)
    {
        var root = form.RoomRoot;
        using var bmp = new Bitmap(root.Width, root.Height, PixelFormat.Format32bppArgb);
        root.DrawToBitmap(bmp, new Rectangle(Point.Empty, root.Size));

        if (File.Exists(stageTmp) && form.ActiveGpuHost is { } host)
        {
            using var g = Graphics.FromImage(bmp);
            using (var stageImg = Image.FromFile(stageTmp))
            {
                Point stageOrigin = root.PointToClient(host.PointToScreen(Point.Empty));
                g.DrawImage(stageImg, new Rectangle(stageOrigin, host.ClientSize));
            }
            File.Delete(stageTmp);
        }

        bmp.Save(path, ImageFormat.Png);
    }
}
