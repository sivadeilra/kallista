using Kallista.Canvas;
using Kallista.Gpu;

/// <summary>
/// Single-window museum host for Kallista: seamlessly switches between the nocturnal
/// Foyer, curated thematic walks, live Direct3D 11 / Skia exhibit rooms, and a
/// toggleable right-hand Wall Placard &amp; Studio Notes drawer.
/// </summary>
internal sealed class TourGuideForm : Form
{
    private readonly IReadOnlyList<ExhibitEntry> _exhibits;
    private readonly IReadOnlyList<CuratedTour> _tours;

    private readonly FoyerControl _foyer;
    private readonly Panel _roomRoot;
    private readonly Panel _navBar;
    private readonly Panel _stagePanel;
    private readonly DocentPanel _docent;
    private ExhibitToolbarControl? _exhibitOptionsBar;

    // Top museum navigation bar controls
    private readonly Button _btnFoyer;
    private readonly Button _btnPrev;
    private readonly Button _btnNext;
    private readonly Button _btnRoomPicker;
    private readonly Label _lblTourStatus;
    private readonly Button _btnAutoWalk;
    private readonly Button _btnControls;
    private readonly Button _btnNotes;
    private readonly Panel _progressBarTrack;
    private readonly Panel _progressBarFill;

    // Active room & walk state
    private LoadedExhibit? _loaded;
    private D3D11SketchHost? _gpuHost;
    private SketchHost? _cpuHost;
    private IReadOnlyList<ExhibitEntry> _activeWalkList;
    private CuratedTour? _activeTour;
    private int _walkIndex;

    private bool _showOptionsBar = true;
    private bool _showDocent = true;
    private bool _immersionHidden;
    private bool _isFullscreen;
    private FormBorderStyle _windowedBorder;
    private FormWindowState _windowedState;

    // Auto-walk timer
    private static readonly int[] AutoIntervals = { 0, 45, 90, 180 };
    private int _autoIntervalIdx;
    private double _roomElapsedSec;
    private readonly System.Windows.Forms.Timer _walkTimer;

    public FoyerControl Foyer => _foyer;
    public Control RoomRoot => _roomRoot;
    public D3D11SketchHost? ActiveGpuHost => _gpuHost;

    public TourGuideForm()
    {
        _exhibits = ExhibitCatalog.DiscoverAll(out _);
        _tours = ExhibitCatalog.GetCuratedTours(_exhibits);
        _activeWalkList = _exhibits;

        Text = "Kallista · Gallery & Tour Guide";
        Width = 1420;
        Height = 880;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        KeyPreview = true;

        // 1. Nocturnal Foyer (initial view)
        _foyer = new FoyerControl(_exhibits, _tours) { Dock = DockStyle.Fill };
        _foyer.ExhibitSelected += ex => EnterSingleExhibit(ex);
        _foyer.TourSelected += (tour, autoSecs) => StartTour(tour, autoSecs);

        // 2. Room Container (hidden while in Foyer)
        _roomRoot = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, Visible = false };

        _stagePanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
        _docent = new DocentPanel { Dock = DockStyle.Right, Width = 376, Visible = _showDocent };
        _docent.CloseRequested += () => SetDocentVisible(false);

