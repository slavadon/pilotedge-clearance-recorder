using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PilotEdgeClearanceRecorder
{
    public sealed class MainForm : Form
    {
        private const string StartupRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValueName = "PilotEdgeClearanceRecorder";

        private readonly AppSettings _settings;
        private readonly ClearanceRecorderEngine _engine;
        private readonly ProcessAudioCapture _capture;
        private readonly AudioPlaybackService _playback;
        private readonly SimConnectBridge _simConnect;
        private readonly InputTriggers _triggers;
        private readonly Action<AppSettings> _onSaveSettings;
        private readonly Action _onPlay;
        private readonly Action _onPrev;
        private readonly Action _onStop;
        private readonly Action _onSelfTest;
        private readonly Func<string> _getLastEvent;

        private bool _allowRealClose;
        private readonly System.Windows.Forms.Timer _refreshTimer;

        private Label _lblAudioStatus;
        private Label _lblSimStatus;
        private Label _lblBufferStatus;
        private Label _lblLastEvent;
        private Panel _levelMeterPanel;
        private ListView _blocksList;
        private Button _btnPlay;
        private Button _btnPrev;
        private Button _btnStop;
        private Button _btnClear;
        private Button _btnTest;
        private int _lastRenderedBlockCount = -1;
        private int _lastRenderedPlayingSeq = -2;
        private int _lastRenderedLatestSeq = -1;

        private TextBox _txtProcessName;
        private ComboBox _cmbOutputDevice;
        private TrackBar _trkVolume;
        private Label _lblVolumeVal;
        private NumericUpDown _numMaxBufferSec;
        private NumericUpDown _numSquelchDb;
        private NumericUpDown _numHangMs;
        private ComboBox _cmbStepBackMode;
        private CheckBox _chkSuppressRx;
        private CheckBox _chkEnableSimConnect;
        private TextBox _txtPlayInputEvents;
        private CheckBox _chkEnableHotkey;
        private CheckBox _chkHkCtrl;
        private CheckBox _chkHkAlt;
        private CheckBox _chkHkShift;
        private ComboBox _cmbHkKey;
        private CheckBox _chkEnableJoy;
        private NumericUpDown _numJoyId;
        private NumericUpDown _numJoyBtn;
        private Button _btnDetectJoy;
        private CheckBox _chkEnableHttp;
        private NumericUpDown _numHttpPort;
        private CheckBox _chkStartMinimized;
        private CheckBox _chkStartWithWindows;
        private List<AudioEndpointInfo> _endpoints = new List<AudioEndpointInfo>();

        public MainForm(
            AppSettings settings,
            ClearanceRecorderEngine engine,
            ProcessAudioCapture capture,
            AudioPlaybackService playback,
            SimConnectBridge simConnect,
            InputTriggers triggers,
            Action<AppSettings> onSaveSettings,
            Action onPlay,
            Action onPrev,
            Action onStop,
            Action onSelfTest,
            Func<string> getLastEvent)
        {
            _settings = settings;
            _engine = engine;
            _capture = capture;
            _playback = playback;
            _simConnect = simConnect;
            _triggers = triggers;
            _onSaveSettings = onSaveSettings;
            _onPlay = onPlay;
            _onPrev = onPrev;
            _onStop = onStop;
            _onSelfTest = onSelfTest;
            _getLastEvent = getLastEvent;

            Text = "PilotEdge Clearance Recorder (GMA 1347)";
            Size = new Size(640, 560);
            MinimumSize = new Size(580, 500);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);

            BuildLayout();
            PopulateSettingsUi();

            _refreshTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _refreshTimer.Tick += (s, e) => RefreshMonitorUi();
            _refreshTimer.Start();
            RefreshMonitorUi();
        }

        public void ForceClose()
        {
            _allowRealClose = true;
            _refreshTimer.Stop();
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _refreshTimer.Stop();
            base.OnFormClosing(e);
        }

        private void BuildLayout()
        {
            var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(10, 5) };

            var tabMonitor = new TabPage("Clearance Recorder");
            var tabSettings = new TabPage("Settings & Triggers");
            var tabHardware = new TabPage("MSFS / RealSimGear Setup");

            BuildMonitorTab(tabMonitor);
            BuildSettingsTab(tabSettings);
            BuildHardwareTab(tabHardware);

            tabs.TabPages.Add(tabMonitor);
            tabs.TabPages.Add(tabSettings);
            tabs.TabPages.Add(tabHardware);
            Controls.Add(tabs);
        }

        private void BuildMonitorTab(TabPage page)
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(12)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var statusBox = new GroupBox { Text = "Live Status", Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(10, 6, 10, 8) };
            var statusGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true };
            _lblAudioStatus = new Label { AutoSize = true, Text = "Audio: ..." };
            _lblSimStatus = new Label { AutoSize = true, Text = "MSFS: ...", Margin = new Padding(0, 3, 0, 0) };
            _lblBufferStatus = new Label { AutoSize = true, Text = "Buffer: 0:00 / 2:30 (0 memory blocks)", Margin = new Padding(0, 3, 0, 0) };
            _lblLastEvent = new Label { AutoSize = true, ForeColor = Color.DimGray, Text = "Ready", Margin = new Padding(0, 3, 0, 0) };
            statusGrid.Controls.Add(_lblAudioStatus);
            statusGrid.Controls.Add(_lblSimStatus);
            statusGrid.Controls.Add(_lblBufferStatus);
            statusGrid.Controls.Add(_lblLastEvent);
            statusBox.Controls.Add(statusGrid);
            root.Controls.Add(statusBox, 0, 0);

            var lblMeter = new Label
            {
                Text = "PilotEdge Audio Level (yellow line = squelch threshold):",
                AutoSize = true,
                Margin = new Padding(2, 8, 2, 2)
            };
            root.Controls.Add(lblMeter, 0, 1);

            _levelMeterPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(24, 28, 36)
            };
            _levelMeterPanel.Paint += PaintLevelMeter;
            root.Controls.Add(_levelMeterPanel, 0, 2);

            _blocksList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                MultiSelect = false,
                Margin = new Padding(0, 8, 0, 8)
            };
            _blocksList.Columns.Add("#", 45);
            _blocksList.Columns.Add("Recorded (Local)", 140);
            _blocksList.Columns.Add("Duration", 85);
            _blocksList.Columns.Add("Status", 280);
            _blocksList.DoubleClick += (s, e) =>
            {
                if (_blocksList.SelectedItems.Count > 0 && _blocksList.SelectedItems[0].Tag is int)
                {
                    _engine.PlayBlockBySequenceId((int)_blocksList.SelectedItems[0].Tag);
                }
            };
            root.Controls.Add(_blocksList, 0, 3);

            var btnBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight
            };
            _btnPlay = new Button { Text = "PLAY Latest", Width = 105, Height = 32 };
            _btnPrev = new Button { Text = "Previous Block", Width = 110, Height = 32 };
            _btnStop = new Button { Text = "STOP (MKR)", Width = 100, Height = 32 };
            _btnClear = new Button { Text = "Clear Buffer", Width = 95, Height = 32 };
            _btnTest = new Button { Text = "Add Test Clip", Width = 105, Height = 32 };

            _btnPlay.Click += (s, e) => _onPlay();
            _btnPrev.Click += (s, e) => _onPrev();
            _btnStop.Click += (s, e) => _onStop();
            _btnClear.Click += (s, e) => _engine.ClearAllBlocks();
            _btnTest.Click += (s, e) => _onSelfTest();

            btnBar.Controls.AddRange(new Control[] { _btnPlay, _btnPrev, _btnStop, _btnClear, _btnTest });
            root.Controls.Add(btnBar, 0, 4);

            page.Controls.Add(root);
        }

        private static void AddSettingRow(TableLayoutPanel grid, ref int row, string label, Control ctrl)
        {
            var lbl = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };
            ctrl.Margin = new Padding(0, 3, 0, 3);
            grid.Controls.Add(lbl, 0, row);
            grid.Controls.Add(ctrl, 1, row);
            row++;
        }

        private void BuildSettingsTab(TabPage page)
        {
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12) };
            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            int row = 0;

            _txtProcessName = new TextBox { Dock = DockStyle.Fill };
            AddSettingRow(grid, ref row, "Target Process Name:", _txtProcessName);

            _cmbOutputDevice = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
            AddSettingRow(grid, ref row, "Replay Output Device:", _cmbOutputDevice);

            var volPanel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            _trkVolume = new TrackBar { Minimum = 10, Maximum = 200, TickFrequency = 25, Width = 220, Value = 100 };
            _lblVolumeVal = new Label { AutoSize = true, Text = "100%", Margin = new Padding(6, 6, 0, 0) };
            _trkVolume.Scroll += (s, e) => _lblVolumeVal.Text = _trkVolume.Value + "%";
            volPanel.Controls.Add(_trkVolume);
            volPanel.Controls.Add(_lblVolumeVal);
            AddSettingRow(grid, ref row, "Replay Volume:", volPanel);

            _numMaxBufferSec = new NumericUpDown { Minimum = 15, Maximum = 600, Increment = 15, Width = 90 };
            AddSettingRow(grid, ref row, "Ring Buffer Duration (sec):", _numMaxBufferSec);

            _numSquelchDb = new NumericUpDown { Minimum = -70, Maximum = -10, DecimalPlaces = 0, Width = 90 };
            AddSettingRow(grid, ref row, "Squelch Threshold (dBFS):", _numSquelchDb);

            _numHangMs = new NumericUpDown { Minimum = 200, Maximum = 3000, Increment = 50, Width = 90 };
            AddSettingRow(grid, ref row, "Silence Hang Time (ms):", _numHangMs);

            _cmbStepBackMode = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
            _cmbStepBackMode.Items.Add("Authentic GMA 1347 (1x=Stop, 2x within 0.5s=Previous)");
            _cmbStepBackMode.Items.Add("Single-Press Step Back (Press during play=Previous)");
            AddSettingRow(grid, ref row, "PLAY Button Behavior:", _cmbStepBackMode);

            _chkSuppressRx = new CheckBox { Text = "Immediately suppress replay on incoming live ATC", AutoSize = true };
            AddSettingRow(grid, ref row, "Live RX Suppression:", _chkSuppressRx);

            _chkEnableSimConnect = new CheckBox { Text = "Hook MSFS 2020/2024 cockpit PLAY & MKR/MUTE via SimConnect", AutoSize = true };
            AddSettingRow(grid, ref row, "MSFS Integration:", _chkEnableSimConnect);

            _txtPlayInputEvents = new TextBox { Dock = DockStyle.Fill };
            AddSettingRow(grid, ref row, "MSFS PLAY Input Events:", _txtPlayInputEvents);

            var hkPanel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            _chkEnableHotkey = new CheckBox { Text = "Enable", AutoSize = true, Margin = new Padding(0, 4, 8, 0) };
            _chkHkCtrl = new CheckBox { Text = "Ctrl", AutoSize = true, Margin = new Padding(0, 4, 4, 0) };
            _chkHkAlt = new CheckBox { Text = "Alt", AutoSize = true, Margin = new Padding(0, 4, 4, 0) };
            _chkHkShift = new CheckBox { Text = "Shift", AutoSize = true, Margin = new Padding(0, 4, 6, 0) };
            _cmbHkKey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 85 };
            Keys[] presetKeys = new[] { Keys.P, Keys.R, Keys.B, Keys.M, Keys.F1, Keys.F2, Keys.F3, Keys.F4, Keys.F5, Keys.F6, Keys.F7, Keys.F8, Keys.F9, Keys.F10, Keys.F11, Keys.F12, Keys.Pause, Keys.Scroll };
            for (int i = 0; i < presetKeys.Length; i++) _cmbHkKey.Items.Add(presetKeys[i]);
            hkPanel.Controls.AddRange(new Control[] { _chkEnableHotkey, _chkHkCtrl, _chkHkAlt, _chkHkShift, _cmbHkKey });
            AddSettingRow(grid, ref row, "Global PLAY Hotkey:", hkPanel);

            var joyPanel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            _chkEnableJoy = new CheckBox { Text = "Enable  Joy#", AutoSize = true, Margin = new Padding(0, 4, 2, 0) };
            _numJoyId = new NumericUpDown { Minimum = 1, Maximum = 16, Width = 48 };
            var lblBtn = new Label { Text = "Btn#", AutoSize = true, Margin = new Padding(4, 5, 2, 0) };
            _numJoyBtn = new NumericUpDown { Minimum = 1, Maximum = 32, Width = 48 };
            _btnDetectJoy = new Button { Text = "Detect...", Width = 72, Height = 24 };
            _btnDetectJoy.Click += DetectJoystickButtonClick;
            joyPanel.Controls.AddRange(new Control[] { _chkEnableJoy, _numJoyId, lblBtn, _numJoyBtn, _btnDetectJoy });
            AddSettingRow(grid, ref row, "Joystick / Yoke Trigger:", joyPanel);

            var httpPanel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            _chkEnableHttp = new CheckBox { Text = "Enable on 127.0.0.1:", AutoSize = true, Margin = new Padding(0, 4, 4, 0) };
            _numHttpPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Width = 75 };
            httpPanel.Controls.AddRange(new Control[] { _chkEnableHttp, _numHttpPort });
            AddSettingRow(grid, ref row, "Local HTTP Trigger API:", httpPanel);

            _chkStartMinimized = new CheckBox { Text = "Start minimized to system tray", AutoSize = true };
            AddSettingRow(grid, ref row, "Startup Mode:", _chkStartMinimized);

            _chkStartWithWindows = new CheckBox { Text = "Launch automatically when Windows starts", AutoSize = true };
            AddSettingRow(grid, ref row, "Windows Startup:", _chkStartWithWindows);

            var btnSave = new Button { Text = "Save & Apply Settings", Width = 170, Height = 32, Margin = new Padding(0, 12, 0, 6) };
            btnSave.Click += SaveSettingsClick;
            AddSettingRow(grid, ref row, "", btnSave);

            scroll.Controls.Add(grid);
            page.Controls.Add(scroll);
        }

        private void BuildHardwareTab(TabPage page)
        {
            var txt = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9f),
                BackColor = SystemColors.Window,
                Text =
