using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using SkiaSharp;

/// <summary>
/// Dark-museum right-hand drawer rendering an exhibit's Wall Placard, What to Watch For,
/// Interaction notes, and typeset Markdown Studio Notes (<c>README.md</c>).
/// </summary>
internal sealed class DocentPanel : Control
{
    private ExhibitEntry? _entry;
    private float _scrollY;
    private float _maxScrollY;
    private Bitmap? _backBuffer;
    private SKRect _closeRect;

    public event Action? CloseRequested;

    public DocentPanel()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque |
            ControlStyles.UserPaint |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable,
            true);
        BackColor = Color.FromArgb(9, 9, 13);
    }

    public void SetExhibit(ExhibitEntry entry)
    {
        _entry = entry;
        _scrollY = 0f;
        Invalidate();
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
            RenderDrawer(surface.Canvas, w, h);
        }
        finally
        {
            _backBuffer.UnlockBits(data);
        }

        e.Graphics.DrawImageUnscaled(_backBuffer, 0, 0);
    }

    private void RenderDrawer(SKCanvas c, int w, int h)
    {
        c.Clear(new SKColor(9, 9, 13));
        float dpi = DeviceDpi / 96f;
        float S(float v) => v * dpi;

        using var border = new SKPaint { Color = new SKColor(38, 38, 48), StrokeWidth = 1f, IsAntialias = true };
        c.DrawLine(0, 0, 0, h, border);

        if (_entry is null) return;

        using var fSmallCaps = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(10.2f));
        using var fTitle     = new SKFont(SKTypeface.FromFamilyName("Georgia", SKFontStyle.Normal), S(22f));
        using var fH2        = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(13.5f));
        using var fItalic    = new SKFont(SKTypeface.FromFamilyName("Georgia", SKFontStyle.Italic), S(12.8f));
        using var fBody      = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(11.5f));
        using var fMono      = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(11.0f));

        using var ivory  = new SKPaint { Color = new SKColor(240, 236, 228), IsAntialias = true };
        using var silver = new SKPaint { Color = new SKColor(192, 194, 204), IsAntialias = true };
        using var muted  = new SKPaint { Color = new SKColor(148, 152, 166), IsAntialias = true };
        using var accent = new SKPaint { Color = _entry.Accent, IsAntialias = true };

        float pad = S(22f);
        float textW = MathF.Max(S(120f), w - pad * 2f - S(8f));

        // Fixed top bar inside drawer with geometric '×' close button (no font glyph fallback)
        float headerH = S(40f);
        c.DrawText("WALL PLACARD & STUDIO NOTES", pad, S(25f), fSmallCaps, muted);
        _closeRect = new SKRect(w - S(38f), S(8f), w - S(14f), S(32f));
        using (var closeBg = new SKPaint { Color = new SKColor(20, 20, 28), Style = SKPaintStyle.Fill, IsAntialias = true })
        using (var closeBrd = new SKPaint { Color = new SKColor(48, 50, 62), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true })
        using (var closeX = new SKPaint { Color = new SKColor(192, 194, 204), Style = SKPaintStyle.Stroke, StrokeWidth = S(1.5f), StrokeCap = SKStrokeCap.Round, IsAntialias = true })
        {
            c.DrawRoundRect(_closeRect, S(4f), S(4f), closeBg);
            c.DrawRoundRect(_closeRect, S(4f), S(4f), closeBrd);
            float cx = _closeRect.MidX, cy = _closeRect.MidY, cr = S(4.5f);
            c.DrawLine(cx - cr, cy - cr, cx + cr, cy + cr, closeX);
            c.DrawLine(cx + cr, cy - cr, cx - cr, cy + cr, closeX);
        }
        c.DrawLine(pad, headerH, w - pad, headerH, border);

        c.Save();
        c.ClipRect(new SKRect(1f, headerH + 1f, w, h));

        float y = headerH + S(24f) - _scrollY;
        float startY = y;

        // 1. Placard Title, Epigraph & Medium
        c.DrawText(_entry.Title, pad, y + S(17f), fTitle, ivory);
        y += S(31f);

        y = DrawWrapped(c, _entry.Subtitle, fItalic, accent, pad, y + S(6f), textW, S(18.5f));
        y += S(8f);
        y = DrawWrapped(c, _entry.Medium, fMono, muted, pad, y + S(4f), textW, S(15.5f));
        y += S(16f);

        // 2. Docent Overview
        y = DrawWrapped(c, _entry.DocentPlacard, fBody, silver, pad, y + S(4f), textW, S(17.8f));
        y += S(16f);

        // 3. What to Watch For callout box
        float boxTop = y;
        float probeY = MeasureWrapped(_entry.WatchFor, fBody, textW - S(26f), S(17.2f));
        var watchBox = new SKRect(pad, boxTop, pad + textW, boxTop + S(44f) + probeY);
        using (var boxBg = new SKPaint { Color = _entry.Accent.WithAlpha(22), Style = SKPaintStyle.Fill, IsAntialias = true })
        using (var boxStripe = new SKPaint { Color = _entry.Accent.WithAlpha(200), StrokeWidth = S(2.8f), IsAntialias = true })
        {
            c.DrawRoundRect(watchBox, S(5f), S(5f), boxBg);
            c.DrawLine(watchBox.Left + S(1.4f), watchBox.Top + S(5f), watchBox.Left + S(1.4f), watchBox.Bottom - S(5f), boxStripe);
        }
        c.DrawText("WHAT TO WATCH FOR", pad + S(14f), boxTop + S(20f), fSmallCaps, accent);
        DrawWrapped(c, _entry.WatchFor, fBody, ivory, pad + S(14f), boxTop + S(40f), textW - S(26f), S(17.2f));
        y = watchBox.Bottom + S(16f);

        // 4. Interaction hint
        c.DrawText("INTERACTION", pad, y + S(11f), fSmallCaps, muted);
        y += S(18f);
        y = DrawWrapped(c, _entry.InteractionHint, fBody, silver, pad, y + S(4f), textW, S(16.8f));
        y += S(20f);

        // 5. Full Markdown Studio Notes (if present)
        if (!string.IsNullOrWhiteSpace(_entry.StudioNotesMarkdown))
        {
            c.DrawLine(pad, y, pad + textW, y, border);
            y += S(20f);
            c.DrawText("ARTIST'S STUDIO NOTES  ·  SCROLL FOR FULL ESSAY", pad, y + S(10f), fSmallCaps, accent);
            y += S(24f);

            y = RenderMarkdown(c, _entry.StudioNotesMarkdown!, _entry.Subtitle, fH2, fBody, fItalic, fMono, ivory, silver, muted, border, pad, y, textW, S);
        }

        y += S(28f);
        float totalContentH = y - startY;
        float viewH = MathF.Max(1f, h - headerH - S(12f));
        _maxScrollY = MathF.Max(0f, totalContentH - viewH);
        if (_scrollY > _maxScrollY) _scrollY = _maxScrollY;

        if (_maxScrollY > 1f)
        {
            float trackX = w - S(8f);
            using var trackPaint = new SKPaint { Color = new SKColor(26, 28, 36), StrokeWidth = S(4f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            c.DrawLine(trackX, headerH + S(6f), trackX, headerH + S(6f) + viewH, trackPaint);

            float thumbH = MathF.Max(S(34f), viewH * (viewH / totalContentH));
            float thumbY = headerH + S(6f) + (_scrollY / _maxScrollY) * (viewH - thumbH);
            using var sc = new SKPaint { Color = new SKColor(126, 130, 148, 210), StrokeWidth = S(4f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            c.DrawLine(trackX, thumbY, trackX, thumbY + thumbH, sc);
        }

        c.Restore();
    }

    private static float RenderMarkdown(
        SKCanvas c, string md, string exhibitSubtitle,
        SKFont fH2, SKFont fBody, SKFont fItalic, SKFont fMono,
        SKPaint ivory, SKPaint silver, SKPaint muted, SKPaint border,
        float x, float y, float maxW, Func<float, float> S)
    {
        string[] rawLines = md.Replace("\r\n", "\n").Split('\n');
        var para = new List<string>();
        bool inCode = false;

        void FlushPara()
        {
            if (para.Count == 0) return;
            string joined = CleanInlineMarkdown(string.Join(" ", para));
            y = DrawWrapped(c, joined, fBody, silver, x, y + S(4f), maxW, S(17f));
            y += S(8f);
            para.Clear();
        }

        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i].TrimEnd();
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("```"))
            {
                FlushPara();
                inCode = !inCode;
                y += S(4f);
                continue;
            }
            if (inCode)
            {
                y = DrawWrapped(c, line, fMono, muted, x + S(8f), y + S(3f), maxW - S(8f), S(15f));
                continue;
            }
            if (trimmed.Length == 0)
            {
                FlushPara();
                continue;
            }
            if (trimmed is "---" or "***")
            {
                FlushPara();
                y += S(4f);
                c.DrawLine(x, y, x + maxW, y, border);
                y += S(12f);
                continue;
            }
            if (trimmed.StartsWith("# "))
            {
                FlushPara();
                // Skip top H1 if it duplicates exhibit title
                if (i <= 2) continue;
                y += S(6f);
                y = DrawWrapped(c, CleanInlineMarkdown(trimmed[2..]), fH2, ivory, x, y + S(6f), maxW, S(19f));
                y += S(6f);
                continue;
            }
            if (trimmed.StartsWith("## ") || trimmed.StartsWith("### "))
            {
                FlushPara();
                string hText = trimmed.StartsWith("### ") ? trimmed[4..] : trimmed[3..];
                y += S(11f);
                y = DrawWrapped(c, CleanInlineMarkdown(hText), fH2, ivory, x, y + S(7f), maxW, S(18.5f));
                y += S(7f);
                continue;
            }
            if (trimmed.StartsWith("> "))
            {
                FlushPara();
                string quote = CleanInlineMarkdown(trimmed[2..]);
                if (i <= 5 && string.Equals(quote.Trim(), exhibitSubtitle.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                y = DrawWrapped(c, quote, fItalic, ivory, x + S(10f), y + S(4f), maxW - S(10f), S(17.5f));
                y += S(8f);
                continue;
            }
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || Regex.IsMatch(trimmed, @"^\d+\.\s"))
            {
                FlushPara();
                string itemText = Regex.Replace(trimmed, @"^([-*]|\d+\.)\s+", "");
                c.DrawText("·", x + S(2f), y + S(13f), fBody, muted);
                y = DrawWrapped(c, CleanInlineMarkdown(itemText), fBody, silver, x + S(13f), y + S(13f), maxW - S(13f), S(16.8f)) - S(9f);
                y += S(4f);
                continue;
            }
            if (trimmed.StartsWith("|"))
            {
                FlushPara();
                if (Regex.IsMatch(trimmed, @"^\|[\s\-:|]+\|$")) continue;
                string rowText = string.Join("  ·  ", trimmed.Trim('|').Split('|').Select(s => CleanInlineMarkdown(s.Trim())));
                y = DrawWrapped(c, rowText, fMono, muted, x + S(4f), y + S(12f), maxW - S(4f), S(15f)) - S(8f);
                y += S(3f);
                continue;
            }

            para.Add(trimmed);
        }

        FlushPara();
        return y;
    }

    private static string CleanInlineMarkdown(string s)
    {
        // Strip markdown links [text](url) -> text, bold/italic markers, and simple TeX delimiters
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        s = s.Replace("**", "").Replace("`", "");
        s = Regex.Replace(s, @"(?<!\w)\*([^*]+)\*(?!\w)", "$1");
        s = s.Replace("$$", "").Replace("$", "");
        return s;
    }

    private static float MeasureWrapped(string text, SKFont font, float maxW, float lineH)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string line = "";
        int lines = 0;
        foreach (string w in words)
        {
            string test = line.Length == 0 ? w : $"{line} {w}";
            if (font.MeasureText(test) > maxW && line.Length > 0)
            {
                lines++;
                line = w;
            }
            else line = test;
        }
        if (line.Length > 0) lines++;
        return lines * lineH;
    }

    private static float DrawWrapped(SKCanvas c, string text, SKFont font, SKPaint paint, float x, float y, float maxW, float lineH)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string line = "";
        foreach (string w in words)
        {
            string test = line.Length == 0 ? w : $"{line} {w}";
            if (font.MeasureText(test) > maxW && line.Length > 0)
            {
                c.DrawText(line, x, y, font, paint);
                y += lineH;
                line = w;
            }
            else line = test;
        }
        if (line.Length > 0)
        {
            c.DrawText(line, x, y, font, paint);
            y += lineH;
        }
        return y;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && _closeRect.Contains(e.X, e.Y))
            CloseRequested?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _closeRect.Contains(e.X, e.Y) ? Cursors.Hand : Cursors.Default;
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
        if (disposing) _backBuffer?.Dispose();
        base.Dispose(disposing);
    }
}
