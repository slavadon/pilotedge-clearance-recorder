using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PilotEdgeClearanceRecorder
{
    public sealed class AudioPlaybackService : IDisposable
    {
        private readonly object _sync = new object();
        private CancellationTokenSource _activeCts;
        private Thread _playbackThread;

        private volatile string _outputDeviceId = "";
        private volatile float _volume = 1.0f;

        public string ResolvedOutputDeviceName { get; private set; }
        public event EventHandler<int> PlaybackCompleted;

        public AudioPlaybackService()
        {
            ResolvedOutputDeviceName = "Auto (PilotEdge / Default)";
        }

        public void ApplySettings(AppSettings settings)
        {
            if (settings == null) return;
            _outputDeviceId = settings.OutputDeviceId ?? "";
            _volume = settings.PlaybackVolume;
        }

        public void Play(MemoryBlock block)
        {
            if (block == null || block.Samples == null || block.Samples.Length == 0)
                return;

            StopImmediate();

            var cts = new CancellationTokenSource();
            var thread = new Thread(() => RenderWorker(block, cts.Token))
            {
                Name = "ClearanceAudioPlayback",
                IsBackground = true
            };
            thread.SetApartmentState(ApartmentState.MTA);

            lock (_sync)
            {
                _activeCts = cts;
                _playbackThread = thread;
            }

            thread.Start();
        }

        public void StopImmediate()
        {
            CancellationTokenSource cts;
            Thread thread;
            lock (_sync)
            {
                cts = _activeCts;
                thread = _playbackThread;
                _activeCts = null;
                _playbackThread = null;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(300); } catch { }
            }

            if (cts != null) cts.Dispose();
        }

        public void Dispose()
        {
            StopImmediate();
        }

        private void RenderWorker(MemoryBlock block, CancellationToken ct)
        {
            WasapiInterop.IMMDevice device = null;
            WasapiInterop.IAudioClient audioClient = null;
            WasapiInterop.IAudioRenderClient renderClient = null;
            bool completedNaturally = false;

            try
            {
                string preferredId = _outputDeviceId;
                if (string.IsNullOrWhiteSpace(preferredId))
                {
                    preferredId = AppSettings.TryReadPilotEdgePlaybackDeviceId();
                }

                string resolvedName;
                device = WasapiInterop.ResolveRenderDevice(preferredId, out resolvedName);
                ResolvedOutputDeviceName = resolvedName;

                Guid clientIid = WasapiInterop.IID_IAudioClient;
                object clientObj;
                int hr = device.Activate(ref clientIid, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                audioClient = (WasapiInterop.IAudioClient)clientObj;

                var wfx = new WasapiInterop.WAVEFORMATEX
                {
                    wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
                    nChannels = 1,
                    nSamplesPerSec = (uint)block.SampleRate,
                    wBitsPerSample = 16,
                    nBlockAlign = 2,
                    nAvgBytesPerSec = (uint)(block.SampleRate * 2),
                    cbSize = 0
                };

                long bufferDurationHns = 60 * 10000;
                uint flags = WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

                hr = audioClient.Initialize(
                    WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                    flags,
                    bufferDurationHns,
                    0,
                    ref wfx,
                    IntPtr.Zero);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                uint bufferFrames;
                hr = audioClient.GetBufferSize(out bufferFrames);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                Guid renderIid = WasapiInterop.IID_IAudioRenderClient;
                object renderObj;
                hr = audioClient.GetService(ref renderIid, out renderObj);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                renderClient = (WasapiInterop.IAudioRenderClient)renderObj;

                float[] samples = block.Samples;
                int totalFrames = samples.Length;
                int cursor = 0;
                short[] pcmOut = new short[bufferFrames];

                cursor = WriteFrames(renderClient, samples, cursor, (int)bufferFrames, pcmOut);

                hr = audioClient.Start();
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                while (!ct.IsCancellationRequested && cursor < totalFrames)
                {
                    ct.WaitHandle.WaitOne(10);
                    if (ct.IsCancellationRequested) break;

                    uint padding;
                    hr = audioClient.GetCurrentPadding(out padding);
                    if (hr < 0) break;

                    int available = (int)(bufferFrames - padding);
                    if (available > 0)
                    {
                        cursor = WriteFrames(renderClient, samples, cursor, available, pcmOut);
                    }
                }

                while (!ct.IsCancellationRequested)
                {
                    uint padding;
                    hr = audioClient.GetCurrentPadding(out padding);
                    if (hr < 0 || padding == 0)
                    {
                        completedNaturally = !ct.IsCancellationRequested;
                        break;
                    }
                    ct.WaitHandle.WaitOne(10);
                }

                audioClient.Stop();
                if (ct.IsCancellationRequested)
                {
                    audioClient.Reset();
                }
            }
            catch
            {
            }
            finally
            {
                if (renderClient != null) Marshal.ReleaseComObject(renderClient);
                if (audioClient != null) Marshal.ReleaseComObject(audioClient);
                if (device != null) Marshal.ReleaseComObject(device);

                if (completedNaturally)
                {
                    var handler = PlaybackCompleted;
                    if (handler != null) handler(this, block.SequenceId);
                }
            }
        }

        private int WriteFrames(WasapiInterop.IAudioRenderClient renderClient, float[] samples, int cursor, int maxFrames, short[] pcmScratch)
        {
            int toWrite = Math.Min(maxFrames, samples.Length - cursor);
            if (toWrite <= 0) return cursor;

            IntPtr dataPtr;
            int hr = renderClient.GetBuffer((uint)toWrite, out dataPtr);
            if (hr < 0 || dataPtr == IntPtr.Zero) return cursor;

            float gain = _volume;
            for (int i = 0; i < toWrite; i++)
            {
                float v = samples[cursor + i] * gain;
                if (v > 1.0f) v = 1.0f;
                else if (v < -1.0f) v = -1.0f;
                pcmScratch[i] = (short)(v * 32767.0f);
            }

            Marshal.Copy(pcmScratch, 0, dataPtr, toWrite);
            renderClient.ReleaseBuffer((uint)toWrite, 0);
            return cursor + toWrite;
        }
    }
}
