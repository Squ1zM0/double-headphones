using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioBridge
{
    internal interface ITap : IDisposable
    {
        WaveFormat WaveFormat { get; }
        event Action<byte[], int> Data;
        void Start();
        void Stop();
    }

    internal sealed class WasapiTap : ITap
    {
        private readonly WasapiLoopbackCapture cap;
        public event Action<byte[], int> Data;

        public WasapiTap(MMDevice device)
        {
            cap = new WasapiLoopbackCapture(device);
            cap.DataAvailable += (s, e) => Data?.Invoke(e.Buffer, e.BytesRecorded);
        }

        public WaveFormat WaveFormat => cap.WaveFormat;
        public void Start() => cap.StartRecording();
        public void Stop() { try { cap.StopRecording(); } catch { } }
        public void Dispose() { Stop(); cap.Dispose(); }
    }

    /// <summary>
    /// System-wide tap using the Windows process-loopback API (no virtual cable, no driver).
    /// Captures the engine mix excluding (or including) a target process tree.
    /// </summary>
    internal sealed class ProcessTap : ITap
    {
        private const string VirtualDeviceProcessLoopback = @"VAD\Process_Loopback";
        private const int AudclntStreamFlagsLoopback = 0x00020000;
        private const int AudclntShareModeShared = 0;
        private const int ActivationTypeProcessLoopback = 1;
        private const int ModeExcludeTargetProcessTree = 1;
        private const int ModeIncludeTargetProcessTree = 0;
        private const ushort VtBlob = 65;

        private static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IidAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

        private IAudioClientRaw client;
        private IAudioCaptureClientRaw capture;
        private Thread worker;
        private volatile bool running;
        private int blockAlign;

        public WaveFormat WaveFormat { get; } = new WaveFormat(48000, 32, 2);
        public event Action<byte[], int> Data;

        public ProcessTap(int targetPid, bool exclude)
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 3,
                nChannels = 2,
                nSamplesPerSec = 48000,
                nAvgBytesPerSec = 48000 * 2 * 4,
                nBlockAlign = 8,
                wBitsPerSample = 32,
                cbSize = 0
            };
            blockAlign = fmt.nBlockAlign;

            var p = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = ActivationTypeProcessLoopback,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = (uint)targetPid,
                    ProcessLoopbackMode = exclude ? ModeExcludeTargetProcessTree : ModeIncludeTargetProcessTree
                }
            };
            int size = Marshal.SizeOf(typeof(AUDIOCLIENT_ACTIVATION_PARAMS));
            IntPtr pParams = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(p, pParams, false);
            var prop = new PROPVARIANT { vt = VtBlob, blob = new BLOB { cbSize = (uint)size, pBlobData = pParams } };

            var handler = new Handler();
            Guid iidClient = IidAudioClient;
            ActivateAudioInterfaceAsync(VirtualDeviceProcessLoopback, ref iidClient, ref prop, handler, out _);
            if (!handler.Done.Wait(5000)) throw new TimeoutException("process loopback activation timed out");
            if (handler.Hr != 0 || handler.Iface == null) throw new COMException("process loopback activation failed", handler.Hr);

            client = (IAudioClientRaw)handler.Iface;

            IntPtr pFmt = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WAVEFORMATEX)));
            Marshal.StructureToPtr(fmt, pFmt, false);
            try
            {
                int hr = client.Initialize(AudclntShareModeShared, AudclntStreamFlagsLoopback, 0, 0, pFmt, IntPtr.Zero);
                if (hr != 0) throw new COMException("IAudioClient.Initialize failed", hr);
            }
            finally
            {
                Marshal.FreeHGlobal(pFmt);
                Marshal.FreeHGlobal(pParams);
            }

            Guid iid = IidAudioCaptureClient;
            int hr2 = client.GetService(ref iid, out IntPtr svc);
            if (hr2 != 0) throw new COMException("GetService(IAudioCaptureClient) failed", hr2);
            capture = (IAudioCaptureClientRaw)Marshal.GetObjectForIUnknown(svc);
            Marshal.Release(svc);
        }

        public void Start()
        {
            running = true;
            client.Start();
            worker = new Thread(Loop) { IsBackground = true };
            worker.Start();
        }

        private void Loop()
        {
            while (running)
            {
                try
                {
                    capture.GetNextPacketSize(out uint frames);
                    while (frames > 0 && running)
                    {
                        int hr = capture.GetBuffer(out IntPtr data, out uint got, out uint flags, out _, out _);
                        if (hr == 0 && got > 0)
                        {
                            int bytes = (int)got * blockAlign;
                            var arr = new byte[bytes];
                            const uint silent = 2;
                            if ((flags & silent) == 0 && data != IntPtr.Zero) Marshal.Copy(data, arr, 0, bytes);
                            Data?.Invoke(arr, bytes);
                        }
                        if (hr == 0) capture.ReleaseBuffer(got);
                        capture.GetNextPacketSize(out frames);
                    }
                }
                catch { }
                Thread.Sleep(3);
            }
        }

        public void Stop()
        {
            running = false;
            try { client?.Stop(); } catch { }
            try { worker?.Join(500); } catch { }
        }

        public void Dispose() { Stop(); }

        // ---- interop ----

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        private sealed class Handler : IActivateAudioInterfaceCompletionHandler
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public int Hr;
            public object Iface;

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
            {
                try { op.GetActivateResult(out Hr, out Iface); }
                catch (Exception ex) { Hr = ex.HResult; }
                Done.Set();
            }
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClientRaw
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint padding);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long def, out long min);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid riid, out IntPtr service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClientRaw
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public int ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public int ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLOB
        {
            public uint cbSize;
            public IntPtr pBlobData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort r1;
            public ushort r2;
            public ushort r3;
            public BLOB blob;
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [In] ref Guid riid,
            [In] ref PROPVARIANT activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);
    }
}

