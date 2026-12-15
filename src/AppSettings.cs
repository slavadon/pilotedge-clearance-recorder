using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Xml;

namespace PilotEdgeClearanceRecorder
{
    public enum StepBackBehavior
    {
        /// <summary>
        /// Authentic Garmin GMA 1347: single PLAY during playback stops; double-press PLAY within 0.5 s steps back to previous block.
        /// </summary>
        AuthenticDoublePress = 0,

        /// <summary>
        /// Simplified: pressing PLAY while playing immediately steps back to the previous block (use MKR/MUTE or Stop to halt).
        /// </summary>
        SinglePressStepBack = 1
    }

    [DataContract]
    public sealed class AppSettings
    {
        [DataMember] public string TargetProcessName { get; set; }
        [DataMember] public string OutputDeviceId { get; set; }
        [DataMember] public float PlaybackVolume { get; set; }
        [DataMember] public double MaxBufferSeconds { get; set; }
        [DataMember] public double SquelchThresholdDb { get; set; }
        [DataMember] public int SilenceHangMs { get; set; }
        [DataMember] public int PreRollMs { get; set; }
        [DataMember] public int MinBlockDurationMs { get; set; }
        [DataMember] public int DoublePressWindowMs { get; set; }
        [DataMember] public StepBackBehavior StepBackMode { get; set; }
        [DataMember] public bool SuppressOnLiveRx { get; set; }
        [DataMember] public bool ClearOnAvionicsOff { get; set; }

        // Triggers
        [DataMember] public bool EnableSimConnect { get; set; }
        [DataMember] public string SimConnectDllPath { get; set; }
        [DataMember] public List<string> SimConnectPlayInputEvents { get; set; }
        [DataMember] public List<string> SimConnectStopInputEvents { get; set; }

        // Global keyboard hotkeys (Win32 RegisterHotKey)
        [DataMember] public bool EnableGlobalHotkey { get; set; }
        [DataMember] public int PlayHotkeyModifiers { get; set; }
        [DataMember] public int PlayHotkeyVirtualKey { get; set; }
        [DataMember] public bool EnableStopHotkey { get; set; }
        [DataMember] public int StopHotkeyModifiers { get; set; }
        [DataMember] public int StopHotkeyVirtualKey { get; set; }

        // Joystick / Yoke button trigger (WinMM joyGetPosEx)
        [DataMember] public bool EnableJoystickTrigger { get; set; }
        [DataMember] public int JoystickId { get; set; }
        [DataMember] public int JoystickButtonIndex { get; set; }

        // Local HTTP trigger server (for Stream Deck, SPAD.neXt, AAO, MobiFlight, scripts)
        [DataMember] public bool EnableLocalHttpApi { get; set; }
        [DataMember] public int LocalHttpPort { get; set; }

        // UX
        [DataMember] public bool StartMinimized { get; set; }

        public AppSettings()
        {
            TargetProcessName = "PilotEdge.PilotClient";
            OutputDeviceId = "";
            PlaybackVolume = 1.0f;
            MaxBufferSeconds = 150.0; // Authentic GMA 1347: 2.5 minutes (150 s)
            SquelchThresholdDb = -42.0;
            SilenceHangMs = 650;
            PreRollMs = 250;
            MinBlockDurationMs = 350;
            DoublePressWindowMs = 500; // Garmin GMA 1347: 0.5 s
            StepBackMode = StepBackBehavior.AuthenticDoublePress;
            SuppressOnLiveRx = true;
            ClearOnAvionicsOff = false;

            EnableSimConnect = true;
            SimConnectDllPath = "";
            SimConnectPlayInputEvents = new List<string>
            {
                "AS1000_MID_Play",
                "AUDIO_PANEL_PLAY",
                "GMA350_PLAY",
                "GMA345_PLAY"
            };
            SimConnectStopInputEvents = new List<string>
            {
                "AS1000_MID_MKR",
                "AUDIO_PANEL_MKR_MUTE"
            };

            EnableGlobalHotkey = true;
            PlayHotkeyModifiers = 0x0001 | 0x0002; // Alt + Ctrl
            PlayHotkeyVirtualKey = 0x50; // 'P'
            EnableStopHotkey = false;
            StopHotkeyModifiers = 0x0001 | 0x0002;
            StopHotkeyVirtualKey = 0x53; // 'S'

            EnableJoystickTrigger = false;
            JoystickId = 0;
            JoystickButtonIndex = 0;

            EnableLocalHttpApi = true;
            LocalHttpPort = 8742;

            StartMinimized = true;
        }

