namespace Kallista.Exhibits.GpuAlmost;

using System.Drawing;
using System.Linq;
using Kallista.Canvas;
using Kallista.Gpu;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--stress") { RunStress(args); return; }
        if (args.Length >= 1 && args[0] == "--capture") { RunCapture(args); return; }

        Application.Run(new GpuSketchForm(new GpuAlmostSketch()));
    }

    /// <summary>Invent and set many pages with no GPU involved, and check every mark is on the sheet.</summary>
    static void RunStress(string[] args)
    {
        int iters = args.Length >= 2 && int.TryParse(args[1], out var n) ? n : 3000;
        var rng = new Random(20260803);
        int worst = 0, worstAlphabet = 0;
        int leastApart = 64;
        float minX = 1, maxX = 0, minY = 1, maxY = 0;

        for (int i = 0; i < iters; i++)
        {
            try
            {
                var script = Script.Invent(rng);
                var page = Page.Write(rng, script, specimen: i % 7 == 0);
                if (page.Marks.Count > worst) worst = page.Marks.Count;
                if (script.Alphabet.Length > worstAlphabet) worstAlphabet = script.Alphabet.Length;
                if (page.Marks.Count == 0) throw new Exception("blank page");

                // No script may contain two letters you could mistake for each other.
                for (int a = 0; a < script.Letters; a++)
                    for (int b = a + 1; b < script.Letters; b++)
                    {
                        int apart = Script.Apart(
                            Script.Signature(script.Alphabet[a], script.H),
                            Script.Signature(script.Alphabet[b], script.H));
                        if (apart < leastApart) leastApart = apart;
                        if (apart == 0) throw new Exception($"letters {a} and {b} are the same mark");
                    }

                float lastOrder = -1;
                foreach (var m in page.Marks)
                {
                    if (float.IsNaN(m.X0) || float.IsNaN(m.Y0) || float.IsNaN(m.W0))
                        throw new Exception("NaN mark");
                    if (m.W0 <= 0 || m.W1 <= 0) throw new Exception($"non-positive pen width {m.W0}/{m.W1}");
                    if (m.Order < 0 || m.Order > 1.0001f) throw new Exception($"order {m.Order} outside the page's writing");
                    if (m.Order < lastOrder - 1e-4f) throw new Exception("the page is written out of order");
                    lastOrder = m.Order;
                    if (m.X0 < -0.012f || m.X0 > 1.012f || m.Y0 < -0.012f || m.Y0 > 1.012f)
                        throw new Exception($"ink off the sheet at ({m.X0:0.000},{m.Y0:0.000}) [{page.Form}]");
                    minX = Math.Min(minX, m.X0); maxX = Math.Max(maxX, m.X0);
                    minY = Math.Min(minY, m.Y0); maxY = Math.Max(maxY, m.Y0);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL at page {i}: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }

        Console.WriteLine($"OK {iters} pages, max marks {worst}, largest alphabet {worstAlphabet}, "
                        + $"closest two letters {leastApart}/64 apart, "
                        + $"ink within x[{minX:0.000},{maxX:0.000}] y[{minY:0.000},{maxY:0.000}]");
    }

    /// <summary>--capture &lt;reading&gt; &lt;palette&gt; &lt;outDir&gt; [frames...]</summary>
    static void RunCapture(string[] args)
    {
        string reading = args.Length >= 2 ? args[1] : "Hand";
        string palette = args.Length >= 3 ? args[2] : "Iron";
        string outDir = args.Length >= 4 ? args[3] : @"d:\kallista\captures";
        Directory.CreateDirectory(outDir);
        string log = Path.Combine(outDir, "_almost.log");

        long[] shots = args.Length >= 5
            ? args.Skip(4).Select(long.Parse).ToArray()
            : new long[] { 240, 900, 1900 };

        try
        {
            var sketch = new GpuAlmostSketch();
            Configure(sketch, "Reading", reading);
            Configure(sketch, "Palette", palette);

            var host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
            var form = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(40, 20),
                ClientSize = new Size(880, 1120),
                TopMost = true,
            };
            form.Controls.Add(host);

            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] begin {reading}/{palette}\n");
            host.ScreenshotSaved += p => File.AppendAllText(log, $"  saved {Path.GetFileName(p)}\n");

            int next = 0;
            host.FrameRendered += f =>
            {
                if (next < shots.Length && f.FrameCount >= shots[next])
                {
                    host.RequestScreenshot(Path.Combine(outDir,
                        $"almost_{reading.ToLowerInvariant()}_{palette.ToLowerInvariant()}_{shots[next]:0000}.png"));
                    next++;
                }
                else if (next >= shots.Length && f.FrameCount >= shots[^1] + 30)
                {
                    File.AppendAllText(log, $"  end at frame {f.FrameCount}\n");
                    form.Close();
                }
            };

            Application.Run(form);
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] ERROR: {ex}\n");
            File.WriteAllText(Path.Combine(outDir, "_almost.FAILED"), ex.ToString());
        }
    }

    static void Configure(GpuAlmostSketch sketch, string optionName, string choice)
    {
        var opt = ((IConfigurableSketch)sketch).Options.First(o => o.Name == optionName);
        int idx = Array.FindIndex(opt.Choices.ToArray(), c => string.Equals(c, choice, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) opt.OnSelected?.Invoke(idx);
    }
}
