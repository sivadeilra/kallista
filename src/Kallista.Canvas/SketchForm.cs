namespace Kallista.Canvas;

/// <summary>
/// A ready-to-run window that displays a single <see cref="ISketch"/> full-bleed,
/// with a small set of keyboard controls:
/// <list type="bullet">
///   <item><description><c>Space</c> — pause / resume</description></item>
///   <item><description><c>S</c> — save a PNG screenshot</description></item>
///   <item><description><c>F11</c> — toggle fullscreen</description></item>
///   <item><description><c>Esc</c> — exit</description></item>
/// </list>
/// </summary>
public sealed class SketchForm : Form
{
    private readonly SketchHost _host;
    private readonly string _baseTitle;
    private FormBorderStyle _windowedBorder;
    private FormWindowState _windowedState;
    private bool _isFullscreen;
    private double _fpsAccumulator;
    private int _fpsFrames;
    private double _displayFps;

    public SketchForm(ISketch sketch)
    {
        ArgumentNullException.ThrowIfNull(sketch);

        _baseTitle = sketch.Title;
        Text = _baseTitle;
        Width = 1280;
        Height = 800;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = System.Drawing.Color.Black;
        KeyPreview = true;
        DoubleBuffered = true;

        _host = new SketchHost
        {
            Dock = DockStyle.Fill,
            Sketch = sketch,
        };
        _host.FrameRendered += OnFrameRendered;
        _host.ScreenshotSaved += OnScreenshotSaved;
        Controls.Add(_host);
    }

    private void OnFrameRendered(FrameInfo frame)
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

            case Keys.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
        }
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
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal; // required to switch to Maximized borderless
            WindowState = FormWindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            FormBorderStyle = _windowedBorder;
            WindowState = _windowedState;
            _isFullscreen = false;
        }
    }
}
