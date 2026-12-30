using System.Runtime.InteropServices;

// Write only to the Steam Streaming Microphone render endpoint. Other apps
// read its capture endpoint. Never fall back to the system speakers.
internal sealed class VirtualMic : IDisposable
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class Enumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void EnumAudioEndpoints(int flow, uint mask, out ICollection devices);
        void GetDefaultAudioEndpoint();
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICollection
    {
        void GetCount(out uint count);
        void Item(uint i, out IDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        void Activate(in Guid iid, uint context, IntPtr options, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        void OpenPropertyStore(int mode, out IProperties properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [StructLayout(LayoutKind.Sequential, Pack=4)]
    readonly struct PropertyKey(Guid format, uint id)
    {
        public readonly Guid Format=format;
        public readonly uint Id=id;
    }
    [StructLayout(LayoutKind.Explicit, Size=24)]
    struct Value
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Text;
        [FieldOffset(8)] public int Length;
        [FieldOffset(16)] public IntPtr Blob;
    }
    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref Value value);
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IProperties
    {
        void GetCount();
        void GetAt();
        void GetValue(in PropertyKey key, out Value value);
    }
    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IRender
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    internal const string Steam="Steam Streaming Microphone";
    internal record Route(string RenderId,string InputId,string InputName);
    static string Read(IProperties props, string guid, uint id)
    {
        props.GetValue(new PropertyKey(new Guid(guid),id),out var value);
        try { return value.Type==31 ? Marshal.PtrToStringUni(value.Text)??"" : ""; }
        finally { PropVariantClear(ref value); }
    }
    static (string Id,string Name)? FindActive(IDevices devices,int flow)
    {
        devices.EnumAudioEndpoints(flow,1,out var list); // DEVICE_STATE_ACTIVE
        try {
            list.GetCount(out uint count);
            for(uint i=0;i<count;i++){
                list.Item(i,out var device);
                try {
                    device.OpenPropertyStore(0,out var props);
                    try {
                        string driver=Read(props,"b3f8fa53-0004-438e-9003-51a46e139bfc",6);
                        if(!driver.Equals(Steam,StringComparison.OrdinalIgnoreCase))continue;
                        string name=Read(props,"a45c254e-df1c-4efd-8020-67d146a850e0",14);
                        device.GetId(out string id);
                        return (id,name.Length==0?Steam:name);
                    } finally { Marshal.ReleaseComObject(props); }
                } catch(COMException) { /* Endpoint was removed. */ }
                finally { Marshal.ReleaseComObject(device); }
            }
        } finally { Marshal.ReleaseComObject(list); }
        return null;
    }
    internal static Route? Find()
    {
        var devices=(IDevices)new Enumerator();
        try {
            if(FindActive(devices,0) is { } output && FindActive(devices,1) is { } input)
                return new(output.Id,input.Id,input.Name);
            return null;
        } finally { Marshal.ReleaseComObject(devices); }
    }

    // Steam forwards the raw stream, including the channel layout. Its render
    // and capture defaults can differ. Match the capture device's PCM format
    // on the render side without changing either Windows default.
    static Capture.Wave InputFormat(IDevices devices,string id)
    {
        devices.GetDevice(id,out var input);
        try {
            input.OpenPropertyStore(0,out var props);
            try {
                props.GetValue(new PropertyKey(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"),0),out var value);
                try {
                    if(value.Type==65 && value.Length>=Marshal.SizeOf<Capture.Wave>()){
                        var f=Marshal.PtrToStructure<Capture.Wave>(value.Blob);
                        if(f.code==0xfffe && f.extra==22 && f.subtype==new Guid("00000001-0000-0010-8000-00AA00389B71")
                           && f.channels is 1 or 2 && f.bits is 16 or 32 && f.align==f.channels*f.bits/8
                           && f.rate is 44100 or 48000) return f;
                    }
                    throw new NotSupportedException("请将 Steam 麦克风设为 44.1 或 48 kHz PCM。");
                } finally { PropVariantClear(ref value); }
            } finally { Marshal.ReleaseComObject(props); }
        } finally { Marshal.ReleaseComObject(input); }
    }

    readonly Capture.IAudioClient client;
    readonly IRender render;
    readonly uint capacity;
    readonly Capture.Wave format;
    bool started;
    internal VirtualMic(Route route)
    {
        var devices=(IDevices)new Enumerator();
        try {
            format=InputFormat(devices,route.InputId);
            devices.GetDevice(route.RenderId,out var device);
            try {
                device.Activate(typeof(Capture.IAudioClient).GUID,23,IntPtr.Zero,out var instance);
                client=(Capture.IAudioClient)instance;
            } finally { Marshal.ReleaseComObject(device); }
        } finally { Marshal.ReleaseComObject(devices); }
        try {
            client.Initialize(1,0,1000000,100000,ref format,IntPtr.Zero);
            client.GetBufferSize(out capacity);
            client.GetService(typeof(IRender).GUID,out var service);
            render=(IRender)service;
        } catch { Marshal.ReleaseComObject(client); throw; }
    }
    // Keep a small cushion for Wi-Fi jitter. Never wait on a full device queue
    // in the UDP receive loop, or a slow device would stall playback feedback.
    internal unsafe void Write(ReadOnlySpan<byte> pcm, bool gap)
    {
        uint block=(uint)format.rate/100;
        client.GetCurrentPadding(out uint queued);
        if(queued>6*block || queued+block>capacity)return;
        uint silence=queued==0 ? 2*block : gap && queued<3*block ? block : 0;
        uint count=Math.Min(capacity-queued,block+silence);
        render.GetBuffer(count,out var data);
        var buffer=new Span<byte>((void*)data,(int)count*format.align);
        int offset=(int)(count-block)*format.align;
        buffer[..offset].Clear();
        MicPcm.Convert(pcm,buffer[offset..],format.rate,format.channels,format.bits);
        render.ReleaseBuffer(count,0);
        if(!started){client.Start();started=true;}
    }
    public void Dispose()
    {
        if(started)try{client.Stop();}catch(COMException){}
        Marshal.ReleaseComObject(render);
        Marshal.ReleaseComObject(client);
    }
}