@"MSFS 2020 & MSFS 2024 VIRTUAL COCKPIT PLAY BUTTON
-------------------------------------------------
Works automatically on stock G1000 aircraft (C172, Baron G58, G36, C208B, DA40NG, DA62, SR22, etc.) with ZERO Community mod required!
- Click PLAY on the GMA 1347 audio panel -> replays last ATC transmission.
- Single-click PLAY during playback -> stops playback.
- Double-click PLAY within 0.5 s -> steps backward to previous memory block.
- Click MKR/MUTE during playback -> stops playback immediately.

REALSIMGEAR GMA-ADDON / GMA 350 HARDWARE PANEL
----------------------------------------------
1. Open your user override file:
   %LOCALAPPDATA%\RealSimGear MSFS Device Interface\CommandMapping.ini
2. Copy the [RealSimGear-GMA-Addon#5] (or [RealSimGear-GMA350#5]) section from:
   C:\Program Files\RealSimGear MSFS Device Interface\Device Interface\CommandMapping.ini
   (Note: RealSimGear replaces the entire section when overridden, so keep the other buttons!)
3. Replace '; BTN_PLAY-=UNAVAILABLE' with:
   BTN_PLAY-=[((>B:AS1000_MID_Play_Push))]
   (For GMA 350: BTN_PLAY=[((>B:AS1000_MID_Play_Push))])
4. Restart RealSimGear Device Interface. Pressing physical PLAY now triggers the clearance recorder!

STREAM DECK / SPAD.NEXT / AXIS & OHS / MOBIFLIGHT
-------------------------------------------------
- Trigger MSFS Input Event: (>B:AS1000_MID_Play_Push)
- OR send a local HTTP GET/POST request (works in ANY aircraft or simulator):
    http://127.0.0.1:8742/play
    http://127.0.0.1:8742/prev
    http://127.0.0.1:8742/stop
    http://127.0.0.1:8742/status

STEAM / X-PLANE / NON-G1000 AIRCRAFT
------------------------------------
Configure a Global Hotkey (default Ctrl+Alt+P) or Joystick/Yoke Button in the Settings tab.
"
            };
            page.Controls.Add(txt);
        }

        private void PopulateSettingsUi()
        {
            _txtProcessName.Text = _settings.TargetProcessName;

            _endpoints = WasapiInterop.EnumerateRenderEndpoints();
            _cmbOutputDevice.Items.Clear();
            string peAutoId = AppSettings.TryReadPilotEdgePlaybackDeviceId();
            string peAutoLabel = "Auto (PilotEdge Config.xml -> Windows Default)";
            if (!string.IsNullOrEmpty(peAutoId))
            {
                var match = _endpoints.FirstOrDefault(e => string.Equals(e.Id, peAutoId, StringComparison.OrdinalIgnoreCase));
                if (match != null) peAutoLabel = "Auto (PilotEdge: " + match.Name + ")";
            }
            _cmbOutputDevice.Items.Add(new AudioEndpointInfo { Id = "", Name = peAutoLabel });
            int selIdx = 0;
            for (int i = 0; i < _endpoints.Count; i++)
            {
                _cmbOutputDevice.Items.Add(_endpoints[i]);
                if (string.Equals(_endpoints[i].Id, _settings.OutputDeviceId, StringComparison.OrdinalIgnoreCase))
                    selIdx = i + 1;
            }
            _cmbOutputDevice.SelectedIndex = selIdx;

            int volPct = Math.Max(10, Math.Min(200, (int)Math.Round(_settings.PlaybackVolume * 100)));
            _trkVolume.Value = volPct;
            _lblVolumeVal.Text = volPct + "%";

            _numMaxBufferSec.Value = (decimal)Math.Max(15, Math.Min(600, _settings.MaxBufferSeconds));
            _numSquelchDb.Value = (decimal)Math.Max(-70, Math.Min(-10, _settings.SquelchThresholdDb));
            _numHangMs.Value = Math.Max(200, Math.Min(3000, _settings.SilenceHangMs));
            _cmbStepBackMode.SelectedIndex = _settings.StepBackMode == StepBackBehavior.SinglePressStepBack ? 1 : 0;
            _chkSuppressRx.Checked = _settings.SuppressOnLiveRx;

            _chkEnableSimConnect.Checked = _settings.EnableSimConnect;
            _txtPlayInputEvents.Text = string.Join(", ", _settings.SimConnectPlayInputEvents ?? new List<string>());

            _chkEnableHotkey.Checked = _settings.EnableGlobalHotkey;
            _chkHkCtrl.Checked = (_settings.PlayHotkeyModifiers & 0x0002) != 0;
            _chkHkAlt.Checked = (_settings.PlayHotkeyModifiers & 0x0001) != 0;
            _chkHkShift.Checked = (_settings.PlayHotkeyModifiers & 0x0004) != 0;
            Keys savedKey = (Keys)_settings.PlayHotkeyVirtualKey;
            if (!_cmbHkKey.Items.Contains(savedKey)) _cmbHkKey.Items.Add(savedKey);
            _cmbHkKey.SelectedItem = savedKey;

            _chkEnableJoy.Checked = _settings.EnableJoystickTrigger;
            _numJoyId.Value = Math.Max(1, Math.Min(16, _settings.JoystickId + 1));
            _numJoyBtn.Value = Math.Max(1, Math.Min(32, _settings.JoystickButtonIndex + 1));

            _chkEnableHttp.Checked = _settings.EnableLocalHttpApi;
            _numHttpPort.Value = Math.Max(1024, Math.Min(65535, _settings.LocalHttpPort));
            _chkStartMinimized.Checked = _settings.StartMinimized;
            _chkStartWithWindows.Checked = IsStartupEnabled();
        }

        private void SaveSettingsClick(object sender, EventArgs e)
        {
            _settings.TargetProcessName = _txtProcessName.Text.Trim();
            var ep = _cmbOutputDevice.SelectedItem as AudioEndpointInfo;
            if (ep != null) _settings.OutputDeviceId = ep.Id ?? "";
            _settings.PlaybackVolume = _trkVolume.Value / 100.0f;
            _settings.MaxBufferSeconds = (double)_numMaxBufferSec.Value;
            _settings.SquelchThresholdDb = (double)_numSquelchDb.Value;
            _settings.SilenceHangMs = (int)_numHangMs.Value;
            _settings.StepBackMode = _cmbStepBackMode.SelectedIndex == 1
                ? StepBackBehavior.SinglePressStepBack
                : StepBackBehavior.AuthenticDoublePress;
            _settings.SuppressOnLiveRx = _chkSuppressRx.Checked;

            _settings.EnableSimConnect = _chkEnableSimConnect.Checked;
            _settings.SimConnectPlayInputEvents = _txtPlayInputEvents.Text
                .Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            _settings.EnableGlobalHotkey = _chkEnableHotkey.Checked;
            int mods = 0;
            if (_chkHkCtrl.Checked) mods |= 0x0002;
            if (_chkHkAlt.Checked) mods |= 0x0001;
            if (_chkHkShift.Checked) mods |= 0x0004;
            _settings.PlayHotkeyModifiers = mods;
            if (_cmbHkKey.SelectedItem is Keys) _settings.PlayHotkeyVirtualKey = (int)(Keys)_cmbHkKey.SelectedItem;

            _settings.EnableJoystickTrigger = _chkEnableJoy.Checked;
            _settings.JoystickId = (int)_numJoyId.Value - 1;
            _settings.JoystickButtonIndex = (int)_numJoyBtn.Value - 1;

            _settings.EnableLocalHttpApi = _chkEnableHttp.Checked;
            _settings.LocalHttpPort = (int)_numHttpPort.Value;
            _settings.StartMinimized = _chkStartMinimized.Checked;

            SetStartupEnabled(_chkStartWithWindows.Checked);
            _onSaveSettings(_settings);

            MessageBox.Show(this, "Settings saved and applied.", "PilotEdge Clearance Recorder", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void DetectJoystickButtonClick(object sender, EventArgs e)
        {
            _btnDetectJoy.Enabled = false;
            _btnDetectJoy.Text = "Press...";
            var sw = Stopwatch.StartNew();
            var timer = new System.Windows.Forms.Timer { Interval = 40 };
            timer.Tick += (s, args) =>
            {
                var found = InputTriggers.DetectPressedJoystickButton();
                if (found != null)
                {
                    timer.Stop();
                    timer.Dispose();
                    _chkEnableJoy.Checked = true;
                    _numJoyId.Value = found.Item1 + 1;
                    _numJoyBtn.Value = found.Item2 + 1;
                    _btnDetectJoy.Text = "Detect...";
                    _btnDetectJoy.Enabled = true;
                }
                else if (sw.ElapsedMilliseconds > 5000)
                {
                    timer.Stop();
                    timer.Dispose();
                    _btnDetectJoy.Text = "Detect...";
                    _btnDetectJoy.Enabled = true;
                }
            };
            timer.Start();
        }

        private void RefreshMonitorUi()
        {
            if (!Visible) return;

            _lblAudioStatus.Text = "Audio Capture: " + _capture.StatusMessage;
            _lblAudioStatus.ForeColor = _capture.IsAttached ? Color.FromArgb(16, 124, 16) : Color.FromArgb(160, 90, 0);

            _lblSimStatus.Text = _simConnect.StatusMessage + "   |   Hotkey: " + _triggers.HotkeyStatus;
            _lblSimStatus.ForeColor = _simConnect.IsConnected ? Color.FromArgb(16, 124, 16) : Color.DimGray;

            int count = _engine.BlockCount;
            double stored = _engine.TotalStoredSeconds;
            double maxSec = _engine.MaxBufferSeconds;
            string modeTag = _engine.IsPlaying ? " [PLAYING]" : _engine.IsRecording ? " [RECORDING]" : "";
            _lblBufferStatus.Text = string.Format(
                "Buffer: {0} / {1} ({2} memory blocks){3}",
                TrayAppContext.FormatTime(stored),
                TrayAppContext.FormatTime(maxSec),
                count,
                modeTag);

            _lblLastEvent.Text = "Last event: " + (_getLastEvent != null ? _getLastEvent() : "Ready");

            _btnPlay.Enabled = count > 0;
            _btnPrev.Enabled = count > 1;
            _btnStop.Enabled = _engine.IsPlaying;
            _btnClear.Enabled = count > 0;

            _levelMeterPanel.Invalidate();

            var blocks = _engine.GetBlocksSnapshot();
            int playingSeq = _engine.PlayingBlockSequenceId;
            int latestSeq = blocks.Count > 0 ? blocks[blocks.Count - 1].SequenceId : -1;

            if (blocks.Count != _lastRenderedBlockCount || playingSeq != _lastRenderedPlayingSeq || latestSeq != _lastRenderedLatestSeq)
            {
                _lastRenderedBlockCount = blocks.Count;
                _lastRenderedPlayingSeq = playingSeq;
                _lastRenderedLatestSeq = latestSeq;

                _blocksList.BeginUpdate();
                _blocksList.Items.Clear();
                for (int i = blocks.Count - 1; i >= 0; i--)
                {
                    var b = blocks[i];
                    int offset = (blocks.Count - 1) - i;
                    string status = b.SequenceId == playingSeq
                        ? ">> PLAYING NOW <<"
                        : offset == 0 ? "Latest (double-click to replay)" : "-" + offset + " back";

                    var item = new ListViewItem(b.SequenceId.ToString());
                    item.SubItems.Add(b.RecordedAtUtc.ToLocalTime().ToString("HH:mm:ss"));
                    item.SubItems.Add(string.Format(CultureInfo.InvariantCulture, "{0:F1} s", b.DurationSeconds));
                    item.SubItems.Add(status);
                    item.Tag = b.SequenceId;
                    if (b.SequenceId == playingSeq)
                    {
                        item.BackColor = Color.FromArgb(220, 252, 231);
                        item.Font = new Font(_blocksList.Font, FontStyle.Bold);
                    }
                    _blocksList.Items.Add(item);
                }
                _blocksList.EndUpdate();
            }
        }

        private void PaintLevelMeter(object sender, PaintEventArgs e)
        {
            var rect = _levelMeterPanel.ClientRectangle;
            if (rect.Width <= 0 || rect.Height <= 0) return;

            double db = _engine.CurrentLevelDb;
            double norm = Math.Max(0.0, Math.Min(1.0, (db + 72.0) / 72.0));
            int fillW = (int)(rect.Width * norm);

            Color barColor = _engine.IsRecording
                ? Color.FromArgb(220, 53, 69)
                : Color.FromArgb(56, 189, 248);

            if (fillW > 0)
            {
                using (var br = new SolidBrush(barColor))
                    e.Graphics.FillRectangle(br, 0, 0, fillW, rect.Height);
            }

            double sqNorm = Math.Max(0.0, Math.Min(1.0, (_settings.SquelchThresholdDb + 72.0) / 72.0));
            int sqX = (int)(rect.Width * sqNorm);
            using (var pen = new Pen(Color.Gold, 2f))
                e.Graphics.DrawLine(pen, sqX, 0, sqX, rect.Height);

            string text = string.Format(CultureInfo.InvariantCulture, "{0:F1} dBFS  (squelch {1:F0} dBFS)", db, _settings.SquelchThresholdDb);
            using (var br = new SolidBrush(Color.White))
                e.Graphics.DrawString(text, Font, br, 8, (rect.Height - Font.Height) / 2f);
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(StartupRegPath, false))
                {
                    return key != null && key.GetValue(StartupValueName) != null;
                }
            }
            catch { return false; }
        }

        private static void SetStartupEnabled(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(StartupRegPath, true))
                {
                    if (key == null) return;
                    if (enable)
                        key.SetValue(StartupValueName, "\"" + Application.ExecutablePath + "\"");
                    else
                        key.DeleteValue(StartupValueName, false);
                }
            }
            catch { }
        }
    }
}
