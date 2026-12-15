using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PilotEdgeClearanceRecorder
{
    public sealed class InputTriggers : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID_PLAY = 1;
        private const int HOTKEY_ID_STOP = 2;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOYINFOEX
        {
            public int dwSize;
            public int dwFlags;
            public int dwXpos;
            public int dwYpos;
            public int dwZpos;
            public int dwRpos;
            public int dwUpos;
            public int dwVpos;
            public uint dwButtons;
            public int dwButtonNumber;
            public int dwPOV;
            public int dwReserved1;
            public int dwReserved2;
        }

        private const int JOY_RETURNBUTTONS = 0x00000080;

        [DllImport("winmm.dll")]
        private static extern int joyGetPosEx(int uJoyID, ref JOYINFOEX pji);

        private sealed class HotkeyWindow : NativeWindow, IDisposable
        {
            public event Action<int> HotkeyPressed;

            public HotkeyWindow()
            {
                CreateHandle(new CreateParams());
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_HOTKEY)
                {
                    var handler = HotkeyPressed;
                    if (handler != null) handler(m.WParam.ToInt32());
                }
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (Handle != IntPtr.Zero)
                {
                    DestroyHandle();
                }
            }
        }

        private readonly HotkeyWindow _hotkeyWindow;
        private bool _playHotkeyRegistered;
        private bool _stopHotkeyRegistered;

        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);
        private Thread _joyThread;
        private volatile bool _joyEnabled;
        private volatile int _joyId;
        private volatile int _joyButtonIdx;

        private TcpListener _httpListener;
        private Thread _httpThread;
        private int _runningHttpPort = -1;
        private readonly Func<string> _statusJsonProvider;

        public event EventHandler<string> PlayTriggered;
        public event EventHandler<string> StepBackTriggered;
        public event EventHandler<string> StopTriggered;
        public event EventHandler<string> ClearTriggered;

        public string HotkeyStatus { get; private set; }
        public string HttpStatus { get; private set; }

        public InputTriggers(Func<string> statusJsonProvider)
        {
            _statusJsonProvider = statusJsonProvider;
            HotkeyStatus = "";
            HttpStatus = "Disabled";

            _hotkeyWindow = new HotkeyWindow();
            _hotkeyWindow.HotkeyPressed += id =>
            {
                if (id == HOTKEY_ID_PLAY)
                {
                    var h = PlayTriggered;
                    if (h != null) h(this, "Global Hotkey");
                }
                else if (id == HOTKEY_ID_STOP)
                {
                    var h = StopTriggered;
                    if (h != null) h(this, "Global Stop Hotkey");
                }
            };

            _joyThread = new Thread(JoystickPollLoop)
            {
                Name = "JoystickTriggerPoller",
                IsBackground = true
            };
            _joyThread.Start();
        }

        public void ApplySettings(AppSettings settings)
        {
            if (settings == null) return;

            UnregisterAllHotkeys();
            if (settings.EnableGlobalHotkey && settings.PlayHotkeyVirtualKey > 0)
            {
                _playHotkeyRegistered = RegisterHotKey(
                    _hotkeyWindow.Handle,
                    HOTKEY_ID_PLAY,
                    (uint)settings.PlayHotkeyModifiers,
                    (uint)settings.PlayHotkeyVirtualKey);

                HotkeyStatus = _playHotkeyRegistered
                    ? FormatHotkey(settings.PlayHotkeyModifiers, settings.PlayHotkeyVirtualKey)
                    : "Hotkey registration failed (already in use)";
            }
            else
            {
                HotkeyStatus = "Disabled";
            }

            if (settings.EnableStopHotkey && settings.StopHotkeyVirtualKey > 0)
            {
                _stopHotkeyRegistered = RegisterHotKey(
                    _hotkeyWindow.Handle,
                    HOTKEY_ID_STOP,
                    (uint)settings.StopHotkeyModifiers,
                    (uint)settings.StopHotkeyVirtualKey);
            }

            _joyEnabled = settings.EnableJoystickTrigger;
            _joyId = Math.Max(0, Math.Min(15, settings.JoystickId));
            _joyButtonIdx = Math.Max(0, Math.Min(31, settings.JoystickButtonIndex));

            if (settings.EnableLocalHttpApi)
            {
                if (_runningHttpPort != settings.LocalHttpPort)
                {
                    StopHttpServer();
                    StartHttpServer(settings.LocalHttpPort);
                }
            }
            else
            {
                StopHttpServer();
            }
        }

        public static Tuple<int, int> DetectPressedJoystickButton()
        {
            var info = new JOYINFOEX
            {
                dwSize = Marshal.SizeOf(typeof(JOYINFOEX)),
                dwFlags = JOY_RETURNBUTTONS
            };

            for (int joy = 0; joy < 16; joy++)
            {
                if (joyGetPosEx(joy, ref info) == 0 && info.dwButtons != 0)
                {
                    for (int bit = 0; bit < 32; bit++)
                    {
                        if ((info.dwButtons & (1u << bit)) != 0)
                            return Tuple.Create(joy, bit);
                    }
                }
            }
            return null;
        }

        private void JoystickPollLoop()
        {
            bool prevPressed = false;
            var info = new JOYINFOEX
            {
                dwSize = Marshal.SizeOf(typeof(JOYINFOEX)),
                dwFlags = JOY_RETURNBUTTONS
            };

            while (!_stopEvent.IsSet)
            {
                if (!_joyEnabled)
                {
                    prevPressed = false;
                    _stopEvent.Wait(200);
                    continue;
                }

                int joyId = _joyId;
                int btnIdx = _joyButtonIdx;
                bool pressed = false;
                if (joyGetPosEx(joyId, ref info) == 0)
                {
                    pressed = (info.dwButtons & (1u << btnIdx)) != 0;
                }

                if (pressed && !prevPressed)
                {
                    var h = PlayTriggered;
                    if (h != null) h(this, "Joystick #" + (joyId + 1) + " Button " + (btnIdx + 1));
                }

                prevPressed = pressed;
                _stopEvent.Wait(20);
            }
        }

        private void StartHttpServer(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _httpListener = listener;
                _runningHttpPort = port;
                HttpStatus = "http://127.0.0.1:" + port;

                _httpThread = new Thread(() => HttpAcceptLoop(listener))
                {
                    Name = "LocalHttpTriggerApi",
                    IsBackground = true
                };
                _httpThread.Start();
            }
            catch (Exception ex)
            {
                HttpStatus = "HTTP port " + port + " unavailable (" + ex.Message + ")";
                _runningHttpPort = -1;
            }
        }

        private void StopHttpServer()
        {
            var listener = _httpListener;
            _httpListener = null;
            _runningHttpPort = -1;
            HttpStatus = "Disabled";
            try { if (listener != null) listener.Stop(); } catch { }
        }

        private void HttpAcceptLoop(TcpListener listener)
        {
            while (!_stopEvent.IsSet && _httpListener == listener)
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleHttpClient(client));
                }
                catch
                {
                    break;
                }
            }
        }

        private void HandleHttpClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 1000;
                    client.SendTimeout = 1000;
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                    {
                        string requestLine = reader.ReadLine();
                        if (string.IsNullOrEmpty(requestLine)) return;

                        string line;
                        while (!string.IsNullOrEmpty(line = reader.ReadLine())) { }

                        string[] parts = requestLine.Split(' ');
                        string path = parts.Length >= 2 ? parts[1].Split('?')[0].ToLowerInvariant() : "/";

                        string body;
                        string statusLine = "HTTP/1.1 200 OK";

                        switch (path)
                        {
                            case "/play":
                                {
                                    var h = PlayTriggered;
                                    if (h != null) h(this, "HTTP /play");
                                    body = "{\"ok\":true,\"action\":\"play\"}";
                                }
                                break;
                            case "/prev":
                            case "/previous":
                                {
                                    var h = StepBackTriggered;
                                    if (h != null) h(this, "HTTP /prev");
                                    body = "{\"ok\":true,\"action\":\"prev\"}";
                                }
                                break;
                            case "/stop":
                                {
                                    var h = StopTriggered;
                                    if (h != null) h(this, "HTTP /stop");
                                    body = "{\"ok\":true,\"action\":\"stop\"}";
                                }
                                break;
                            case "/clear":
                                {
                                    var h = ClearTriggered;
                                    if (h != null) h(this, "HTTP /clear");
                                    body = "{\"ok\":true,\"action\":\"clear\"}";
                                }
                                break;
                            case "/status":
                            case "/":
                                body = _statusJsonProvider != null ? _statusJsonProvider() : "{\"ok\":true}";
                                break;
                            default:
                                statusLine = "HTTP/1.1 404 Not Found";
                                body = "{\"ok\":false,\"error\":\"Use /play, /prev, /stop, /clear, or /status\"}";
                                break;
                        }

                        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                        string headers =
                            statusLine + "\r\n" +
                            "Content-Type: application/json\r\n" +
                            "Access-Control-Allow-Origin: *\r\n" +
                            "Content-Length: " + bodyBytes.Length + "\r\n" +
                            "Connection: close\r\n\r\n";
                        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                        stream.Write(headerBytes, 0, headerBytes.Length);
                        stream.Write(bodyBytes, 0, bodyBytes.Length);
                    }
                }
                catch { }
            }
        }

        private void UnregisterAllHotkeys()
        {
            if (_playHotkeyRegistered)
            {
                UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_ID_PLAY);
                _playHotkeyRegistered = false;
            }
            if (_stopHotkeyRegistered)
            {
                UnregisterHotKey(_hotkeyWindow.Handle, HOTKEY_ID_STOP);
                _stopHotkeyRegistered = false;
            }
        }

        public static string FormatHotkey(int modifiers, int vk)
        {
            var sb = new StringBuilder();
            if ((modifiers & 0x0002) != 0) sb.Append("Ctrl+");
            if ((modifiers & 0x0001) != 0) sb.Append("Alt+");
            if ((modifiers & 0x0004) != 0) sb.Append("Shift+");
            if ((modifiers & 0x0008) != 0) sb.Append("Win+");
            sb.Append(((Keys)vk).ToString());
            return sb.ToString();
        }

        public void Dispose()
        {
            _stopEvent.Set();
            StopHttpServer();
            UnregisterAllHotkeys();
            _hotkeyWindow.Dispose();
            try { if (_joyThread != null) _joyThread.Join(500); } catch { }
            _stopEvent.Dispose();
        }
    }
}
