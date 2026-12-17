using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PilotEdgeClearanceRecorder
{
    public sealed class SimConnectBridge : IDisposable
    {
        private const uint SIMCONNECT_GROUP_PRIORITY_HIGHEST_MASKABLE = 10000000;
        private const uint SIMCONNECT_GROUP_PRIORITY_DEFAULT = 2000000000;
        private const uint SIMCONNECT_GROUP_PRIORITY_LOWEST = 4000000000;

        // SIMCONNECT_RECV_ID values verified against MSFS SimConnect SDK
        private const uint RECV_ID_OPEN = 2;
        private const uint RECV_ID_QUIT = 3;
        private const uint RECV_ID_EVENT = 4;
        private const uint RECV_ID_EVENT_FILENAME = 6;
        private const uint RECV_ID_EVENT_EX1 = 27;
        private const uint RECV_ID_ENUMERATE_INPUT_EVENTS = 34;
        private const uint RECV_ID_SUBSCRIBE_INPUT_EVENT = 36;

        // Client event IDs
        private const uint EVT_AIRCRAFT_LOADED = 1;
        private const uint EVT_MARKER_SOUND_TOGGLE = 10;
        private const uint EVT_MARKER_BEACON_TEST_MUTE = 11;
        private const uint EVT_CUSTOM_PLAY = 12;
        private const uint EVT_CUSTOM_STOP = 13;
        private const uint EVT_STD_PLAY_TRIGGER = 14; // RADIO_VOR4_IDENT_DISABLE (harmless K-event for RealSimGear BTN_PLAY)
        private const uint GROUP_STD_HIGHEST = 100;
        private const uint GROUP_STD_DEFAULT = 101;
        private const uint GROUP_CUSTOM = 102;
        private const uint REQ_ENUM_INPUT_EVENTS = 200;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int FnSimConnect_Open(out IntPtr phSimConnect, string szName, IntPtr hWnd, uint userEventWin32, IntPtr hEventHandle, uint configIndex);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_Close(IntPtr hSimConnect);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_GetNextDispatch(IntPtr hSimConnect, out IntPtr ppData, out uint pcbData);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int FnSimConnect_SubscribeToSystemEvent(IntPtr hSimConnect, uint eventId, string systemEventName);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int FnSimConnect_MapClientEventToSimEvent(IntPtr hSimConnect, uint eventId, string eventName);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_AddClientEventToNotificationGroup(IntPtr hSimConnect, uint groupId, uint eventId, int bMaskable);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_SetNotificationGroupPriority(IntPtr hSimConnect, uint groupId, uint uPriority);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_EnumerateInputEvents(IntPtr hSimConnect, uint requestId);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FnSimConnect_SubscribeInputEvent(IntPtr hSimConnect, ulong hash);

        private IntPtr _dllHandle = IntPtr.Zero;
        private FnSimConnect_Open _open;
        private FnSimConnect_Close _close;
        private FnSimConnect_GetNextDispatch _getNextDispatch;
        private FnSimConnect_SubscribeToSystemEvent _subscribeSystemEvent;
        private FnSimConnect_MapClientEventToSimEvent _mapClientEvent;
        private FnSimConnect_AddClientEventToNotificationGroup _addEventToGroup;
        private FnSimConnect_SetNotificationGroupPriority _setGroupPriority;
        private FnSimConnect_EnumerateInputEvents _enumerateInputEvents;
        private FnSimConnect_SubscribeInputEvent _subscribeInputEvent;

        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);
        private Thread _workerThread;

        private readonly object _cfgSync = new object();
        private bool _enabled = true;
        private string _customDllPath = "";
        private HashSet<string> _playEventNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _stopEventNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<ulong, string> _subscribedPlayHashes = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, string> _subscribedStopHashes = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, long> _subscribeTimestampMs = new Dictionary<ulong, long>();
        private readonly Dictionary<ulong, double> _lastInputEventValue = new Dictionary<ulong, double>();
        private long _lastPlayFireMs = -1000;
        private bool _reEnumerateRequested;

        public bool IsConnected { get; private set; }
        public string StatusMessage { get; private set; }
        public string LoadedDllPath { get; private set; }
        public int SubscribedPlayEventsCount { get { return _subscribedPlayHashes.Count; } }

        public event EventHandler<string> PlayTriggered;
        public event EventHandler<string> StopTriggered;
        public event EventHandler StatusChanged;

        public SimConnectBridge(AppSettings settings)
        {
            StatusMessage = "MSFS: Disconnected";
            LoadedDllPath = "";
            ApplySettings(settings);
        }

        public void ApplySettings(AppSettings settings)
        {
            if (settings == null) return;
            lock (_cfgSync)
            {
                _enabled = settings.EnableSimConnect;
                _customDllPath = settings.SimConnectDllPath ?? "";
                _playEventNames = new HashSet<string>(settings.SimConnectPlayInputEvents ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                _stopEventNames = new HashSet<string>(settings.SimConnectStopInputEvents ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                _reEnumerateRequested = true;
            }
        }

        public void Start()
        {
            if (_workerThread != null) return;
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "SimConnectBridge",
                IsBackground = true
            };
            _workerThread.Start();
        }

        public void Dispose()
        {
            _stopEvent.Set();
            try { if (_workerThread != null) _workerThread.Join(2000); } catch { }
            if (_dllHandle != IntPtr.Zero)
            {
                FreeLibrary(_dllHandle);
                _dllHandle = IntPtr.Zero;
            }
            _stopEvent.Dispose();
        }

        private void WorkerLoop()
        {
            while (!_stopEvent.IsSet)
            {
                bool enabled;
                string customPath;
                lock (_cfgSync)
                {
                    enabled = _enabled;
                    customPath = _customDllPath;
                }

                if (!enabled)
                {
                    UpdateStatus(false, "MSFS: Disabled in settings");
                    _stopEvent.Wait(1500);
                    continue;
                }

                if (_dllHandle == IntPtr.Zero && !TryLoadSimConnect(customPath))
                {
                    UpdateStatus(false, "MSFS: SimConnect.dll not found (hotkey/joystick still active)");
                    _stopEvent.Wait(5000);
                    continue;
                }

                IntPtr hSim = IntPtr.Zero;
                try
                {
                    int hr = _open(out hSim, "PilotEdge Clearance Recorder", IntPtr.Zero, 0, IntPtr.Zero, 0);
                    if (hr != 0 || hSim == IntPtr.Zero)
                    {
                        UpdateStatus(false, "MSFS: Waiting for simulator...");
                        _stopEvent.Wait(3000);
                        continue;
                    }

                    RunConnectedSession(hSim);
                }
                catch (Exception ex)
                {
                    UpdateStatus(false, "MSFS error: " + ex.Message);
                    _stopEvent.Wait(3000);
                }
                finally
                {
                    if (hSim != IntPtr.Zero)
                    {
                        try { _close(hSim); } catch { }
                    }
                    _subscribedPlayHashes.Clear();
                    _subscribedStopHashes.Clear();
                    _subscribeTimestampMs.Clear();
                    _lastInputEventValue.Clear();
                    if (IsConnected)
                    {
                        UpdateStatus(false, "MSFS: Disconnected");
                    }
                }
            }
        }

        private void RunConnectedSession(IntPtr hSim)
        {
            _subscribedPlayHashes.Clear();
            _subscribedStopHashes.Clear();
            _subscribeTimestampMs.Clear();
            _lastInputEventValue.Clear();
            _lastPlayFireMs = -1000;

            if (_subscribeSystemEvent != null)
                _subscribeSystemEvent(hSim, EVT_AIRCRAFT_LOADED, "AircraftLoaded");

            if (_mapClientEvent != null && _addEventToGroup != null && _setGroupPriority != null)
            {
                _mapClientEvent(hSim, EVT_MARKER_SOUND_TOGGLE, "MARKER_SOUND_TOGGLE");
                _mapClientEvent(hSim, EVT_MARKER_BEACON_TEST_MUTE, "MARKER_BEACON_TEST_MUTE");
                _mapClientEvent(hSim, EVT_STD_PLAY_TRIGGER, "RADIO_VOR4_IDENT_DISABLE");
                _mapClientEvent(hSim, EVT_CUSTOM_PLAY, "PilotEdge.ClearancePlay");
                _mapClientEvent(hSim, EVT_CUSTOM_STOP, "PilotEdge.ClearanceStop");

                // Built-in MSFS K-events: register at both HIGHEST_MASKABLE (10M) and DEFAULT (2B) so we catch
                // events transmitted at HIGHEST, HIGHEST_MASKABLE, or DEFAULT priority without masking the sim.
                _addEventToGroup(hSim, GROUP_STD_HIGHEST, EVT_MARKER_SOUND_TOGGLE, 0);
                _addEventToGroup(hSim, GROUP_STD_HIGHEST, EVT_MARKER_BEACON_TEST_MUTE, 0);
                _addEventToGroup(hSim, GROUP_STD_HIGHEST, EVT_STD_PLAY_TRIGGER, 0);
                _setGroupPriority(hSim, GROUP_STD_HIGHEST, SIMCONNECT_GROUP_PRIORITY_HIGHEST_MASKABLE);

                _addEventToGroup(hSim, GROUP_STD_DEFAULT, EVT_MARKER_SOUND_TOGGLE, 0);
                _addEventToGroup(hSim, GROUP_STD_DEFAULT, EVT_MARKER_BEACON_TEST_MUTE, 0);
                _addEventToGroup(hSim, GROUP_STD_DEFAULT, EVT_STD_PLAY_TRIGGER, 0);
                _setGroupPriority(hSim, GROUP_STD_DEFAULT, SIMCONNECT_GROUP_PRIORITY_DEFAULT);

                // Dotted custom SimConnect events: LOWEST (4B) catches all transmit priorities.
                _addEventToGroup(hSim, GROUP_CUSTOM, EVT_CUSTOM_PLAY, 0);
                _addEventToGroup(hSim, GROUP_CUSTOM, EVT_CUSTOM_STOP, 0);
                _setGroupPriority(hSim, GROUP_CUSTOM, SIMCONNECT_GROUP_PRIORITY_LOWEST);
            }

            UpdateStatus(true, "MSFS: Connected (scanning cockpit PLAY button...)");

            bool supportsInputEvents = _enumerateInputEvents != null && _subscribeInputEvent != null;
            if (supportsInputEvents)
            {
                _enumerateInputEvents(hSim, REQ_ENUM_INPUT_EVENTS);
            }
            else
            {
                UpdateStatus(true, "MSFS: Connected (legacy SimConnect.dll — no B: Input Events)");
            }

            var sw = Stopwatch.StartNew();
            long lastEnumMs = sw.ElapsedMilliseconds;
            bool quitReceived = false;

            while (!_stopEvent.IsSet && !quitReceived)
            {
                bool enabled;
                bool wantReEnum;
                lock (_cfgSync)
                {
                    enabled = _enabled;
                    wantReEnum = _reEnumerateRequested;
                    _reEnumerateRequested = false;
                }
                if (!enabled) break;

                if (supportsInputEvents && (wantReEnum || (_subscribedPlayHashes.Count == 0 && sw.ElapsedMilliseconds - lastEnumMs > 5000)))
                {
                    lastEnumMs = sw.ElapsedMilliseconds;
                    _enumerateInputEvents(hSim, REQ_ENUM_INPUT_EVENTS);
                }

                int dispatched = 0;
                while (dispatched < 64)
                {
                    IntPtr pData;
                    uint cbData;
                    int hr = _getNextDispatch(hSim, out pData, out cbData);
                    if (hr != 0 || pData == IntPtr.Zero || cbData < 12)
                        break;

                    dispatched++;
                    uint dwId = (uint)Marshal.ReadInt32(pData, 8);

                    switch (dwId)
                    {
                        case RECV_ID_QUIT:
                            quitReceived = true;
                            break;

                        case RECV_ID_OPEN:
                            if (supportsInputEvents)
                            {
                                lastEnumMs = sw.ElapsedMilliseconds;
                                _enumerateInputEvents(hSim, REQ_ENUM_INPUT_EVENTS);
                            }
                            break;

                        case RECV_ID_EVENT_FILENAME:
                            if (supportsInputEvents)
                            {
                                _subscribedPlayHashes.Clear();
                                _subscribedStopHashes.Clear();
                                _subscribeTimestampMs.Clear();
                                _lastInputEventValue.Clear();
                                lastEnumMs = sw.ElapsedMilliseconds;
                                _enumerateInputEvents(hSim, REQ_ENUM_INPUT_EVENTS);
                            }
                            break;

                        case RECV_ID_EVENT:
                        case RECV_ID_EVENT_EX1:
                            if (cbData >= 24)
                            {
                                uint uEventId = (uint)Marshal.ReadInt32(pData, 16);
                                if (uEventId == EVT_CUSTOM_PLAY || uEventId == EVT_STD_PLAY_TRIGGER)
                                {
                                    long now = sw.ElapsedMilliseconds;
                                    if (now - _lastPlayFireMs > 60)
                                    {
                                        _lastPlayFireMs = now;
                                        string label = uEventId == EVT_STD_PLAY_TRIGGER ? "Hardware PLAY" : "SimConnect Custom PLAY";
                                        var playH = PlayTriggered;
                                        if (playH != null) playH(this, label);
                                    }
                                }
                                else if (uEventId == EVT_MARKER_SOUND_TOGGLE || uEventId == EVT_MARKER_BEACON_TEST_MUTE || uEventId == EVT_CUSTOM_STOP)
                                {
                                    var stopH = StopTriggered;
                                    if (stopH != null) stopH(this, "MSFS MKR/MUTE");
                                }
                            }
                            break;

                        case RECV_ID_ENUMERATE_INPUT_EVENTS:
                            HandleEnumerateInputEvents(hSim, pData, cbData, sw.ElapsedMilliseconds);
                            break;

                        case RECV_ID_SUBSCRIBE_INPUT_EVENT:
                            HandleSubscribeInputEvent(pData, cbData, sw.ElapsedMilliseconds);
                            break;
                    }
                }

                if (dispatched == 0)
                {
                    _stopEvent.Wait(20);
                }
            }
        }

        private void HandleEnumerateInputEvents(IntPtr hSim, IntPtr pData, uint cbData, long nowMs)
        {
            if (cbData < 28) return;
            uint arraySize = (uint)Marshal.ReadInt32(pData, 16);
            if (arraySize == 0) return;

            int payloadBytes = (int)cbData - 28;
            int stride = payloadBytes / (int)arraySize;
            if (stride < 76) return;

            HashSet<string> playNames;
            HashSet<string> stopNames;
            lock (_cfgSync)
            {
                playNames = new HashSet<string>(_playEventNames, StringComparer.OrdinalIgnoreCase);
                stopNames = new HashSet<string>(_stopEventNames, StringComparer.OrdinalIgnoreCase);
            }

            byte[] nameBuf = new byte[64];
            bool addedAny = false;

            for (int i = 0; i < arraySize; i++)
            {
                int offset = 28 + i * stride;
                if (offset + 76 > cbData) break;

                Marshal.Copy(IntPtr.Add(pData, offset), nameBuf, 0, 64);
                int nullIdx = Array.IndexOf(nameBuf, (byte)0);
                string name = Encoding.ASCII.GetString(nameBuf, 0, nullIdx >= 0 ? nullIdx : 64).Trim();
                ulong hash = (ulong)Marshal.ReadInt64(pData, offset + 64);

                if (string.IsNullOrEmpty(name)) continue;

                if (playNames.Contains(name) && !_subscribedPlayHashes.ContainsKey(hash))
                {
                    if (_subscribeInputEvent(hSim, hash) == 0)
                    {
                        _subscribedPlayHashes[hash] = name;
                        _subscribeTimestampMs[hash] = nowMs;
                        addedAny = true;
                    }
                }
                else if (stopNames.Contains(name) && !_subscribedStopHashes.ContainsKey(hash))
                {
                    if (_subscribeInputEvent(hSim, hash) == 0)
                    {
                        _subscribedStopHashes[hash] = name;
                        _subscribeTimestampMs[hash] = nowMs;
                        addedAny = true;
                    }
                }
            }

            if (addedAny || _subscribedPlayHashes.Count > 0)
            {
                string joined = _subscribedPlayHashes.Count > 0
                    ? string.Join(", ", _subscribedPlayHashes.Values)
                    : "none";
                UpdateStatus(true, "MSFS: Connected (PLAY hooked: " + joined + ")");
            }
        }

        private void HandleSubscribeInputEvent(IntPtr pData, uint cbData, long nowMs)
        {
            if (cbData < 24) return;
            ulong hash = (ulong)Marshal.ReadInt64(pData, 12);
            int eType = Marshal.ReadInt32(pData, 20);

            double dVal = 0.0;
            if (eType == 0 && cbData >= 32)
            {
                long bits = Marshal.ReadInt64(pData, 24);
                dVal = BitConverter.Int64BitsToDouble(bits);
            }

            double prevVal = 0.0;
            bool hadPrev = _lastInputEventValue.TryGetValue(hash, out prevVal);
            _lastInputEventValue[hash] = dVal;

            long subTime;
            if (_subscribeTimestampMs.TryGetValue(hash, out subTime) && (nowMs - subTime) < 250)
            {
                return;
            }

            string playName;
            string stopName;
            if (_subscribedPlayHashes.TryGetValue(hash, out playName))
            {
                // Stateless push Input Events like AS1000_MID_Play have no GET_STATE_EXTERNAL and always
                // report dVal == 0.0 on every click. Stateful momentary buttons report 1.0 on press and 0.0 on release.
                // Trigger on: non-double events, dVal > 0.5 (push edge), OR dVal <= 0.5 when previous value was NOT > 0.5 (stateless push).
                bool isReleaseEdge = (eType == 0 && dVal <= 0.5 && hadPrev && prevVal > 0.5);
                if (!isReleaseEdge)
                {
                    if (nowMs - _lastPlayFireMs > 60)
                    {
                        _lastPlayFireMs = nowMs;
                        var playH = PlayTriggered;
                        if (playH != null) playH(this, "MSFS " + playName);
                    }
                }
            }
            else if (_subscribedStopHashes.TryGetValue(hash, out stopName))
            {
                // MKR/MUTE is a toggle (0->1 or 1->0); either toggle direction should halt active playback.
                var stopH = StopTriggered;
                if (stopH != null) stopH(this, "MSFS " + stopName);
            }
        }

        private bool TryLoadSimConnect(string customPath)
        {
            foreach (string candidate in GetSimConnectCandidates(customPath))
            {
                if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                    continue;

                IntPtr mod = LoadLibraryW(candidate);
                if (mod == IntPtr.Zero) continue;

                var fnOpen = GetProc<FnSimConnect_Open>(mod, "SimConnect_Open");
                var fnClose = GetProc<FnSimConnect_Close>(mod, "SimConnect_Close");
                var fnDispatch = GetProc<FnSimConnect_GetNextDispatch>(mod, "SimConnect_GetNextDispatch");

                if (fnOpen == null || fnClose == null || fnDispatch == null)
                {
                    FreeLibrary(mod);
                    continue;
                }

                _dllHandle = mod;
                LoadedDllPath = candidate;
                _open = fnOpen;
                _close = fnClose;
                _getNextDispatch = fnDispatch;
                _subscribeSystemEvent = GetProc<FnSimConnect_SubscribeToSystemEvent>(mod, "SimConnect_SubscribeToSystemEvent");
                _mapClientEvent = GetProc<FnSimConnect_MapClientEventToSimEvent>(mod, "SimConnect_MapClientEventToSimEvent");
                _addEventToGroup = GetProc<FnSimConnect_AddClientEventToNotificationGroup>(mod, "SimConnect_AddClientEventToNotificationGroup");
                _setGroupPriority = GetProc<FnSimConnect_SetNotificationGroupPriority>(mod, "SimConnect_SetNotificationGroupPriority");
                _enumerateInputEvents = GetProc<FnSimConnect_EnumerateInputEvents>(mod, "SimConnect_EnumerateInputEvents");
                _subscribeInputEvent = GetProc<FnSimConnect_SubscribeInputEvent>(mod, "SimConnect_SubscribeInputEvent");
                return true;
            }
            return false;
        }

        private static T GetProc<T>(IntPtr module, string name) where T : class
        {
            IntPtr p = GetProcAddress(module, name);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static List<string> GetSimConnectCandidates(string customPath)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<string> add = p =>
            {
                if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    results.Add(p);
            };

            if (!string.IsNullOrWhiteSpace(customPath)) add(customPath.Trim());
            add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimConnect.dll"));

            string[] drives = new[] { "C:\\", "D:\\", "E:\\", "F:\\" };
            for (int i = 0; i < drives.Length; i++)
            {
                string d = drives[i];
                add(Path.Combine(d, "Program Files (x86)", "Steam", "steamapps", "common", "MicrosoftFlightSimulator", "SimConnect.dll"));
                add(Path.Combine(d, "Program Files (x86)", "Steam", "steamapps", "common", "Limitless", "SimConnect.dll"));
                add(Path.Combine(d, "SteamLibrary", "steamapps", "common", "MicrosoftFlightSimulator", "SimConnect.dll"));
                add(Path.Combine(d, "SteamLibrary", "steamapps", "common", "Limitless", "SimConnect.dll"));
                add(Path.Combine(d, "XboxGames", "Microsoft Flight Simulator", "Content", "SimConnect.dll"));
                add(Path.Combine(d, "XboxGames", "Microsoft Flight Simulator 2024", "Content", "SimConnect.dll"));
                add(Path.Combine(d, "MSFS 2024 SDK", "SimConnect SDK", "lib", "SimConnect.dll"));
                add(Path.Combine(d, "MSFS SDK", "SimConnect SDK", "lib", "SimConnect.dll"));
            }

            string[] simProcs = new[] { "FlightSimulator2024", "FlightSimulator" };
            for (int i = 0; i < simProcs.Length; i++)
            {
                try
                {
                    var procs = Process.GetProcessesByName(simProcs[i]);
                    if (procs.Length > 0)
                    {
                        string procDir = Path.GetDirectoryName(procs[0].MainModule.FileName);
                        for (int j = 0; j < procs.Length; j++) procs[j].Dispose();
                        if (!string.IsNullOrEmpty(procDir))
                            add(Path.Combine(procDir, "SimConnect.dll"));
                    }
                }
                catch { }
            }

            return results;
        }

        private void UpdateStatus(bool connected, string message)
        {
            bool changed = IsConnected != connected || StatusMessage != message;
            IsConnected = connected;
            StatusMessage = message;
            if (changed)
            {
                var handler = StatusChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            }
        }
    }
}