        public static string SettingsDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PilotEdgeClearanceRecorder"); }
        }

        public static string SettingsFilePath
        {
            get { return Path.Combine(SettingsDirectory, "settings.json"); }
        }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    byte[] json = File.ReadAllBytes(SettingsFilePath);
                    using (var ms = new MemoryStream(json))
                    {
                        var ser = new DataContractJsonSerializer(typeof(AppSettings));
                        var loaded = ser.ReadObject(ms) as AppSettings;
                        if (loaded != null)
                        {
                            loaded.Normalize();
                            return loaded;
                        }
                    }
                }
            }
            catch
            {
                // Fall back to defaults on corrupt settings
            }

            var defaults = new AppSettings();
            defaults.Normalize();
            return defaults;
        }

        public void Normalize()
        {
            if (string.IsNullOrWhiteSpace(TargetProcessName))
                TargetProcessName = "PilotEdge.PilotClient";
            if (TargetProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                TargetProcessName = TargetProcessName.Substring(0, TargetProcessName.Length - 4);

            if (OutputDeviceId == null) OutputDeviceId = "";
            if (SimConnectDllPath == null) SimConnectDllPath = "";

            PlaybackVolume = Clamp(PlaybackVolume, 0.05f, 2.5f);
            MaxBufferSeconds = Clamp(MaxBufferSeconds, 15.0, 600.0);
            SquelchThresholdDb = Clamp(SquelchThresholdDb, -70.0, -10.0);
            SilenceHangMs = Clamp(SilenceHangMs, 200, 3000);
            PreRollMs = Clamp(PreRollMs, 50, 1000);
            MinBlockDurationMs = Clamp(MinBlockDurationMs, 100, 2000);
            DoublePressWindowMs = Clamp(DoublePressWindowMs, 200, 1500);
            LocalHttpPort = Clamp(LocalHttpPort, 1024, 65535);

            if (SimConnectPlayInputEvents == null || SimConnectPlayInputEvents.Count == 0)
            {
                SimConnectPlayInputEvents = new List<string> { "AS1000_MID_Play", "AUDIO_PANEL_PLAY", "GMA350_PLAY", "GMA345_PLAY" };
            }
            if (SimConnectStopInputEvents == null)
            {
                SimConnectStopInputEvents = new List<string> { "AS1000_MID_MKR", "AUDIO_PANEL_MKR_MUTE" };
            }
        }

        public void Save()
        {
            Normalize();
            Directory.CreateDirectory(SettingsDirectory);
            using (var ms = new MemoryStream())
            {
                var ser = new DataContractJsonSerializer(typeof(AppSettings));
                ser.WriteObject(ms, this);
                File.WriteAllBytes(SettingsFilePath, ms.ToArray());
            }
        }

        /// <summary>
        /// Safely reads ONLY AudioPlaybackDeviceId from PilotEdge's Config.xml.
        /// Never reads or logs credentials.
        /// </summary>
        public static string TryReadPilotEdgePlaybackDeviceId()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string cfgPath = Path.Combine(localAppData, "PilotEdge", "Pilot Client", "Config.xml");
                if (!File.Exists(cfgPath))
                    return null;

                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    IgnoreComments = true,
                    IgnoreWhitespace = true
                };

                using (var reader = XmlReader.Create(cfgPath, settings))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType == XmlNodeType.Element &&
                            string.Equals(reader.Name, "AudioPlaybackDeviceId", StringComparison.OrdinalIgnoreCase))
                        {
                            string val = reader.ReadElementContentAsString();
                            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
                        }
                    }
                }
            }
            catch
            {
                // Non-fatal
            }
            return null;
        }

        private static float Clamp(float v, float min, float max) { return v < min ? min : (v > max ? max : v); }
        private static double Clamp(double v, double min, double max) { return v < min ? min : (v > max ? max : v); }
        private static int Clamp(int v, int min, int max) { return v < min ? min : (v > max ? max : v); }
    }
}
