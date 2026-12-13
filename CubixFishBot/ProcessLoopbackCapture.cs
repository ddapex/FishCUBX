using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace CubixFishBot;

/// <summary>
/// Захват звука только одного процесса (и его дочерних процессов) через
/// WASAPI process loopback.  Windows 11/10 2004+.
/// Discord, Chrome и остальная система в поток не попадают.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    const int SampleRate = 48000;
    const int Channels = 2;
    const int BitsPerSample = 16;
    const int BlockAlign = Channels * BitsPerSample / 8;

    const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    const int COINIT_MULTITHREADED = 0x0;
    const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
    const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;

    public WaveFormat WaveFormat { get; } = new WaveFormat(SampleRate, BitsPerSample, Channels);
    public string LastError { get; private set; } = "";
    public int ProcessId { get; private set; }

    /// <summary>Сырые PCM-байты (16-бит, 48 кГц, стерео).</summary>
    public event Action<byte[], int> DataAvailable;
    public event Action<string> Stopped;

    readonly ManualResetEventSlim _ready = new(false);
    readonly AutoResetEvent _sampleEvent = new(false);
    readonly ManualResetEvent _stopEvent = new(false);

    volatile bool _running;
    Thread _thread;
    byte[] _buffer = new byte[BlockAlign * 4800];

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WAVEFORMATEX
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
    struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;
        public int TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint blobSize;
        [FieldOffset(16)] public IntPtr blobData;
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint numBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint numPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatchFormat);

        [PreserveSig]
        int GetMixFormat(out IntPtr deviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid serviceId,
            [MarshalAs(UnmanagedType.Interface)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint numFrames, out uint flags,
            out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFrames);

        [PreserveSig]
        int GetNextPacketSize(out uint numFrames);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult,
            [MarshalAs(UnmanagedType.Interface)] out object activatedInterface);
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted([MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int ActivateHr = unchecked((int)0x80004005);
        public IAudioClient Client;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                int outer = operation.GetActivateResult(out int hr, out object iface);
                ActivateHr = outer < 0 ? outer : hr;
                if (ActivateHr >= 0 && iface != null)
                    Client = iface as IAudioClient;
                if (ActivateHr >= 0 && Client == null)
                    ActivateHr = unchecked((int)0x80004002); // E_NOINTERFACE
            }
            catch (Exception ex)
            {
                ActivateHr = ex.HResult;
                Client = null;
            }
            finally
            {
                Done.Set();
            }
            return 0;
        }
    }

    [DllImport("Mmdevapi.dll")]
    static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid iid,
        ref PROPVARIANT activationParams,
        [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [DllImport("ole32.dll")]
    static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [DllImport("ole32.dll")]
    static extern void CoUninitialize();

    public bool Start(int processId)
    {
        if (_running) return true;
        if (processId <= 0)
        {
            LastError = "не задан PID Minecraft";
            return false;
        }

        ProcessId = processId;
        LastError = "";
        _ready.Reset();
        _stopEvent.Reset();
        _thread = new Thread(() => CaptureThread(processId))
        {
            IsBackground = true,
            Name = "Minecraft audio capture"
        };
        _thread.Start();

        if (!_ready.Wait(5000))
        {
            LastError = "таймаут активации process loopback";
            return false;
        }
        return _running;
    }

    void CaptureThread(int processId)
    {
        IAudioClient client = null;
        IAudioCaptureClient captureClient = null;
        int coHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        bool coInitialized = coHr >= 0;
        bool setupDone = false;
        bool started = false;
        IntPtr formatPtr = IntPtr.Zero;

        try
        {
            if (coHr < 0 && coHr != RPC_E_CHANGED_MODE)
                throw new COMException($"CoInitializeEx 0x{coHr:X8}", coHr);

            var handler = new ActivationHandler();
            var activation = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                TargetProcessId = processId,
                ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            };
            IntPtr activationPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>());
            try
            {
                Marshal.StructureToPtr(activation, activationPtr, false);
                var prop = new PROPVARIANT
                {
                    vt = 65, // VT_BLOB
                    blobSize = (uint)Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>(),
                    blobData = activationPtr
                };
                Guid iid = typeof(IAudioClient).GUID;
                int hr = ActivateAudioInterfaceAsync(
                    VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, ref prop, handler, out var asyncOp);
                if (hr < 0)
                    throw new COMException($"ActivateAudioInterfaceAsync 0x{hr:X8}", hr);

                if (!handler.Done.Wait(4000))
                    throw new TimeoutException("активация аудио не завершилась за 4 с");
                if (handler.ActivateHr < 0)
                    throw new COMException($"активация 0x{handler.ActivateHr:X8}", handler.ActivateHr);

                client = handler.Client;
                if (asyncOp != null)
                {
                    try { Marshal.ReleaseComObject(asyncOp); } catch { }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(activationPtr);
            }

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = SampleRate * BlockAlign,
                nBlockAlign = BlockAlign,
                wBitsPerSample = BitsPerSample,
                cbSize = 0
            };
            formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            Marshal.StructureToPtr(fmt, formatPtr, false);

            uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK
                       | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                       | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                       | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            int initHr = client.Initialize(0 /* shared */, flags, 200000, 0, formatPtr, IntPtr.Zero);
            if (initHr < 0)
                throw new COMException($"IAudioClient.Initialize 0x{initHr:X8}", initHr);

            int evtHr = client.SetEventHandle(_sampleEvent.SafeWaitHandle.DangerousGetHandle());
            if (evtHr < 0)
                throw new COMException($"SetEventHandle 0x{evtHr:X8}", evtHr);

            Guid captureIid = typeof(IAudioCaptureClient).GUID;
            int svcHr = client.GetService(ref captureIid, out object svc);
            if (svcHr < 0)
                throw new COMException($"GetService 0x{svcHr:X8}", svcHr);
            captureClient = svc as IAudioCaptureClient;
            if (captureClient == null)
                throw new InvalidOperationException("IAudioCaptureClient не получен");

            int startHr = client.Start();
            if (startHr < 0)
                throw new COMException($"IAudioClient.Start 0x{startHr:X8}", startHr);

            setupDone = true;
            started = true;
            _running = true;
            _ready.Set();

            while (_running)
            {
                int wait = WaitHandle.WaitAny(new WaitHandle[] { _sampleEvent, _stopEvent }, 200);
                if (wait == 1 || !_running) break;
                if (wait == 0) Drain(captureClient);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            if (started) Stopped?.Invoke(ex.Message);
        }
        finally
        {
            _running = false;
            try { client?.Stop(); } catch { }
            if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
            if (captureClient != null)
            {
                try { Marshal.ReleaseComObject(captureClient); } catch { }
            }
            if (client != null)
            {
                try { Marshal.ReleaseComObject(client); } catch { }
            }
            if (coInitialized) CoUninitialize();
            if (!setupDone)
            {
                try { _ready.Set(); } catch { }
            }
        }
    }

    void Drain(IAudioCaptureClient captureClient)
    {
        while (_running)
        {
            int hr = captureClient.GetNextPacketSize(out uint packetFrames);
            if (hr < 0) throw new COMException($"GetNextPacketSize 0x{hr:X8}", hr);
            if (packetFrames == 0) return;

            hr = captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags,
                out _, out _);
            if (hr < 0) throw new COMException($"GetBuffer 0x{hr:X8}", hr);
            if (frames == 0)
            {
                captureClient.ReleaseBuffer(0);
                return;
            }

            int bytes = checked((int)frames * BlockAlign);
            if (_buffer.Length < bytes) _buffer = new byte[bytes];

            bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
            if (silent || data == IntPtr.Zero)
                Array.Clear(_buffer, 0, bytes);
            else
                Marshal.Copy(data, _buffer, 0, bytes);

            int releaseHr = captureClient.ReleaseBuffer(frames);
            if (releaseHr < 0) throw new COMException($"ReleaseBuffer 0x{releaseHr:X8}", releaseHr);

            if (_running && bytes > 0)
            {
                try { DataAvailable?.Invoke(_buffer, bytes); }
                catch { }
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _stopEvent.Set(); } catch { }
        var thread = _thread;
        if (thread != null && thread.IsAlive)
        {
            try { thread.Join(2000); } catch { }
        }
    }

    public void Dispose()
    {
        Stop();
        // Если поток завис внутри COM, не трогаем его события: лучше
        // утечка маленьких handles, чем ObjectDisposedException в фоне.
        if (_thread == null || !_thread.IsAlive)
        {
            _thread = null;
            try { _ready.Dispose(); } catch { }
            try { _sampleEvent.Dispose(); } catch { }
            try { _stopEvent.Dispose(); } catch { }
        }
    }
}