        _navBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 40,
            BackColor = Color.FromArgb(11, 11, 15),
        };

        _progressBarTrack = new Panel { Dock = DockStyle.Bottom, Height = 2, BackColor = Color.FromArgb(28, 28, 36) };
        _progressBarFill  = new Panel { Left = 0, Top = 0, Height = 2, Width = 0, BackColor = Color.FromArgb(214, 174, 118) };
        _progressBarTrack.Controls.Add(_progressBarFill);
        _navBar.Controls.Add(_progressBarTrack);

        _btnFoyer = MakeNavButton("← Foyer", 78);
        _btnFoyer.Click += (_, _) => ReturnToFoyer();

        _btnPrev = MakeNavButton("‹ Prev", 64);
        _btnPrev.Click += (_, _) => StepRoom(-1);

        _btnRoomPicker = MakeNavButton("1. Room  ▾", 196);
        _btnRoomPicker.Font = new Font("Segoe UI Semibold", 9.0f);
        _btnRoomPicker.TextAlign = ContentAlignment.MiddleLeft;
        _btnRoomPicker.Padding = new Padding(8, 0, 6, 0);
        _btnRoomPicker.Click += (_, _) => OpenRoomPickerMenu();

        _btnNext = MakeNavButton("Next ›", 64);
        _btnNext.Click += (_, _) => StepRoom(+1);

        _lblTourStatus = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(166, 168, 180),
            Font = new Font("Georgia", 9.5f, FontStyle.Italic),
        };

        _btnAutoWalk = MakeNavButton("Auto: Off", 92);
        _btnAutoWalk.Click += (_, _) => CycleAutoWalk();

        _btnControls = MakeNavButton("Controls", 80);
        _btnControls.Click += (_, _) => SetOptionsBarVisible(!_showOptionsBar);

        _btnNotes = MakeNavButton("Notes (I)", 84);
        _btnNotes.Click += (_, _) => SetDocentVisible(!_showDocent);

        _navBar.Controls.AddRange(new Control[]
        {
            _btnFoyer, _btnPrev, _btnRoomPicker, _btnNext, _lblTourStatus,
            _btnAutoWalk, _btnControls, _btnNotes
        });
        _navBar.Resize += (_, _) => LayoutNavBar();

        // Docking order in _roomRoot: Fill first, then Right, then Top so Top spans full width!
        _roomRoot.Controls.Add(_stagePanel);
        _roomRoot.Controls.Add(_docent);
        _roomRoot.Controls.Add(_navBar);

        Controls.Add(_roomRoot);
        Controls.Add(_foyer);

        _walkTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _walkTimer.Tick += OnWalkTimerTick;
    }

    private static Button MakeNavButton(string text, int width)
    {
        var b = new Button
        {
            Text = text,
            Width = width,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(20, 20, 27),
            ForeColor = Color.FromArgb(218, 216, 210),
            Font = new Font("Segoe UI", 8.75f),
            Cursor = Cursors.Hand,
            TabStop = false,
        };
        b.FlatAppearance.BorderColor = Color.FromArgb(44, 44, 56);
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(34, 34, 46);
        return b;
    }

    private void LayoutNavBar()
    {
        int y = 6;
        int x = 10;
        _btnFoyer.Location = new Point(x, y); x += _btnFoyer.Width + 12;
        _btnPrev.Location  = new Point(x, y); x += _btnPrev.Width + 6;
        _btnRoomPicker.Location = new Point(x, y); x += _btnRoomPicker.Width + 6;
        _btnNext.Location  = new Point(x, y); x += _btnNext.Width + 14;
        _lblTourStatus.Location = new Point(x, y + 5);

        int rx = _navBar.ClientSize.Width - 10;
        rx -= _btnNotes.Width;    _btnNotes.Location = new Point(rx, y);    rx -= 8;
        rx -= _btnControls.Width; _btnControls.Location = new Point(rx, y); rx -= 8;
        rx -= _btnAutoWalk.Width; _btnAutoWalk.Location = new Point(rx, y);

        UpdateAutoWalkProgressBar();
    }

    public void StartTour(CuratedTour tour, int autoWalkSeconds)
    {
        var map = _exhibits.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var list = tour.ExhibitIds.Where(map.ContainsKey).Select(id => map[id]).ToList();
        if (list.Count == 0) return;

        _activeTour = tour;
        _activeWalkList = list;
        SetAutoWalkSeconds(autoWalkSeconds);
        PopulateWalkCombo();
        OpenWalkIndex(0);
    }

    public void EnterSingleExhibit(ExhibitEntry entry)
    {
        _activeTour = null;
        _activeWalkList = _exhibits;
        SetAutoWalkSeconds(_foyer.SelectedAutoWalkSeconds);
        PopulateWalkCombo();
        int idx = 0;
        for (int i = 0; i < _activeWalkList.Count; i++)
        {
            if (string.Equals(_activeWalkList[i].Id, entry.Id, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        OpenWalkIndex(idx);
    }

    private void PopulateWalkCombo()
    {
        UpdateRoomPickerLabel();
    }

    private void UpdateRoomPickerLabel()
    {
        if (_activeWalkList.Count == 0)
        {
            _btnRoomPicker.Text = "Rooms  ▾";
            return;
        }
        int idx = Math.Clamp(_walkIndex, 0, _activeWalkList.Count - 1);
        _btnRoomPicker.Text = $"{idx + 1}. {_activeWalkList[idx].Title}   ▾";
    }

    private void OpenRoomPickerMenu()
    {
        if (_activeWalkList.Count == 0) return;
        var menu = DarkMenuFactory.Create();
        for (int i = 0; i < _activeWalkList.Count; i++)
        {
            int targetIdx = i;
            var item = new ToolStripMenuItem($"{i + 1}. {_activeWalkList[i].Title}")
            {
                Checked = i == _walkIndex,
                ForeColor = Color.FromArgb(234, 230, 222),
            };
            item.Click += (_, _) => OpenWalkIndex(targetIdx);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => FocusStage();
        menu.Show(_btnRoomPicker, new Point(0, _btnRoomPicker.Height + 2));
    }

    public void OpenWalkIndex(int index)
    {
        if (_activeWalkList.Count == 0) return;
        _walkIndex = ((index % _activeWalkList.Count) + _activeWalkList.Count) % _activeWalkList.Count;
        var entry = _activeWalkList[_walkIndex];

        UnloadCurrentRoom();

        _foyer.Visible = false;
        _roomRoot.Visible = true;
        _roomElapsedSec = 0;

        UpdateRoomPickerLabel();

        _lblTourStatus.Text = _activeTour is not null
            ? $"{_activeTour.Title}  ({ _walkIndex + 1 } of { _activeWalkList.Count })"
            : $"Collection  ({ _walkIndex + 1 } of { _activeWalkList.Count })";

        _docent.SetExhibit(entry);
        UpdateNavButtonHighlights();
        LayoutNavBar();

        try
        {
            _loaded = ExhibitLoader.Load(entry);
            Text = $"{_loaded.Title}  —  Tour Guide";

            _stagePanel.SuspendLayout();
            try
            {
                if (_loaded.GpuSketch is { } gpu)
                {
                    _gpuHost = new D3D11SketchHost(gpu) { Dock = DockStyle.Fill };
                    _stagePanel.Controls.Add(_gpuHost);
                }
                else if (_loaded.CpuSketch is { } cpu)
                {
                    _cpuHost = new SketchHost { Dock = DockStyle.Fill, Sketch = cpu };
                    _stagePanel.Controls.Add(_cpuHost);
                }

                if (_loaded.Configurable is { } cfg && cfg.Options.Count + cfg.Sliders.Count > 0)
                {
                    BuildExhibitOptionsBar(cfg, entry.Accent);
                }

                // In WinForms docking, higher index docks first (Top), index 0 (BringToFront) fills remaining area!
                _exhibitOptionsBar?.SendToBack();
                _gpuHost?.BringToFront();
                _cpuHost?.BringToFront();
            }
            finally
            {
                _stagePanel.ResumeLayout(performLayout: true);
            }

            _exhibitOptionsBar?.UpdateRequiredHeight();
            _stagePanel.PerformLayout();
            FocusStage();
        }
        catch (Exception ex)
        {
            var errLabel = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.FromArgb(220, 140, 120),
                BackColor = Color.Black,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 10f),
                Text = $"Unable to open room '{entry.Title}':\n{ex.Message}",
            };
            _stagePanel.Controls.Add(errLabel);
        }

        _walkTimer.Start();
    }

    private void BuildExhibitOptionsBar(IConfigurableSketch configurable, SkiaSharp.SKColor accent)
    {
        var bar = new ExhibitToolbarControl(configurable, accent)
        {
            Dock = DockStyle.Top,
            Visible = _showOptionsBar && !_immersionHidden,
        };
        bar.InteractionCompleted += FocusStage;
        _exhibitOptionsBar = bar;
        _stagePanel.Controls.Add(bar);
    }

    public void StepRoom(int delta)
    {
        if (!_roomRoot.Visible || _activeWalkList.Count == 0) return;
        OpenWalkIndex(_walkIndex + delta);
    }

    public void ReturnToFoyer()
    {
        _walkTimer.Stop();
        UnloadCurrentRoom();
        _immersionHidden = false;
        _navBar.Visible = true;
        _docent.Visible = _showDocent;
        _roomRoot.Visible = false;
        _foyer.Visible = true;
        Text = "Kallista · Gallery & Tour Guide";
        _foyer.Focus();
    }

    private void UnloadCurrentRoom()
    {
        bool hostDisposedSketch = false;
        if (_gpuHost is not null)
        {
            _stagePanel.Controls.Remove(_gpuHost);
            _gpuHost.Dispose();
            _gpuHost = null;
            hostDisposedSketch = true;
        }
        if (_cpuHost is not null)
        {
            _stagePanel.Controls.Remove(_cpuHost);
            _cpuHost.Dispose();
            _cpuHost = null;
            hostDisposedSketch = true;
        }
        if (_exhibitOptionsBar is not null)
        {
            _stagePanel.Controls.Remove(_exhibitOptionsBar);
            _exhibitOptionsBar.Dispose();
            _exhibitOptionsBar = null;
        }
        _stagePanel.Controls.Clear();

        if (_loaded is not null)
        {
            _loaded.Dispose(sketchAlreadyDisposed: hostDisposedSketch);
            _loaded = null;
        }
    }

    private void SetAutoWalkSeconds(int secs)
    {
        int idx = Array.IndexOf(AutoIntervals, secs);
        _autoIntervalIdx = idx >= 0 ? idx : 0;
        UpdateAutoWalkLabel();
    }

    private void CycleAutoWalk()
    {
        _autoIntervalIdx = (_autoIntervalIdx + 1) % AutoIntervals.Length;
        _roomElapsedSec = 0;
        UpdateAutoWalkLabel();
        FocusStage();
    }

    private void UpdateAutoWalkLabel()
    {
        int s = AutoIntervals[_autoIntervalIdx];
        _btnAutoWalk.Text = s <= 0 ? "Auto: Off" : (s >= 180 ? "Auto: 3m" : $"Auto: {s}s");
        UpdateNavButtonHighlights();
        UpdateAutoWalkProgressBar();
    }

    private void SetOptionsBarVisible(bool vis)
    {
        _showOptionsBar = vis;
        if (_exhibitOptionsBar is not null)
            _exhibitOptionsBar.Visible = _showOptionsBar && !_immersionHidden;
        UpdateNavButtonHighlights();
        FocusStage();
    }

    public void SetDocentVisible(bool vis)
    {
        _showDocent = vis;
        _docent.Visible = _showDocent && !_immersionHidden;
        UpdateNavButtonHighlights();
        FocusStage();
    }

    private void ToggleImmersion()
    {
        _immersionHidden = !_immersionHidden;
        _navBar.Visible = !_immersionHidden;
        _docent.Visible = _showDocent && !_immersionHidden;
        if (_exhibitOptionsBar is not null)
            _exhibitOptionsBar.Visible = _showOptionsBar && !_immersionHidden;
        FocusStage();
    }

    private void UpdateNavButtonHighlights()
    {
        Color activeBorder = Color.FromArgb(214, 174, 118);
        Color idleBorder = Color.FromArgb(44, 44, 56);
        _btnAutoWalk.FlatAppearance.BorderColor = AutoIntervals[_autoIntervalIdx] > 0 ? activeBorder : idleBorder;
        _btnControls.FlatAppearance.BorderColor = _showOptionsBar ? activeBorder : idleBorder;
        _btnNotes.FlatAppearance.BorderColor = _showDocent ? activeBorder : idleBorder;
    }

    private void OnWalkTimerTick(object? sender, EventArgs e)
    {
        int targetSec = AutoIntervals[_autoIntervalIdx];
        if (targetSec <= 0 || !_roomRoot.Visible)
        {
            _progressBarFill.Width = 0;
            return;
        }

        bool paused = (_gpuHost?.Paused ?? false) || (_cpuHost?.Paused ?? false);
        if (!paused)
            _roomElapsedSec += 0.1;

        UpdateAutoWalkProgressBar();
        if (_roomElapsedSec >= targetSec)
        {
            _roomElapsedSec = 0;
            StepRoom(+1);
        }
    }

    private void UpdateAutoWalkProgressBar()
    {
        int targetSec = AutoIntervals[_autoIntervalIdx];
        if (targetSec <= 0)
        {
            _progressBarFill.Width = 0;
            return;
        }
        double frac = Math.Clamp(_roomElapsedSec / targetSec, 0.0, 1.0);
        _progressBarFill.Width = (int)Math.Round(_navBar.ClientSize.Width * frac);
    }

    private void FocusStage()
    {
        if (_gpuHost is not null) _gpuHost.Focus();
        else if (_cpuHost is not null) _cpuHost.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.KeyCode == Keys.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (!_roomRoot.Visible)
        {
            if (e.KeyCode == Keys.Escape)
                Close();
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.Escape:
            case Keys.Back:
                if (_isFullscreen) ToggleFullscreen();
                else if (_immersionHidden) ToggleImmersion();
                else ReturnToFoyer();
                e.Handled = true;
                break;

            case Keys.PageDown:
            case Keys.OemCloseBrackets:
                StepRoom(+1);
                e.Handled = true;
                break;

            case Keys.PageUp:
            case Keys.OemOpenBrackets:
                StepRoom(-1);
                e.Handled = true;
                break;

            case Keys.I:
                SetDocentVisible(!_showDocent);
                e.Handled = true;
                break;

            case Keys.H:
                ToggleImmersion();
                e.Handled = true;
                break;

            case Keys.Space:
                if (_gpuHost is not null) _gpuHost.Paused = !_gpuHost.Paused;
                if (_cpuHost is not null) _cpuHost.Paused = !_cpuHost.Paused;
                e.Handled = true;
                break;

            case Keys.S:
                SaveRoomScreenshot();
                e.Handled = true;
                break;
        }
    }

    private void SaveRoomScreenshot()
    {
        string id = _loaded?.Entry.Id ?? "room";
        string path = Path.Combine(Environment.CurrentDirectory, "captures", $"{id.ToLowerInvariant()}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        _gpuHost?.RequestScreenshot(path);
        _cpuHost?.RequestScreenshot(path);
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        if (_isFullscreen)
        {
            _windowedBorder = FormBorderStyle;
            _windowedState = WindowState;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            FormBorderStyle = _windowedBorder;
            WindowState = _windowedState;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _walkTimer.Stop();
        _walkTimer.Dispose();
        UnloadCurrentRoom();
        base.OnFormClosed(e);
    }
}
