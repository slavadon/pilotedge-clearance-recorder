using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PilotEdgeClearanceRecorder
{
    public sealed class TrayAppContext : ApplicationContext
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly AppSettings _settings;
        private readonly ClearanceRecorderEngine _engine;
        private readonly ProcessAudioCapture _capture;
        private readonly AudioPlaybackService _playback;
        private readonly SimConnectBridge _simConnect;
        private readonly InputTriggers _triggers;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusHeaderItem;
        private readonly ToolStripMenuItem _playItem;
        private readonly ToolStripMenuItem _prevItem;
        private readonly ToolStripMenuItem _stopItem;
        private readonly ToolStripMenuItem _clearItem;
        private readonly System.Windows.Forms.Timer _uiRefreshTimer;

        private MainForm _mainForm;
        private string _lastTriggerLog = "Ready";
        private Icon _iconIdle;
        private Icon _iconAttached;
        private Icon _iconRecording;
        private Icon _iconPlaying;

        public TrayAppContext(bool startVisible)
        {
            _settings = AppSettings.Load();
            _engine = new ClearanceRecorderEngine(ProcessAudioCapture.CaptureSampleRate, _settings);
            _playback = new AudioPlaybackService();
            _playback.ApplySettings(_settings);

            _capture = new ProcessAudioCapture(_engine, _settings.TargetProcessName);
            _simConnect = new SimConnectBridge(_settings);
            _triggers = new InputTriggers(BuildStatusJson);

            _engine.PlayBlockRequested += (s, e) =>
            {
                _lastTriggerLog = string.Format(
                    CultureInfo.InvariantCulture,
                    "Playing block #{0} ({1:F1}s) [{2}/{3}]",
                    e.Block.SequenceId,
                    e.Block.DurationSeconds,
                    e.BlockIndexFromLatest + 1,
                    e.TotalBlocks);
                _playback.Play(e.Block);
            };
            _engine.StopPlaybackRequested += (s, reason) =>
            {
                _playback.StopImmediate();
                if (reason == StopReason.LiveRxSuppression)
                    _lastTriggerLog = "Playback suppressed by incoming live ATC";
                else if (reason == StopReason.StepBack)
                    _lastTriggerLog = "Stepping back to previous block...";
                else
                    _lastTriggerLog = "Playback stopped";
            };
            _playback.PlaybackCompleted += (s, seqId) =>
            {
                _engine.NotifyPlaybackCompleted(seqId);
            };

            _simConnect.PlayTriggered += (s, src) => TriggerPlay(src);
            _simConnect.StopTriggered += (s, src) => TriggerStop(src);
            _triggers.PlayTriggered += (s, src) => TriggerPlay(src);
            _triggers.StepBackTriggered += (s, src) =>
            {
                _lastTriggerLog = "Step back (" + src + ")";
                _engine.OnStepBackPressed();
            };
            _triggers.StopTriggered += (s, src) => TriggerStop(src);
            _triggers.ClearTriggered += (s, src) =>
            {
                _lastTriggerLog = "Cleared (" + src + ")";
                _engine.ClearAllBlocks();
            };

            _iconIdle = CreateTrayIcon(Color.FromArgb(110, 118, 129), false);
            _iconAttached = CreateTrayIcon(Color.FromArgb(37, 130, 224), false);
            _iconRecording = CreateTrayIcon(Color.FromArgb(220, 53, 69), false);
            _iconPlaying = CreateTrayIcon(Color.FromArgb(34, 197, 94), true);

            var menu = new ContextMenuStrip();
            _statusHeaderItem = new ToolStripMenuItem("Initializing...") { Enabled = false };
            _playItem = new ToolStripMenuItem("Play Latest", null, (s, e) => TriggerPlay("Tray Menu"));
            _prevItem = new ToolStripMenuItem("Play Previous Block", null, (s, e) =>
            {
                _lastTriggerLog = "Step back (Tray Menu)";
                _engine.OnStepBackPressed();
            });
            _stopItem = new ToolStripMenuItem("Stop Playback", null, (s, e) => TriggerStop("Tray Menu"));
            _clearItem = new ToolStripMenuItem("Clear Recorded Buffer", null, (s, e) =>
            {
                _lastTriggerLog = "Buffer cleared";
                _engine.ClearAllBlocks();
            });
            var openItem = new ToolStripMenuItem("Open Monitor & Settings...", null, (s, e) => ShowMainForm());
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            var exitItem = new ToolStripMenuItem("Exit", null, (s, e) => ExitApplication());

            menu.Items.Add(_statusHeaderItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_playItem);
            menu.Items.Add(_prevItem);
            menu.Items.Add(_stopItem);
            menu.Items.Add(_clearItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(openItem);
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _iconIdle,
                Text = "PilotEdge Clearance Recorder",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => ShowMainForm();

            _triggers.ApplySettings(_settings);
            _capture.Start();
            _simConnect.Start();

            _uiRefreshTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _uiRefreshTimer.Tick += (s, e) => RefreshStatusIndicators();
            _uiRefreshTimer.Start();

            if (startVisible || !_settings.StartMinimized)
            {
                ShowMainForm();
            }
        }

        public void TriggerPlay(string source)
        {
            _lastTriggerLog = "PLAY pressed (" + source + ")";
            _engine.OnPlayPressed(_clock.ElapsedMilliseconds);
        }

        public void TriggerStop(string source)
        {
            if (_engine.IsPlaying)
            {
                _lastTriggerLog = "STOP pressed (" + source + ")";
                _engine.OnStopPressed();
            }
        }

        public void ApplyUpdatedSettings(AppSettings updated)
        {
            updated.Save();
            _engine.ApplySettings(updated);
            _playback.ApplySettings(updated);
            _capture.SetTargetProcessName(updated.TargetProcessName);
            _simConnect.ApplySettings(updated);
            _triggers.ApplySettings(updated);
            RefreshStatusIndicators();
        }

        public void InjectSelfTestBlock()
        {
            int sr = _engine.SampleRate;
            int total = (int)(sr * 2.2);
            float[] samples = new float[total];
            for (int i = 0; i < total; i++)
            {
                double t = (double)i / sr;
                double env = 1.0;
                if (t < 0.03) env = t / 0.03;
                else if (t > 2.12) env = Math.Max(0.0, (2.2 - t) / 0.08);

                double freq = (t < 0.45) ? 660.0 : (t < 0.90) ? 880.0 : (t < 1.35) ? 660.0 : 523.25;
                double mod = (Math.Abs(t - 0.45) < 0.03 || Math.Abs(t - 0.90) < 0.03 || Math.Abs(t - 1.35) < 0.03) ? 0.1 : 1.0;
                samples[i] = (float)(0.22 * env * mod * Math.Sin(2.0 * Math.PI * freq * t));
            }
            _engine.InjectSyntheticBlock(samples);
            _lastTriggerLog = "Added 2.2s test block — press PLAY to hear it";
        }

        private void ShowMainForm()
        {
            if (_mainForm == null || _mainForm.IsDisposed)
            {
                _mainForm = new MainForm(
                    _settings,
                    _engine,
                    _capture,
                    _playback,
                    _simConnect,
                    _triggers,
                    ApplyUpdatedSettings,
                    () => TriggerPlay("Window Button"),
                    () => _engine.OnStepBackPressed(),
                    () => TriggerStop("Window Button"),
                    InjectSelfTestBlock,
                    () => _lastTriggerLog);
            }

            if (!_mainForm.Visible)
                _mainForm.Show();

            if (_mainForm.WindowState == FormWindowState.Minimized)
                _mainForm.WindowState = FormWindowState.Normal;

            _mainForm.Activate();
        }

        private void RefreshStatusIndicators()
        {
            Icon desired;
            if (_engine.IsPlaying) desired = _iconPlaying;
            else if (_engine.IsRecording) desired = _iconRecording;
            else if (_capture.IsAttached) desired = _iconAttached;
            else desired = _iconIdle;

            if (_trayIcon.Icon != desired)
                _trayIcon.Icon = desired;

            int blocks = _engine.BlockCount;
            double stored = _engine.TotalStoredSeconds;
            double maxSec = _engine.MaxBufferSeconds;
            string capStr = FormatTime(stored) + " / " + FormatTime(maxSec);

            string stateText = _engine.IsPlaying
                ? "PLAYING"
                : _engine.IsRecording
                    ? "RECORDING"
                    : _capture.IsAttached ? "Monitoring" : "Waiting";

            _statusHeaderItem.Text = stateText + " | " + blocks + " blocks (" + capStr + ")";
            _playItem.Enabled = blocks > 0;
            _prevItem.Enabled = blocks > 1;
            _stopItem.Enabled = _engine.IsPlaying;
            _clearItem.Enabled = blocks > 0;

            string tip = "PE Clearance Recorder: " + stateText + " (" + blocks + " blks, " + FormatTime(stored) + ")";
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _trayIcon.Text = tip;
        }

        private string BuildStatusJson()
        {
            string safeEvent = (_lastTriggerLog ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
            return string.Format(
                CultureInfo.InvariantCulture,
                "{{\"playing\":{0},\"recording\":{1},\"processAttached\":{2},\"simConnectConnected\":{3},\"blocks\":{4},\"storedSeconds\":{5},\"maxSeconds\":{6},\"levelDb\":{7},\"lastEvent\":\"{8}\"}}",
                _engine.IsPlaying ? "true" : "false",
                _engine.IsRecording ? "true" : "false",
                _capture.IsAttached ? "true" : "false",
                _simConnect.IsConnected ? "true" : "false",
                _engine.BlockCount,
                _engine.TotalStoredSeconds.ToString("F1", CultureInfo.InvariantCulture),
                _engine.MaxBufferSeconds.ToString("F1", CultureInfo.InvariantCulture),
                _engine.CurrentLevelDb.ToString("F1", CultureInfo.InvariantCulture),
                safeEvent);
        }

        public static string FormatTime(double seconds)
        {
            int total = Math.Max(0, (int)Math.Round(seconds));
            return string.Format("{0}:{1:D2}", total / 60, total % 60);
        }

        private static Icon CreateTrayIcon(Color fillColor, bool drawPlay)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (var bg = new SolidBrush(Color.FromArgb(24, 28, 36)))
                    g.FillEllipse(bg, 1, 1, 30, 30);

                using (var pen = new Pen(fillColor, 3f))
                    g.DrawEllipse(pen, 3, 3, 26, 26);

                using (var brush = new SolidBrush(fillColor))
                {
                    if (drawPlay)
                    {
                        var pts = new[] { new PointF(12, 9), new PointF(24, 16), new PointF(12, 23) };
                        g.FillPolygon(brush, pts);
                    }
                    else
                    {
                        g.FillEllipse(brush, 10, 10, 12, 12);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void ExitApplication()
        {
            _uiRefreshTimer.Stop();
            _trayIcon.Visible = false;
            if (_mainForm != null) _mainForm.ForceClose();
            _triggers.Dispose();
            _simConnect.Dispose();
            _capture.Dispose();
            _playback.Dispose();
            _trayIcon.Dispose();
            if (_iconIdle != null) _iconIdle.Dispose();
            if (_iconAttached != null) _iconAttached.Dispose();
            if (_iconRecording != null) _iconRecording.Dispose();
            if (_iconPlaying != null) _iconPlaying.Dispose();
            ExitThread();
        }
    }
}
