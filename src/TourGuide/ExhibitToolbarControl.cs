using System.Drawing.Imaging;
using Kallista.Canvas;
using SkiaSharp;

/// <summary>
/// Custom SkiaSharp-rendered dark museum parameter bar for <see cref="IConfigurableSketch"/>.
/// Replaces native white Win32 ComboBoxes and TrackBars with quiet nocturnal pills and sliders,
/// and computes its exact multi-row height so controls are never clipped by the stage.
/// </summary>
internal sealed class ExhibitToolbarControl : Control
{
    private readonly IConfigurableSketch _configurable;
    private readonly SKColor _accent;
    private readonly int[] _optionIndices;
    private readonly double[] _sliderValues;

    private readonly List<(SKRect Rect, int OptionIdx)> _optionHits = [];
    private readonly List<(SKRect Rect, SKRect TrackRect, int SliderIdx)> _sliderHits = [];

    private Bitmap? _backBuffer;
    private int _hoverOption = -1;
    private int _hoverSlider = -1;
    private int _draggingSlider = -1;

    public event Action? InteractionCompleted;

    public ExhibitToolbarControl(IConfigurableSketch configurable, SKColor accent)
    {
        _configurable = configurable;
        _accent = accent;

        _optionIndices = new int[configurable.Options.Count];
        for (int i = 0; i < configurable.Options.Count; i++)
        {
            var opt = configurable.Options[i];
            _optionIndices[i] = Math.Clamp(opt.DefaultIndex, 0, Math.Max(0, opt.Choices.Count - 1));
        }

        _sliderValues = new double[configurable.Sliders.Count];
        for (int i = 0; i < configurable.Sliders.Count; i++)
            _sliderValues[i] = configurable.Sliders[i].Default;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque |
            ControlStyles.UserPaint |
            ControlStyles.ResizeRedraw,
            true);
        BackColor = Color.FromArgb(11, 11, 16);
        UpdateRequiredHeight();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRequiredHeight();
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        UpdateRequiredHeight();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateRequiredHeight();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateRequiredHeight();
    }

    public void UpdateRequiredHeight()
    {
        int w = Math.Max(320, ClientSize.Width > 0 ? ClientSize.Width : (Width > 0 ? Width : (Parent?.ClientSize.Width ?? 960)));
        int reqH = ComputeLayout(w, recordHits: false);
        if (Height != reqH)
        {
            Height = reqH;
            Parent?.PerformLayout();
        }
    }

    private int ComputeLayout(int width, bool recordHits)
    {
        float dpi = DeviceDpi / 96f;
        float S(float v) => v * dpi;

        if (recordHits)
        {
            _optionHits.Clear();
            _sliderHits.Clear();
        }

        float padX = S(14f);
        float padTop = S(8f);
        float padBottom = S(9f);
        float gapX = S(10f);
        float gapY = S(8f);
        float rowH = S(38f);
        float maxRight = MathF.Max(padX + S(180f), width - padX);

        float x = padX;
        float y = padTop;

        using var fLabel = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(9.5f));
        using var fValue = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(11.0f));

        // 1. Option selector tiles
        for (int i = 0; i < _configurable.Options.Count; i++)
        {
            var opt = _configurable.Options[i];
            float maxChoiceW = 0f;
            foreach (string ch in opt.Choices)
                maxChoiceW = MathF.Max(maxChoiceW, fValue.MeasureText(ch));
            float tileW = Math.Clamp(MathF.Max(fLabel.MeasureText(opt.Name.ToUpperInvariant()), maxChoiceW) + S(32f), S(108f), S(186f));

            if (x > padX && x + tileW > maxRight)
            {
                x = padX;
                y += rowH + gapY;
            }

            if (recordHits)
                _optionHits.Add((new SKRect(x, y, x + tileW, y + rowH), i));

            x += tileW + gapX;
        }

        // 2. Slider tiles
        float sliderTileW = S(148f);
        for (int i = 0; i < _configurable.Sliders.Count; i++)
        {
            if (x > padX && x + sliderTileW > maxRight)
            {
                x = padX;
                y += rowH + gapY;
            }

            if (recordHits)
            {
                var tileRect = new SKRect(x, y, x + sliderTileW, y + rowH);
                var trackRect = new SKRect(x + S(8f), y + S(25f), x + sliderTileW - S(8f), y + S(31f));
                _sliderHits.Add((tileRect, trackRect, i));
            }

            x += sliderTileW + gapX;
        }

        return (int)MathF.Ceiling(y + rowH + padBottom);
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = Math.Max(1, ClientSize.Width);
        int reqH = ComputeLayout(w, recordHits: false);
        if (Height != reqH)
        {
            Height = reqH;
            Parent?.PerformLayout();
        }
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
            RenderBar(surface.Canvas, w, h);
        }
        finally
        {
            _backBuffer.UnlockBits(data);
        }

        e.Graphics.DrawImageUnscaled(_backBuffer, 0, 0);
    }

    private void RenderBar(SKCanvas c, int w, int h)
    {
        c.Clear(new SKColor(11, 11, 16));
        ComputeLayout(w, recordHits: true);

        float dpi = DeviceDpi / 96f;
        float S(float v) => v * dpi;

        using var bottomBorder = new SKPaint { Color = new SKColor(36, 36, 46), StrokeWidth = 1f, IsAntialias = true };
        c.DrawLine(0, h - 1, w, h - 1, bottomBorder);

        using var fLabel = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright), S(9.2f));
        using var fVal   = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal), S(11.0f));
        using var fMono  = new SKFont(SKTypeface.FromFamilyName("Consolas", SKFontStyle.Normal), S(10.0f));

        using var pLabel  = new SKPaint { Color = new SKColor(146, 150, 164), IsAntialias = true };
        using var pIvory  = new SKPaint { Color = new SKColor(236, 232, 224), IsAntialias = true };
        using var pAccent = new SKPaint { Color = _accent, IsAntialias = true };

        // Draw option dropdown pills
        foreach (var (r, idx) in _optionHits)
        {
            var opt = _configurable.Options[idx];
            bool hov = idx == _hoverOption;
            string choice = opt.Choices.Count > 0 ? opt.Choices[_optionIndices[idx]] : "";

            using var bg = new SKPaint
            {
                Color = hov ? new SKColor(24, 24, 34) : new SKColor(16, 16, 23),
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
            };
            using var brd = new SKPaint
            {
                Color = hov ? _accent.WithAlpha(185) : new SKColor(42, 42, 54),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = true,
            };
            c.DrawRoundRect(r, S(4f), S(4f), bg);
            c.DrawRoundRect(r, S(4f), S(4f), brd);

            c.DrawText(opt.Name.ToUpperInvariant(), r.Left + S(9f), r.Top + S(13f), fLabel, pLabel);
            c.DrawText(choice, r.Left + S(9f), r.Bottom - S(7f), fVal, pIvory);

            // Crisp geometric chevron on right
            float cx = r.Right - S(12f), cy = r.Bottom - S(11f);
            using var chev = new SKPaint { Color = hov ? _accent : new SKColor(146, 150, 164), StrokeWidth = S(1.4f), Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
            c.DrawLine(cx - S(3.5f), cy - S(1.8f), cx, cy + S(1.8f), chev);
            c.DrawLine(cx, cy + S(1.8f), cx + S(3.5f), cy - S(1.8f), chev);
        }

        // Draw slider tiles
        foreach (var (r, tr, idx) in _sliderHits)
        {
            var sl = _configurable.Sliders[idx];
            bool hov = idx == _hoverSlider || idx == _draggingSlider;
            double val = _sliderValues[idx];
            float frac = (float)Math.Clamp((val - sl.Min) / (sl.Max - sl.Min), 0.0, 1.0);

            using var bg = new SKPaint
            {
                Color = hov ? new SKColor(22, 22, 31) : new SKColor(15, 15, 21),
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
            };
            using var brd = new SKPaint
            {
                Color = hov ? _accent.WithAlpha(165) : new SKColor(36, 36, 48),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = true,
            };
            c.DrawRoundRect(r, S(4f), S(4f), bg);
            c.DrawRoundRect(r, S(4f), S(4f), brd);

            c.DrawText(sl.Name.ToUpperInvariant(), r.Left + S(8f), r.Top + S(13.5f), fLabel, pLabel);
            string valStr = val.ToString(sl.Format);
            float vw = fMono.MeasureText(valStr);
            c.DrawText(valStr, r.Right - S(8f) - vw, r.Top + S(13.5f), fMono, pAccent);

            float trackY = tr.MidY;
            float fillX = tr.Left + tr.Width * frac;
            using var trackBg = new SKPaint { Color = new SKColor(48, 50, 62), StrokeWidth = S(2.4f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            using var trackFill = new SKPaint { Color = _accent.WithAlpha(220), StrokeWidth = S(2.6f), StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            c.DrawLine(tr.Left, trackY, tr.Right, trackY, trackBg);
            c.DrawLine(tr.Left, trackY, fillX, trackY, trackFill);

            using var thumb = new SKPaint { Color = hov ? new SKColor(248, 244, 236) : _accent, Style = SKPaintStyle.Fill, IsAntialias = true };
            c.DrawCircle(fillX, trackY, hov ? S(4.6f) : S(3.8f), thumb);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_draggingSlider >= 0)
        {
            UpdateSliderFromX(_draggingSlider, e.X);
            return;
        }

        int ho = -1, hs = -1;
        foreach (var (r, idx) in _optionHits)
            if (r.Contains(e.X, e.Y)) { ho = idx; break; }
        if (ho < 0)
        {
            foreach (var (r, _, idx) in _sliderHits)
                if (r.Contains(e.X, e.Y)) { hs = idx; break; }
        }

        if (ho != _hoverOption || hs != _hoverSlider)
        {
            _hoverOption = ho;
            _hoverSlider = hs;
            Cursor = (ho >= 0 || hs >= 0) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_draggingSlider < 0 && (_hoverOption >= 0 || _hoverSlider >= 0))
        {
            _hoverOption = -1;
            _hoverSlider = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        foreach (var (r, idx) in _optionHits)
        {
            if (r.Contains(e.X, e.Y))
            {
                if (e.Button == MouseButtons.Right)
                {
                    var opt = _configurable.Options[idx];
                    if (opt.Choices.Count > 0)
                    {
                        _optionIndices[idx] = (_optionIndices[idx] - 1 + opt.Choices.Count) % opt.Choices.Count;
                        opt.OnSelected(_optionIndices[idx]);
                        Invalidate();
                        InteractionCompleted?.Invoke();
                    }
                }
                else if (e.Button == MouseButtons.Left)
                {
                    OpenOptionMenu(idx, new Point((int)r.Left, (int)r.Bottom + 2));
                }
                return;
            }
        }

        if (e.Button == MouseButtons.Left)
        {
            foreach (var (r, _, idx) in _sliderHits)
            {
                if (r.Contains(e.X, e.Y))
                {
                    _draggingSlider = idx;
                    Capture = true;
                    UpdateSliderFromX(idx, e.X);
                    return;
                }
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_draggingSlider >= 0)
        {
            _draggingSlider = -1;
            Capture = false;
            Invalidate();
            InteractionCompleted?.Invoke();
        }
    }

    private void UpdateSliderFromX(int sliderIdx, float mouseX)
    {
        foreach (var (_, tr, idx) in _sliderHits)
        {
            if (idx != sliderIdx) continue;
            var sl = _configurable.Sliders[idx];
            double frac = Math.Clamp((mouseX - tr.Left) / Math.Max(1f, tr.Width), 0.0, 1.0);
            double snapped = Math.Round(frac * sl.Steps) / sl.Steps;
            double v = sl.Min + snapped * (sl.Max - sl.Min);
            _sliderValues[idx] = v;
            sl.OnChanged(v);
            Invalidate();
            break;
        }
    }

    private void OpenOptionMenu(int optIdx, Point location)
    {
        var opt = _configurable.Options[optIdx];
        if (opt.Choices.Count == 0) return;

        var menu = DarkMenuFactory.Create();
        for (int c = 0; c < opt.Choices.Count; c++)
        {
            int choiceIdx = c;
            var item = new ToolStripMenuItem(opt.Choices[c])
            {
                Checked = choiceIdx == _optionIndices[optIdx],
                ForeColor = Color.FromArgb(234, 230, 222),
            };
            item.Click += (_, _) =>
            {
                _optionIndices[optIdx] = choiceIdx;
                opt.OnSelected(choiceIdx);
                Invalidate();
                InteractionCompleted?.Invoke();
            };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => InteractionCompleted?.Invoke();
        menu.Show(this, location);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _backBuffer?.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Dark nocturnal museum renderer for popup dropdown menus.</summary>
internal static class DarkMenuFactory
{
    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(14, 14, 20);
        public override Color ImageMarginGradientBegin => Color.FromArgb(14, 14, 20);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(14, 14, 20);
        public override Color ImageMarginGradientEnd => Color.FromArgb(14, 14, 20);
        public override Color MenuBorder => Color.FromArgb(52, 54, 68);
        public override Color MenuItemBorder => Color.FromArgb(214, 174, 118);
        public override Color MenuItemSelected => Color.FromArgb(30, 30, 42);
        public override Color CheckBackground => Color.FromArgb(46, 40, 30);
        public override Color CheckSelectedBackground => Color.FromArgb(62, 52, 38);
    }

    public static ContextMenuStrip Create() => new()
    {
        Renderer = new ToolStripProfessionalRenderer(new DarkColorTable()),
        BackColor = Color.FromArgb(14, 14, 20),
        ForeColor = Color.FromArgb(234, 230, 222),
        ShowImageMargin = true,
        Font = new Font("Segoe UI", 9.5f),
    };
}
