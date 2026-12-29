using System.Diagnostics;
using System.Drawing.Imaging;
using SkiaSharp;

/// <summary>
/// Custom SkiaSharp-rendered nocturnal museum foyer (#050508) presenting Curated Walks
/// on the left wing and sigil room cards for every exhibit in the main hall.
/// </summary>
internal sealed class FoyerControl : Control
{
    private readonly IReadOnlyList<ExhibitEntry> _exhibits;
    private readonly IReadOnlyList<CuratedTour> _tours;

    private readonly List<(SKRect Rect, ExhibitEntry Entry)> _cardHits = new();
    private readonly List<(SKRect Rect, CuratedTour Tour)> _tourHits = new();
    private readonly List<(SKRect Rect, int PaceIndex)> _paceHits = new();

    private ExhibitEntry? _hoverExhibit;
    private CuratedTour? _hoverTour;
    private int _hoverPace = -1;
    private float _scrollY;
    private float _maxScrollY;

    private Bitmap? _backBuffer;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Auto-walk pace options: 0 = Manual, 1 = 45s, 2 = 90s, 3 = 180s
    private static readonly (string Label, int Seconds)[] Paces =
    {
        ("Manual", 0),
        ("45s", 45),
        ("90s", 90),
        ("3m", 180),
    };
    private int _selectedPaceIndex;

    public int SelectedAutoWalkSeconds => Paces[_selectedPaceIndex].Seconds;

    public event Action<ExhibitEntry>? ExhibitSelected;
    public event Action<CuratedTour, int>? TourSelected;

    public FoyerControl(IReadOnlyList<ExhibitEntry> exhibits, IReadOnlyList<CuratedTour> tours)
    {
        _exhibits = exhibits;
        _tours = tours;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque |
            ControlStyles.UserPaint |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable,
            true);
        BackColor = Color.FromArgb(5, 5, 8);

