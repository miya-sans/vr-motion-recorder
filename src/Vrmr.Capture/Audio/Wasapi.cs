using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VRMR
{
    /// <summary>
    ///     Windows audio (WASAPI) through COM: output devices, audio clients for loopback capture and playback, and the
    ///     process loopback device that captures one program's sound (Windows 10 build 20348 and later). Every object is
    ///     made and used on one thread, an MTA thread of the caller's.
    /// </summary>
    public static class Wasapi
    {
        public const int ShareModeShared = 0;
        public const uint StreamFlagsLoopback = 0x00020000, StreamFlagsEventCallback = 0x00040000;
        public const uint StreamFlagsAutoConvertPcm = 0x80000000, StreamFlagsSrcDefaultQuality = 0x08000000;
        public const uint BufferFlagsSilent = 0x2;
        public const int FormatPcm = 1, FormatFloat = 3, FormatExtensible = 0xFFFE;
        const uint DeviceStateActive = 1, ClsCtxAll = 23;
        const int DataFlowRender = 0, RoleConsole = 0;
        const string ProcessLoopbackDevice = "VAD\\Process_Loopback";

        static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid CaptureClientId = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        static readonly Guid RenderClientId = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        static PropertyKey _friendlyName = new() { Fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };

        /// <summary>An active output device: its id and the name Windows shows.</summary>
        public readonly record struct Device(string Id, string Name);

        /// <summary>The active output devices, the default one first.</summary>
        public static Device[] OutputDevices()
        {
            var enumerator = Enumerator();
            string defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out var def) == 0)
            {
                def.GetId(out defaultId);
                Marshal.ReleaseComObject(def);
            }

            Check(enumerator.EnumAudioEndpoints(DataFlowRender, DeviceStateActive, out var all), "list devices");
            all.GetCount(out uint count);
            var list = new Device[count];
            int n = 0;
            for (uint i = 0; i < count; i++)
            {
                if (all.Item(i, out var d) != 0) continue;
                d.GetId(out string id);
                var device = new Device(id, FriendlyName(d) ?? id);
                Marshal.ReleaseComObject(d);
                if (id == defaultId && n > 0)
                {
                    Array.Copy(list, 0, list, 1, n);
                    list[0] = device;
                }
                else list[n] = device;

                n++;
            }

            Marshal.ReleaseComObject(all);
            Marshal.ReleaseComObject(enumerator);
            Array.Resize(ref list, n);
            return list;
        }

        /// <summary>An audio client of an output device (null: the default one).</summary>
        public static IAudioClient DeviceClient(string deviceId)
        {
            var enumerator = Enumerator();
            try
            {
                IMMDevice device;
                if (string.IsNullOrEmpty(deviceId))
                    Check(enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device),
                        "find the default output device");
                else Check(enumerator.GetDevice(deviceId, out device), "find the output device");
                var iid = AudioClientId;
                int hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object client);
                Marshal.ReleaseComObject(device);
                Check(hr, "open the output device");
                return (IAudioClient)client;
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }

        /// <summary>An audio client that captures the sound of a process and its child processes.</summary>
        public static IAudioClient ProcessLoopbackClient(int processId)
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS: process loopback, the process, include its tree
            IntPtr pars = Marshal.AllocHGlobal(12);
            IntPtr variant = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
            try
            {
                Marshal.WriteInt32(pars, 0, 1);
                Marshal.WriteInt32(pars, 4, processId);
                Marshal.WriteInt32(pars, 8, 0);
                Marshal.StructureToPtr(new PropVariant { Vt = 65, P1 = 12, P2 = pars }, variant, false); // VT_BLOB
                var handler = new ActivationHandler();
                ActivateAudioInterfaceAsync(ProcessLoopbackDevice, AudioClientId, variant, handler, out var op);
                try
                {
                    if (!handler.Done.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("Windows did not open the program's sound in time.");
                    Check(op.GetActivateResult(out int hr, out object client), "open the program's sound");
                    Check(hr, "open the program's sound");
                    return (IAudioClient)client;
                }
                finally { Marshal.ReleaseComObject(op); }
            }
            finally
            {
                Marshal.FreeHGlobal(variant);
                Marshal.FreeHGlobal(pars);
            }
        }

        /// <summary>The capture service of an initialized client.</summary>
        public static IAudioCaptureClient CaptureService(IAudioClient client)
        {
            var iid = CaptureClientId;
            Check(client.GetService(ref iid, out object service), "start capturing");
            return (IAudioCaptureClient)service;
        }

        /// <summary>The render service of an initialized client.</summary>
        public static IAudioRenderClient RenderService(IAudioClient client)
        {
            var iid = RenderClientId;
            Check(client.GetService(ref iid, out object service), "start playing");
            return (IAudioRenderClient)service;
        }

        /// <summary>A WAVEFORMATEX of interleaved samples (free it with Marshal.FreeHGlobal).</summary>
        public static IntPtr Format(int tag, int rate, int channels, int bits)
        {
            IntPtr p = Marshal.AllocHGlobal(18);
            int block = channels * bits / 8;
            Marshal.WriteInt16(p, 0, (short)tag);
            Marshal.WriteInt16(p, 2, (short)channels);
            Marshal.WriteInt32(p, 4, rate);
            Marshal.WriteInt32(p, 8, rate * block);
            Marshal.WriteInt16(p, 12, (short)block);
            Marshal.WriteInt16(p, 14, (short)bits);
            Marshal.WriteInt16(p, 16, 0);
            return p;
        }

        /// <summary>Reads a WAVEFORMATEX: the rate, channels, bytes per sample and whether the samples are floats.</summary>
        public static SampleFormat ReadFormat(IntPtr format)
        {
            int tag = (ushort)Marshal.ReadInt16(format, 0);
            int bits = (ushort)Marshal.ReadInt16(format, 14);
            if (tag == FormatExtensible && Marshal.ReadInt16(format, 16) >= 22)
                tag = (ushort)Marshal.ReadInt16(format, 24); // the sub-format GUID starts with the format tag
            return new SampleFormat(Marshal.ReadInt32(format, 4), (ushort)Marshal.ReadInt16(format, 2), bits / 8,
                tag == FormatFloat);
        }

        /// <summary>Throws with the Windows error when <paramref name="hr" /> is a failure.</summary>
        public static void Check(int hr, string what)
        {
            if (hr < 0)
                throw new InvalidOperationException(
                    $"Could not {what} (0x{hr:X8}): {Marshal.GetExceptionForHR(hr)?.Message ?? "unknown error"}");
        }

        static IMMDeviceEnumerator Enumerator()
        {
            return (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        }

        static string FriendlyName(IMMDevice device)
        {
            if (device.OpenPropertyStore(0, out var store) != 0) return null;
            try
            {
                if (store.GetValue(ref _friendlyName, out var v) != 0) return null;
                string name = v.Vt == 31 ? Marshal.PtrToStringUni(v.P1) : null; // VT_LPWSTR
                PropVariantClear(ref v);
                return name;
            }
            finally { Marshal.ReleaseComObject(store); }
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation operation);

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pvar);

        /// <summary>A stream's sample format.</summary>
        public readonly record struct SampleFormat(int Rate, int Channels, int BytesPerSample, bool IsFloat)
        {
            public int FrameBytes => Channels * BytesPerSample;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey
        {
            public Guid Fmtid;
            public int Pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropVariant
        {
            public ushort Vt;
            public ushort R1, R2, R3;
            public IntPtr P1;
            public IntPtr P2;
        }

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorComObject { }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint count);

            [PreserveSig]
            int Item(uint index, out IMMDevice device);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object iface);

            [PreserveSig]
            int OpenPropertyStore(uint access, out IPropertyStore properties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint count);

            [PreserveSig]
            int GetAt(uint index, out PropertyKey key);

            [PreserveSig]
            int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig]
            int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
        }

        [ComImport]
        [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig]
            int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        /// <summary>Marks the completion handler as callable from any thread, which the activation requires.</summary>
        [ComImport]
        [Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAgileObject { }

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEventSlim Done = new();

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                Done.Set();
                return 0;
            }
        }
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format,
            IntPtr sessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint frames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint frames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);

        [PreserveSig]
        int GetMixFormat(out IntPtr format);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr handle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition,
            out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint frames);

        [PreserveSig]
        int GetNextPacketSize(out uint frames);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint frames, out IntPtr data);

        [PreserveSig]
        int ReleaseBuffer(uint frames, uint flags);
    }
}
