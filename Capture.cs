using System.Runtime.InteropServices;

// Windows 11 process loopback, shared-mode PCM. Endpoint mute is downstream of this tap.
internal static class Capture
{
    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAsyncOperation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }
    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICompletion
    {
        [PreserveSig] int ActivateCompleted(IAsyncOperation operation);
    }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Completion : ICompletion
    {
        public readonly TaskCompletionSource<object> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActivateCompleted(IAsyncOperation op)
        {
            try
            {
                op.GetActivateResult(out int hr, out object value);
                Marshal.ThrowExceptionForHR(hr);
                Done.TrySetResult(value);
            }
            catch (Exception e) { Done.TrySetException(e); }
            return 0;
        }
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        void Initialize(int shareMode, uint flags, long duration, long period, ref Wave fmt, IntPtr session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        void IsFormatSupported();
        void GetMixFormat();
        void GetDevicePeriod();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr ev);
        void GetService(in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }
    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCapture
    {
        void GetBuffer(out IntPtr audio, out int frames, out uint flags, IntPtr devicePos, IntPtr qpc);
        void ReleaseBuffer(int frames);
        void GetNextPacketSize(out uint frames);
    }
    [StructLayout(LayoutKind.Sequential, Pack=2)]
    internal struct Wave
    {
        public ushort code, channels;
        public int rate, bytesPerSec;
        public ushort align, bits, extra;
        // WAVEFORMATEXTENSIBLE when code == 0xfffe and extra == 22.
        public ushort validBits;
        public uint channelMask;
        public Guid subtype;
    }
    [StructLayout(LayoutKind.Explicit, Size=24)]
    struct Variant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint count;
        [FieldOffset(16)] public IntPtr data;
    }
    [DllImport("Mmdevapi.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int ActivateAudioInterfaceAsync(string path, in Guid iid, ref Variant options,
        ICompletion handler, out IAsyncOperation operation);

    static unsafe IAudioClient Open()
    {
        // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, PID, EXCLUDE_TARGET_PROCESS_TREE
        int* p = stackalloc int[] { 1, Environment.ProcessId, 1 };
        var options = new Variant { vt=65, count=12, data=(IntPtr)p };
        var handler = new Completion();
        Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback",
            typeof(IAudioClient).GUID, ref options, handler, out var op));
        try { return (IAudioClient)handler.Done.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        finally { GC.KeepAlive(handler); Marshal.ReleaseComObject(op); }
    }

    public delegate void OnSamples(ReadOnlySpan<byte> pcm);
    // Invoke on a dedicated MTA thread. The span belongs to WASAPI until this callback returns.
    public static unsafe void Run(CancellationToken cancel, OnSamples consume, Func<bool> paused)
    {
        using var ready = new AutoResetEvent(false);
        var waits = new[] { cancel.WaitHandle, ready };
        IAudioClient client = Open();
        IAudioCapture? capture = null;
        bool started = false;
        try
        {
            Wave format = new() { code=1, channels=2, rate=48000, bytesPerSec=192000, align=4, bits=16 };
            const uint loopback = 0x20000, eventDriven = 0x40000, autoConvert = 0x80000000;
            client.Initialize(0, loopback | eventDriven | autoConvert, 300000, 0, ref format, IntPtr.Zero);
            client.GetService(typeof(IAudioCapture).GUID, out var service);
            capture = (IAudioCapture)service;
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            client.Start();
            started = true;
            byte[] silence = new byte[19200];
            while (!paused())
            {
                int wake=WaitHandle.WaitAny(waits,160);
                if(wake==0) break;
                if(wake==WaitHandle.WaitTimeout){consume([]);continue;}
                while (!cancel.IsCancellationRequested && !paused())
                {
                    capture.GetNextPacketSize(out uint available);
                    if (available == 0) break;
                    capture.GetBuffer(out var data, out int frames, out uint flags, IntPtr.Zero, IntPtr.Zero);
                    try
                    {
                        if ((flags & 2) == 0 && data != IntPtr.Zero)
                            consume(new ReadOnlySpan<byte>((void*)data, frames * 4));
                        else
                        {
                            if (frames * 4 > silence.Length) silence = new byte[frames * 4];
                            consume(silence.AsSpan(0, frames * 4));
                        }
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
            }
        }
        finally
        {
            if (started) try { client.Stop(); } catch (COMException) { }
            if (capture != null) Marshal.ReleaseComObject(capture);
            Marshal.ReleaseComObject(client);
        }
    }
}