        _animTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _animTimer.Tick += (_, _) =>
        {
            if (Visible && Width > 0 && Height > 0)
                Invalidate();
        };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) _animTimer.Start();
        else _animTimer.Stop();
    }

    public void SaveSnapshotPng(string path)
    {
        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        RenderFoyer(surface.Canvas, w, h);
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);

        if (_backBuffer is null || _backBuffer.Width != w || _backBuffer.Height != h)
        {
            _backBuffer?.Dispose();
            _backBuffer = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        }

        var rect = new Rectangle(0, 0, w, h);
        var data = _backBuffer.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, data.Scan0, data.Stride);
            RenderFoyer(surface.Canvas, w, h);
        }
        finally
        {
            _backBuffer.UnlockBits(data);
        }

        e.Graphics.DrawImageUnscaled(_backBuffer, 0, 0);
    }

    private void RenderFoyer(SKCanvas c, int w, int h)
    {
        float t = (float)_clock.Elapsed.TotalSeconds;
        c.Clear(new SKColor(5, 5, 8));

        // Ultra-subtle drifting dust motes in the nocturnal foyer void
        using (var motePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            for (int i = 0; i < 36; i++)
            {
                float seed = i * 37.17f;
                float mx = ((MathF.Sin(seed) * 43758.5f % 1f + 1f) % 1f) * w + MathF.Sin(t * 0.18f + i) * 18f;
                float my = ((MathF.Cos(seed * 1.3f) * 29341.7f % 1f + 1f) % 1f) * h - (t * 4.5f + i * 23f) % h;
                if (my < 0) my += h;
                byte a = (byte)(12 + 16 * (0.5f + 0.5f * MathF.Sin(t * 0.7f + i)));
                motePaint.Color = new SKColor(200, 196, 188, a);
                c.DrawCircle(mx, my, (i % 3 == 0) ? 1.3f : 0.9f, motePaint);
            }
        }

        float dpi = DeviceDpi / 96f;
        float S(float v) => v * dpi;

        _cardHits.Clear();
        _tourHits.Clear();
        _paceHits.Clear();

        float leftW = MathF.Min(S(374f), w * 0.34f);
        using var hairline = new SKPaint { Color = new SKColor(42, 42, 54), StrokeWidth = 1f, IsAntialias = true };
        c.DrawLine(leftW, 0, leftW, h, hairline);

        using var serifTitle = new SKFont(SKTypeface.FromFamilyName("Georgia", SKFontStyle.Normal), S(25f));
        using var sansSmallCaps = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(10.5f));
        using var sansTitle = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(13.5f));
        using var serifItalic = new SKFont(SKTypeface.FromFamilyName("Georgia", SKFontStyle.Italic), S(12.0f));
        using var sansBody = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(11.5f));
        using var sansMicro = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(10.5f));

        using var ivory = new SKPaint { Color = new SKColor(240, 236, 228), IsAntialias = true };
        using var silver = new SKPaint { Color = new SKColor(186, 188, 198), IsAntialias = true };
        using var muted = new SKPaint { Color = new SKColor(144, 148, 162), IsAntialias = true };
        using var amber = new SKPaint { Color = new SKColor(218, 178, 120), IsAntialias = true };

        // ==================== LEFT WING: Masthead, Curated Walks & Live Placard Preview ====================
        float padL = S(24f);
        float innerLW = leftW - padL * 2f;
        float yL = S(24f);

        c.DrawText("K A L L I S T A", padL, yL + S(20f), serifTitle, ivory);
        string tagRight = "GALLERY & TOUR GUIDE";
        c.DrawText(tagRight, leftW - padL - sansSmallCaps.MeasureText(tagRight), yL + S(17f), sansSmallCaps, muted);
        yL += S(30f);
        c.DrawText("AI creates · Curator guides", padL, yL + S(12f), serifItalic, amber);
        yL += S(24f);

        // Auto-Walk Pace selector row
        c.DrawText("PACE", padL, yL + S(16f), sansSmallCaps, silver);
        float px = padL + S(48f);
        for (int i = 0; i < Paces.Length; i++)
        {
            float pw = S(i == 0 ? 64f : 44f);
            var pr = new SKRect(px, yL, px + pw, yL + S(25f));
            bool sel = i == _selectedPaceIndex;
            bool hov = i == _hoverPace;
            using var bg = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = sel ? new SKColor(214, 174, 118, 68) : (hov ? new SKColor(38, 38, 50) : new SKColor(16, 16, 23)),
            };
            using var brd = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = sel ? 1.35f : 1f,
                Color = sel ? new SKColor(224, 186, 128, 235) : new SKColor(52, 54, 68),
            };
            c.DrawRoundRect(pr, S(6f), S(6f), bg);
            c.DrawRoundRect(pr, S(6f), S(6f), brd);

            float tw = sansMicro.MeasureText(Paces[i].Label);
            c.DrawText(Paces[i].Label, pr.MidX - tw * 0.5f, pr.MidY + S(3.8f), sansMicro, sel ? ivory : silver);
            _paceHits.Add((pr, i));
            px += pw + S(6f);
        }
        yL += S(35f);

        c.DrawLine(padL, yL, leftW - padL, yL, hairline);
        yL += S(13f);

        c.DrawText("CURATED WALKS", padL, yL + S(11f), sansSmallCaps, silver);
        yL += S(19f);

        foreach (var tour in _tours)
        {
            float cardH = S(66f);
            var tr = new SKRect(padL, yL, leftW - padL, yL + cardH);
            bool hov = ReferenceEquals(tour, _hoverTour);

            using var bg = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = hov ? new SKColor(24, 24, 34) : new SKColor(12, 12, 17),
            };
            using var brd = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = hov ? 1.25f : 1f,
                Color = hov ? new SKColor(218, 178, 120, 210) : new SKColor(40, 40, 52),
            };
            c.DrawRoundRect(tr, S(5f), S(5f), bg);
            c.DrawRoundRect(tr, S(5f), S(5f), brd);

            c.DrawText(tour.Title, tr.Left + S(12f), tr.Top + S(20f), sansTitle, ivory);
            string countBadge = $"{tour.ExhibitIds.Count} rooms →";
            float bw = sansMicro.MeasureText(countBadge);
            c.DrawText(countBadge, tr.Right - S(10f) - bw, tr.Top + S(19f), sansMicro, hov ? amber : silver);

            DrawBoundedLines(c, tour.Epigraph, serifItalic, muted, tr.Left + S(12f), tr.Top + S(39f), innerLW - S(24f), S(15f), maxLines: 2);

            _tourHits.Add((tr, tour));
            yL += cardH + S(7f);
        }

        // Bottom placard preview card when hovering a room or tour
        float previewTop = yL + S(6f);
        if (previewTop < h - S(92f))
        {
            var prevBox = new SKRect(padL, previewTop, leftW - padL, h - S(16f));
            using var pBg = new SKPaint { Color = new SKColor(11, 11, 16), Style = SKPaintStyle.Fill, IsAntialias = true };
            c.DrawRoundRect(prevBox, S(5f), S(5f), pBg);
            c.DrawRoundRect(prevBox, S(5f), S(5f), hairline);

            float pxIn = prevBox.Left + S(13f);
            float pwIn = prevBox.Width - S(26f);
            float py = prevBox.Top + S(20f);

            if (_hoverExhibit is { } he)
            {
                using var exPaint = new SKPaint { Color = he.Accent, IsAntialias = true };
                c.DrawText("WALL PLACARD PREVIEW", pxIn, py, sansSmallCaps, exPaint);
                py += S(20f);
                c.DrawText(he.Title, pxIn, py, sansTitle, ivory);
                py += S(17f);
                py = DrawWrappedText(c, he.Subtitle, serifItalic, exPaint, pxIn, py, pwIn, prevBox.Bottom - S(10f), S(15.5f));
                py += S(4f);
                DrawWrappedText(c, he.DocentPlacard, sansBody, silver, pxIn, py, pwIn, prevBox.Bottom - S(10f), S(16.0f));
            }
            else if (_hoverTour is { } ht)
            {
                c.DrawText("CURATED WALK NOTES", pxIn, py, sansSmallCaps, amber);
                py += S(20f);
                c.DrawText(ht.Title, pxIn, py, sansTitle, ivory);
                py += S(18f);
                DrawWrappedText(c, ht.Description, sansBody, silver, pxIn, py, pwIn, prevBox.Bottom - S(10f), S(16.0f));
            }
            else
            {
                c.DrawText("HOW TO WALK THE GALLERY", pxIn, py, sansSmallCaps, amber);
                py += S(20f);
                DrawWrappedText(c,
                    "Click any room on the right to enter, or launch a Curated Walk above. Inside a room: [I] toggles Studio Notes, [PgUp / PgDn] steps rooms, [H] enters pure immersion, and [Esc] returns here.",
                    sansBody, silver, pxIn, py, pwIn, prevBox.Bottom - S(10f), S(16.2f));
            }
        }

        // ==================== RIGHT HALL: Scrollable Grid of Exhibit Room Cards ====================
        float hallLeft = leftW + S(26f);
        float hallRight = w - S(28f);
        float hallW = MathF.Max(S(240f), hallRight - hallLeft);

        float headerY = S(26f);
        c.DrawText($"THE COLLECTION  ·  { _exhibits.Count } ROOMS", hallLeft, headerY + S(14f), sansSmallCaps, silver);
        string hintRight = "Click any room to enter  ·  Mouse wheel to scroll";
        float hrW = sansMicro.MeasureText(hintRight);
        c.DrawText(hintRight, hallRight - hrW, headerY + S(14f), sansMicro, muted);

        float gridTop = S(56f);
        var hallClip = new SKRect(leftW + 1f, gridTop, w, h);
        c.Save();
        c.ClipRect(hallClip);

        int cols = hallW >= S(820f) ? 3 : (hallW >= S(510f) ? 2 : 1);
        float gap = S(14f);
        float cardW = (hallW - gap * (cols - 1)) / cols;
        float roomCardH = S(140f);

        int rows = (_exhibits.Count + cols - 1) / cols;
        float contentH = rows * (roomCardH + gap) + S(24f);
        _maxScrollY = MathF.Max(0f, contentH - (h - gridTop));
        _scrollY = Math.Clamp(_scrollY, 0f, _maxScrollY);

        for (int idx = 0; idx < _exhibits.Count; idx++)
        {
            var ex = _exhibits[idx];
            int col = idx % cols;
            int row = idx / cols;

            float cx0 = hallLeft + col * (cardW + gap);
            float cy0 = gridTop + row * (roomCardH + gap) - _scrollY;
            var cr = new SKRect(cx0, cy0, cx0 + cardW, cy0 + roomCardH);

            if (cr.Bottom < gridTop || cr.Top > h)
                continue;

            bool hov = ReferenceEquals(ex, _hoverExhibit);
            using var bg = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = hov ? new SKColor(22, 22, 31) : new SKColor(11, 11, 16),
            };
            using var brd = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = hov ? 1.6f : 1.0f,
                Color = hov ? ex.Accent : new SKColor(40, 40, 52),
            };
            c.DrawRoundRect(cr, S(5f), S(5f), bg);
            c.DrawRoundRect(cr, S(5f), S(5f), brd);

            // Geometric sigil box on left of card
            float sigSize = S(72f);
            var sigRect = new SKRect(cr.Left + S(12f), cr.Top + S(14f), cr.Left + S(12f) + sigSize, cr.Top + S(14f) + sigSize);
            using var sigBg = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(6, 6, 9) };
            c.DrawRoundRect(sigRect, S(4f), S(4f), sigBg);
            c.DrawRoundRect(sigRect, S(4f), S(4f), hairline);
            ExhibitCatalog.DrawSigil(c, sigRect, ex.Sigil, ex.Accent, t);

            float textX = sigRect.Right + S(13f);
            float badgeReserve = !string.IsNullOrWhiteSpace(ex.StudioNotesMarkdown) ? S(50f) : 0f;
            float titleW = cr.Right - S(12f) - textX - badgeReserve;
            float subW = cr.Right - S(12f) - textX;

            c.DrawText(TrimToWidth(ex.Title, sansTitle, titleW), textX, cr.Top + S(28f), sansTitle, ivory);

            if (!string.IsNullOrWhiteSpace(ex.StudioNotesMarkdown))
            {
                string bTxt = "Essay";
                float nw = sansMicro.MeasureText(bTxt);
                var pill = new SKRect(cr.Right - S(18f) - nw, cr.Top + S(13f), cr.Right - S(10f), cr.Top + S(30f));
                using var pFill = new SKPaint { Color = ex.Accent.WithAlpha(24), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var pBrd  = new SKPaint { Color = ex.Accent.WithAlpha(110), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
                using var pTxt  = new SKPaint { Color = ex.Accent.WithAlpha(220), IsAntialias = true };
                c.DrawRoundRect(pill, S(3f), S(3f), pFill);
                c.DrawRoundRect(pill, S(3f), S(3f), pBrd);
                c.DrawText(bTxt, pill.Left + S(4f), pill.Bottom - S(4.5f), sansMicro, pTxt);
            }

            DrawBoundedLines(c, ex.Subtitle, serifItalic, silver, textX, cr.Top + S(48f), subW, S(16f), maxLines: 2);

            // Subtle divider + clean concise medium summary along bottom of card
            float divY = cr.Bottom - S(31f);
            c.DrawLine(cr.Left + S(12f), divY, cr.Right - S(12f), divY, hairline);
            string med = TrimToWidth(ex.Medium, sansMicro, cr.Width - S(24f));
            c.DrawText(med, cr.Left + S(12f), cr.Bottom - S(11f), sansMicro, muted);

            _cardHits.Add((cr, ex));
        }

        // Visible scroll track + thumb on far right edge
        if (_maxScrollY > 1f)
        {
            float viewH = h - gridTop - S(12f);
            float trackX = w - S(10f);
            using var trackPaint = new SKPaint { Color = new SKColor(28, 30, 38), StrokeWidth = S(4f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            c.DrawLine(trackX, gridTop + S(4f), trackX, gridTop + viewH, trackPaint);

            float thumbH = MathF.Max(S(38f), viewH * (viewH / contentH));
            float thumbY = gridTop + S(4f) + (_scrollY / _maxScrollY) * (viewH - thumbH);
            using var scPaint = new SKPaint { Color = new SKColor(124, 128, 146, 210), StrokeWidth = S(4f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            c.DrawLine(trackX, thumbY, trackX, thumbY + thumbH, scPaint);
        }

        c.Restore();
    }

    private static void DrawBoundedLines(
        SKCanvas c, string text, SKFont font, SKPaint paint,
        float x, float y, float maxW, float lineH, int maxLines)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string line = "";
        int drawn = 0;
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            string test = line.Length == 0 ? w : $"{line} {w}";
            if (font.MeasureText(test) > maxW && line.Length > 0)
            {
                if (drawn + 1 >= maxLines)
                {
                    string rest = string.Join(" ", words[i..]);
                    c.DrawText(TrimToWidth($"{line} {rest}", font, maxW), x, y, font, paint);
                    return;
                }
                c.DrawText(line, x, y, font, paint);
                y += lineH;
                drawn++;
                line = w;
            }
            else
            {
                line = test;
            }
        }
        if (line.Length > 0 && drawn < maxLines)
            c.DrawText(TrimToWidth(line, font, maxW), x, y, font, paint);
    }

    private static string TrimToWidth(string text, SKFont font, float maxWidth)
    {
        if (maxWidth <= 10f || font.MeasureText(text) <= maxWidth)
            return text;
        ReadOnlySpan<char> span = text.AsSpan();
        int len = span.Length;
        while (len > 4)
        {
            len--;
            string candidate = string.Concat(span.Slice(0, len), "…");
            if (font.MeasureText(candidate) <= maxWidth)
                return candidate;
        }
        return "…";
    }

    private static float DrawWrappedText(
        SKCanvas c, string text, SKFont font, SKPaint paint,
        float x, float y, float maxW, float maxY, float lineH)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string line = "";
        foreach (string w in words)
        {
            string test = line.Length == 0 ? w : $"{line} {w}";
            if (font.MeasureText(test) > maxW && line.Length > 0)
            {
                if (y + lineH > maxY) return y;
                c.DrawText(line, x, y, font, paint);
                y += lineH;
                line = w;
            }
            else
            {
                line = test;
            }
        }
        if (line.Length > 0 && y <= maxY)
        {
            c.DrawText(line, x, y, font, paint);
            y += lineH;
        }
        return y;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        ExhibitEntry? newEx = null;
        CuratedTour? newTour = null;
        int newPace = -1;

        foreach (var (r, pIdx) in _paceHits)
        {
            if (r.Contains(e.X, e.Y)) { newPace = pIdx; break; }
        }
        if (newPace < 0)
        {
            foreach (var (r, tour) in _tourHits)
            {
                if (r.Contains(e.X, e.Y)) { newTour = tour; break; }
            }
        }
        if (newPace < 0 && newTour is null)
        {
            foreach (var (r, ex) in _cardHits)
            {
                if (r.Contains(e.X, e.Y)) { newEx = ex; break; }
            }
        }

        Cursor = (newEx is not null || newTour is not null || newPace >= 0) ? Cursors.Hand : Cursors.Default;
        if (!ReferenceEquals(newEx, _hoverExhibit) || !ReferenceEquals(newTour, _hoverTour) || newPace != _hoverPace)
        {
            _hoverExhibit = newEx;
            _hoverTour = newTour;
            _hoverPace = newPace;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left) return;

        foreach (var (r, pIdx) in _paceHits)
        {
            if (r.Contains(e.X, e.Y))
            {
                _selectedPaceIndex = pIdx;
                Invalidate();
                return;
            }
        }
        foreach (var (r, tour) in _tourHits)
        {
            if (r.Contains(e.X, e.Y))
            {
                TourSelected?.Invoke(tour, SelectedAutoWalkSeconds);
                return;
            }
        }
        foreach (var (r, ex) in _cardHits)
        {
            if (r.Contains(e.X, e.Y))
            {
                ExhibitSelected?.Invoke(ex);
                return;
            }
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_maxScrollY <= 0f) return;
        _scrollY = Math.Clamp(_scrollY - e.Delta * 0.55f, 0f, _maxScrollY);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
            _backBuffer?.Dispose();
        }
        base.Dispose(disposing);
    }
}
