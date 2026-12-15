using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PilotEdgeClearanceRecorder
{
    public sealed class AudioEndpointInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public override string ToString() { return Name ?? Id ?? "(Unknown Device)"; }
    }

    internal static class WasapiInterop
    {
        public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";

        public static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        public static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        public const int AUDCLNT_SHAREMODE_SHARED = 0;
        public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
        public const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;

        public const ushort WAVE_FORMAT_PCM = 1;
        public const ushort VT_BLOB = 65;

        public const int EDataFlow_eRender = 0;
        public const int ERole_eMultimedia = 1;
        public const int ERole_eCommunications = 2;
        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const uint STGM_READ = 0x00000000;
        public const uint CLSCTX_ALL = 23;

        public static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        public enum AUDIOCLIENT_ACTIVATION_TYPE : int
        {
            AUDIOCLIENT_ACTIVATION_TYPE_DEFAULT = 0,
            AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1
        }

        public enum PROCESS_LOOPBACK_MODE : int
        {
            PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0,
            PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLOB
        {
            public uint cbSize;
            public IntPtr pBlobData;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPVARIANT_BLOB
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public BLOB blob;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPVARIANT_RAW
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr ptr1;
            public IntPtr ptr2;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            ref PROPVARIANT_BLOB activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref PROPVARIANT_RAW pvar);

        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAgileObject { }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig]
            int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig]
            int GetActivateResult(
                out int activateResult,
                [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig]
            int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WAVEFORMATEX pFormat, IntPtr audioSessionGuid);
            [PreserveSig]
            int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig]
            int GetStreamLatency(out long phnsLatency);
            [PreserveSig]
            int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig]
            int IsFormatSupported(int shareMode, ref WAVEFORMATEX pFormat, out IntPtr ppClosestMatch);
            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig]
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig]
            int Start();
            [PreserveSig]
            int Stop();
            [PreserveSig]
            int Reset();
            [PreserveSig]
            int SetEventHandle(IntPtr eventHandle);
            [PreserveSig]
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig]
            int ReleaseBuffer(uint numFramesRead);
            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioRenderClient
        {
            [PreserveSig]
            int GetBuffer(uint numFramesRequested, out IntPtr ppData);
            [PreserveSig]
            int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);
            [PreserveSig]
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig]
            int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint cProps);
            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT_RAW pv);
            [PreserveSig]
            int SetValue(ref PROPERTYKEY key, ref PROPVARIANT_RAW propvar);
            [PreserveSig]
            int Commit();
        }

        public sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            private readonly ManualResetEventSlim _completed = new ManualResetEventSlim(false);
            public int ActivateResult { get; private set; }
            public IAudioClient AudioClient { get; private set; }

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    int activateHr;
                    object iface;
                    int hr = activateOperation.GetActivateResult(out activateHr, out iface);
                    ActivateResult = hr < 0 ? hr : activateHr;
                    AudioClient = iface as IAudioClient;
                }
                catch (Exception ex)
                {
                    ActivateResult = Marshal.GetHRForException(ex);
                }
                finally
                {
                    _completed.Set();
                }
                return 0;
            }

            public bool Wait(int timeoutMs) { return _completed.Wait(timeoutMs); }
        }

        public static IAudioClient ActivateProcessLoopbackClient(uint targetProcessId, int timeoutMs = 5000)
        {
            var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = targetProcessId,
                    ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                }
            };

            int size = Marshal.SizeOf(typeof(AUDIOCLIENT_ACTIVATION_PARAMS));
            IntPtr blobMem = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(activationParams, blobMem, false);
                var prop = new PROPVARIANT_BLOB
                {
                    vt = VT_BLOB,
                    blob = new BLOB
                    {
                        cbSize = (uint)size,
                        pBlobData = blobMem
                    }
                };

                var handler = new ActivationCompletionHandler();
                Guid iid = IID_IAudioClient;
                IActivateAudioInterfaceAsyncOperation op;
                int hr = ActivateAudioInterfaceAsync(
                    VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                    ref iid,
                    ref prop,
                    handler,
                    out op);

                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                if (!handler.Wait(timeoutMs))
                    throw new TimeoutException("Timed out activating WASAPI process loopback audio client.");
                if (op != null) Marshal.ReleaseComObject(op);
                if (handler.ActivateResult < 0) Marshal.ThrowExceptionForHR(handler.ActivateResult);
                if (handler.AudioClient == null)
                    throw new InvalidOperationException("WASAPI process loopback activation returned null IAudioClient.");

                return handler.AudioClient;
            }
            finally
            {
                Marshal.FreeHGlobal(blobMem);
            }
        }

        public static List<AudioEndpointInfo> EnumerateRenderEndpoints()
        {
            var list = new List<AudioEndpointInfo>();
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator));
                if (enumerator.EnumAudioEndpoints(EDataFlow_eRender, DEVICE_STATE_ACTIVE, out collection) < 0 || collection == null)
                    return list;

                uint count;
                collection.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        if (collection.Item(i, out dev) == 0 && dev != null)
                        {
                            string id;
                            dev.GetId(out id);
                            string name = GetDeviceFriendlyName(dev) ?? id;
                            list.Add(new AudioEndpointInfo { Id = id, Name = name });
                        }
                    }
                    finally
                    {
                        if (dev != null) Marshal.ReleaseComObject(dev);
                    }
                }
            }
            catch { }
            finally
            {
                if (collection != null) Marshal.ReleaseComObject(collection);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
            return list;
        }

        public static IMMDevice ResolveRenderDevice(string preferredDeviceId, out string resolvedName)
        {
            resolvedName = "Default";
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator));
            try
            {
                IMMDevice device = null;
                if (!string.IsNullOrWhiteSpace(preferredDeviceId))
                {
                    if (enumerator.GetDevice(preferredDeviceId, out device) == 0 && device != null)
                    {
                        uint state;
                        device.GetState(out state);
                        if ((state & DEVICE_STATE_ACTIVE) != 0)
                        {
                            resolvedName = GetDeviceFriendlyName(device) ?? preferredDeviceId;
                            return device;
                        }
                        Marshal.ReleaseComObject(device);
                        device = null;
                    }
                }

                if (enumerator.GetDefaultAudioEndpoint(EDataFlow_eRender, ERole_eCommunications, out device) == 0 && device != null)
                {
                    resolvedName = GetDeviceFriendlyName(device) ?? "Default Communications";
                    return device;
                }

                if (enumerator.GetDefaultAudioEndpoint(EDataFlow_eRender, ERole_eMultimedia, out device) == 0 && device != null)
                {
                    resolvedName = GetDeviceFriendlyName(device) ?? "Default Playback";
                    return device;
                }

                throw new InvalidOperationException("No active Windows audio playback device found.");
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }

        private static string GetDeviceFriendlyName(IMMDevice device)
        {
            IPropertyStore store = null;
            try
            {
                if (device.OpenPropertyStore(STGM_READ, out store) != 0 || store == null)
                    return null;

                var key = PKEY_Device_FriendlyName;
                PROPVARIANT_RAW pv;
                if (store.GetValue(ref key, out pv) != 0)
                    return null;

                try
                {
                    if (pv.vt == 31 && pv.ptr1 != IntPtr.Zero)
                    {
                        return Marshal.PtrToStringUni(pv.ptr1);
                    }
                }
                finally
                {
                    PropVariantClear(ref pv);
                }
            }
            catch { }
            finally
            {
                if (store != null) Marshal.ReleaseComObject(store);
            }
            return null;
        }
    }
}
