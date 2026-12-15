using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PilotEdgeClearanceRecorder
{
    public sealed class ProcessAudioCapture : IDisposable
    {
        public const int CaptureSampleRate = 48000;
        private const int CaptureChannels = 1;

        private readonly ClearanceRecorderEngine _engine;
        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);
        private Thread _workerThread;
        private volatile string _targetProcessName;
        private volatile bool _restartRequested;

        public bool IsAttached { get; private set; }
        public int AttachedProcessId { get; private set; }
        public string StatusMessage { get; private set; }

        public event EventHandler StatusChanged;

        public ProcessAudioCapture(ClearanceRecorderEngine engine, string targetProcessName)
        {
            if (engine == null) throw new ArgumentNullException("engine");
            _engine = engine;
            _targetProcessName = NormalizeProcessName(targetProcessName);
            StatusMessage = "Waiting for process...";
        }

        public void SetTargetProcessName(string processName)
        {
            string normalized = NormalizeProcessName(processName);
            if (!string.Equals(_targetProcessName, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _targetProcessName = normalized;
                _restartRequested = true;
            }
        }

        public void Start()
        {
            if (_workerThread != null) return;
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "WasapiProcessLoopbackCapture",
                IsBackground = true
            };
            _workerThread.SetApartmentState(ApartmentState.MTA);
            _workerThread.Start();
        }

        public void Dispose()
        {
            _stopEvent.Set();
            try
            {
                if (_workerThread != null) _workerThread.Join(2000);
            }
            catch { }
            _stopEvent.Dispose();
        }

        private void WorkerLoop()
        {
            while (!_stopEvent.IsSet)
            {
                _restartRequested = false;
                string target = _targetProcessName;
                Process proc = FindTargetProcess(target);

                if (proc == null)
                {
                    UpdateStatus(false, 0, "Waiting for " + target + ".exe...");
                    _stopEvent.Wait(1500);
                    continue;
                }

                try
                {
                    CaptureProcessSession(proc, target);
                }
                catch (Exception ex)
                {
                    UpdateStatus(false, 0, "Capture error (" + target + ".exe): " + ex.Message);
                    _stopEvent.Wait(2000);
                }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }

        private void CaptureProcessSession(Process proc, string targetName)
        {
            WasapiInterop.IAudioClient audioClient = null;
            WasapiInterop.IAudioCaptureClient captureClient = null;
            AutoResetEvent audioReadyEvent = null;

            try
            {
                audioClient = WasapiInterop.ActivateProcessLoopbackClient((uint)proc.Id);

                var wfx = new WasapiInterop.WAVEFORMATEX
                {
                    wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
                    nChannels = CaptureChannels,
                    nSamplesPerSec = CaptureSampleRate,
                    wBitsPerSample = 16,
                    nBlockAlign = (ushort)(CaptureChannels * 2),
                    nAvgBytesPerSec = CaptureSampleRate * CaptureChannels * 2,
                    cbSize = 0
                };

                long bufferDurationHns = 100 * 10000;
                uint flags = WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | WasapiInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK;

                int hr = audioClient.Initialize(
                    WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                    flags,
                    bufferDurationHns,
                    0,
                    ref wfx,
                    IntPtr.Zero);

                if (hr < 0)
                {
                    wfx.nChannels = 2;
                    wfx.nBlockAlign = 4;
                    wfx.nAvgBytesPerSec = CaptureSampleRate * 4;
                    hr = audioClient.Initialize(
                        WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                        flags,
                        bufferDurationHns,
                        0,
                        ref wfx,
                        IntPtr.Zero);
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                }

                int activeChannels = wfx.nChannels;

                audioReadyEvent = new AutoResetEvent(false);
                hr = audioClient.SetEventHandle(audioReadyEvent.SafeWaitHandle.DangerousGetHandle());
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                Guid capIid = WasapiInterop.IID_IAudioCaptureClient;
                object capObj;
                hr = audioClient.GetService(ref capIid, out capObj);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                captureClient = (WasapiInterop.IAudioCaptureClient)capObj;

                hr = audioClient.Start();
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                UpdateStatus(true, proc.Id, "Monitoring " + targetName + ".exe (PID " + proc.Id + ")");

                short[] pcmScratch = new short[4096];
                float[] monoScratch = new float[4096];
                var waitHandles = new WaitHandle[] { _stopEvent.WaitHandle, audioReadyEvent };
                int silenceFrameCount = CaptureSampleRate / 50;
                float[] zeroChunk = new float[silenceFrameCount];

                while (!_stopEvent.IsSet && !_restartRequested)
                {
                    if (proc.HasExited)
                    {
                        UpdateStatus(false, 0, targetName + ".exe exited. Waiting for restart...");
                        break;
                    }

                    int signaled = WaitHandle.WaitAny(waitHandles, 50);
                    if (signaled == 0) break;

                    if (signaled == WaitHandle.WaitTimeout)
                    {
                        _engine.ProcessIncomingAudio(zeroChunk, zeroChunk.Length);
                        continue;
                    }

                    while (true)
                    {
                        uint packetFrames;
                        int nextHr = captureClient.GetNextPacketSize(out packetFrames);
                        if (nextHr < 0 || packetFrames == 0) break;

                        IntPtr dataPtr;
                        uint numFrames;
                        uint bufFlags;
                        ulong devPos;
                        ulong qpcPos;
                        int getHr = captureClient.GetBuffer(out dataPtr, out numFrames, out bufFlags, out devPos, out qpcPos);

                        if (getHr == WasapiInterop.AUDCLNT_S_BUFFER_EMPTY || numFrames == 0)
                            break;
                        if (getHr < 0) Marshal.ThrowExceptionForHR(getHr);

                        try
                        {
                            int frames = (int)numFrames;
                            if (monoScratch.Length < frames)
                                monoScratch = new float[frames];

                            if ((bufFlags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                            {
                                Array.Clear(monoScratch, 0, frames);
                            }
                            else
                            {
                                int totalShorts = frames * activeChannels;
                                if (pcmScratch.Length < totalShorts)
                                    pcmScratch = new short[totalShorts];

                                Marshal.Copy(dataPtr, pcmScratch, 0, totalShorts);

                                if (activeChannels == 1)
                                {
                                    for (int i = 0; i < frames; i++)
                                        monoScratch[i] = pcmScratch[i] / 32768.0f;
                                }
                                else
                                {
                                    for (int i = 0; i < frames; i++)
                                    {
                                        int idx = i * activeChannels;
                                        monoScratch[i] = ((pcmScratch[idx] + pcmScratch[idx + 1]) * 0.5f) / 32768.0f;
                                    }
                                }
                            }

                            _engine.ProcessIncomingAudio(monoScratch, frames);
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }
                    }
                }
            }
            finally
            {
                try { if (audioClient != null) audioClient.Stop(); } catch { }
                if (captureClient != null) Marshal.ReleaseComObject(captureClient);
                if (audioClient != null) Marshal.ReleaseComObject(audioClient);
                if (audioReadyEvent != null) audioReadyEvent.Dispose();
                if (IsAttached)
                {
                    UpdateStatus(false, 0, "Waiting for " + targetName + ".exe...");
                }
            }
        }

        private static Process FindTargetProcess(string nameWithoutExe)
        {
            if (string.IsNullOrWhiteSpace(nameWithoutExe)) return null;
            try
            {
                var procs = Process.GetProcessesByName(nameWithoutExe);
                if (procs.Length == 0) return null;
                var chosen = procs[0];
                for (int i = 1; i < procs.Length; i++)
                {
                    try { procs[i].Dispose(); } catch { }
                }
                return chosen;
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeProcessName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "PilotEdge.PilotClient";
            name = name.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return name;
        }

        private void UpdateStatus(bool attached, int pid, string message)
        {
            bool changed = IsAttached != attached || AttachedProcessId != pid || StatusMessage != message;
            IsAttached = attached;
            AttachedProcessId = pid;
            StatusMessage = message;
            if (changed)
            {
                var handler = StatusChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            }
        }
    }
}
