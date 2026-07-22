namespace Kallista.Gpu;

using System.Drawing;
using Kallista.Canvas;

/// <summary>
/// A ready-to-run window for a fully GPU-resident <see cref="IGpuSketch"/>, with the
/// same controls as the rest of the gallery:
/// <list type="bullet">
///   <item><description><c>Space</c> — pause / resume</description></item>
///   <item><description><c>S</c> — save a PNG screenshot</description></item>
///   <item><description><c>C</c> — cycle the first option (e.g. color mode)</description></item>
///   <item><description><c>F11</c> — toggle fullscreen</description></item>
///   <item><description><c>Esc</c> — exit</description></item>
/// </list>
/// </summary>
public sealed class GpuSketchForm : Form
{
    private readonly D3D11SketchHost _host;
    private readonly string _baseTitle;
    private FormBorderStyle _windowedBorder;
    private FormWindowState _windowedState;
    private bool _isFullscreen;
    private double _fpsAccumulator;
    private int _fpsFrames;
    private double _displayFps;
    private FlowLayoutPanel? _optionsBar;
    private ComboBox? _firstCombo;

    public GpuSketchForm(IGpuSketch sketch)
    {
        ArgumentNullException.ThrowIfNull(sketch);

        _baseTitle = sketch.Title;
        Text = _baseTitle;
        Width = 1280;
        Height = 800;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = System.Drawing.Color.Black;
        KeyPreview = true;

        _host = new D3D11SketchHost(sketch) { Dock = DockStyle.Fill };
        _host.FrameRendered += OnFrameRendered;
        _host.ScreenshotSaved += OnScreenshotSaved;
        Controls.Add(_host);

        if (sketch is IConfigurableSketch configurable && configurable.Options.Count > 0)
            BuildOptionsBar(configurable);
    }

    private void BuildOptionsBar(IConfigurableSketch configurable)
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.FromArgb(18, 18, 22),
            Padding = new Padding(8, 5, 8, 6),
        };

        foreach (var option in configurable.Options)
        {
            var combo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(32, 32, 40),
                ForeColor = Color.White,
                Width = 150,
            };
            foreach (var choice in option.Choices)
                combo.Items.Add(choice);
            combo.SelectedIndex = Math.Clamp(option.DefaultIndex, 0, Math.Max(0, option.Choices.Count - 1));

            var captured = option;
            combo.SelectedIndexChanged += (_, _) =>
            {
                captured.OnSelected(combo.SelectedIndex);
                _host.Focus();
            };

            bar.Controls.Add(MakeTile(option.Name, combo, out _));
            _firstCombo ??= combo;
        }

        foreach (var slider in configurable.Sliders)
        {
            var track = new TrackBar
            {
                Minimum = 0,
                Maximum = slider.Steps,
                TickStyle = TickStyle.None,
                AutoSize = false,
                Width = 150,
                Height = 30,
            };
            int Pos(double v) => Math.Clamp(
                (int)Math.Round((v - slider.Min) / (slider.Max - slider.Min) * slider.Steps), 0, slider.Steps);
            double ValueAt(int pos) => slider.Min + (double)pos / slider.Steps * (slider.Max - slider.Min);
            track.Value = Pos(slider.Default);

            var captured = slider;
            var tile = MakeTile($"{slider.Name}  {slider.Default.ToString(slider.Format)}", track, out var title);
            track.ValueChanged += (_, _) =>
            {
                double v = ValueAt(track.Value);
                title.Text = $"{captured.Name}  {v.ToString(captured.Format)}";
                captured.OnChanged(v);
            };
            bar.Controls.Add(tile);
        }

        Controls.Add(bar);
        bar.BringToFront();
        _optionsBar = bar;
    }

    private static Panel MakeTile(string title, Control content, out Label titleLabel)
    {
        var tile = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(4, 0, 8, 0),
        };
        var label = new Label
        {
            Text = title,
            ForeColor = Color.Gainsboro,
            AutoSize = true,
            Margin = new Padding(1, 2, 1, 1),
        };
        tile.Controls.Add(label);
        tile.Controls.Add(content);
        titleLabel = label;
        return tile;
    }

    private void OnFrameRendered(Kallista.Canvas.FrameInfo frame)
    {
        _fpsAccumulator += frame.DeltaSeconds;
        _fpsFrames++;
        if (_fpsAccumulator >= 0.5)
        {
            _displayFps = _fpsFrames / _fpsAccumulator;
            _fpsAccumulator = 0;
            _fpsFrames = 0;
            UpdateTitle();
        }
    }

    private void UpdateTitle()
    {
        string status = _host.Paused ? "  [paused]" : string.Empty;
        Text = $"{_baseTitle}  —  {_displayFps:0} fps{status}";
    }

    private void OnScreenshotSaved(string path)
    {
        Text = $"{_baseTitle}  —  saved {Path.GetFileName(path)}";
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Escape:
                if (_isFullscreen)
                    ToggleFullscreen();
                else
                    Close();
                e.Handled = true;
                break;

            case Keys.Space:
                _host.Paused = !_host.Paused;
                UpdateTitle();
                e.Handled = true;
                break;

            case Keys.S:
                SaveScreenshot();
                e.Handled = true;
                break;

            case Keys.C:
                CycleFirstOption();
                e.Handled = true;
                break;

            case Keys.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
        }
    }

    private void CycleFirstOption()
    {
        if (_firstCombo is not { Items.Count: > 0 } combo)
            return;
        combo.SelectedIndex = (combo.SelectedIndex + 1) % combo.Items.Count;
    }

    private void SaveScreenshot()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Kallista");
        string safeTitle = string.Concat(_baseTitle.Split(Path.GetInvalidFileNameChars()));
        string file = $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        _host.RequestScreenshot(Path.Combine(folder, file));
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _windowedBorder = FormBorderStyle;
            _windowedState = WindowState;
            if (_optionsBar is not null)
                _optionsBar.Visible = false;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            WindowState = FormWindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            FormBorderStyle = _windowedBorder;
            WindowState = _windowedState;
            if (_optionsBar is not null)
                _optionsBar.Visible = true;
            _isFullscreen = false;
        }
    }
}
