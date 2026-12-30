using System.Runtime.InteropServices;

// Owned by the session's UDP receive thread. Mic frames have their own
// sequence space and never count as a playback acknowledgement or keepalive.
internal sealed class MicReceiver : IDisposable
{
    readonly VirtualMic.Route? route;
    VirtualMic? output;
    string error="";
    bool enabled;
    int last,peak;
    internal bool Ready => route!=null && error.Length==0;
    internal string InputName => route?.InputName??"";
    internal MicReceiver()
    {
        try {
            route=VirtualMic.Find();
            if(route==null)error="未检测到 Steam 虚拟麦克风，请查看「连接设置」。";
        } catch(Exception ex) when(ex is COMException or UnauthorizedAccessException) {
            error="无法读取 Windows 音频设备。";
        }
    }
    internal MicState Report(bool supported,bool active)
    {
        enabled=supported && active && Ready;
        if(!enabled)Dispose();
        var state=new MicState(InputName,supported?error:"请更新手机端以使用麦克风。",
            enabled && output!=null,enabled?peak:0);
        peak=0;
        return state;
    }
    internal void Accept(int seq,ReadOnlySpan<byte> pcm)
    {
        if(!enabled || !Ready || seq-last<=0 || pcm.Length!=960)return;
        try {
            output??=new VirtualMic(route!);
            output.Write(pcm,last!=0 && seq-last>1);
            last=seq;
            foreach(short v in MemoryMarshal.Cast<byte,short>(pcm))peak=Math.Max(peak,Math.Abs((int)v));
        } catch(Exception ex) when(ex is COMException or NotSupportedException or UnauthorizedAccessException){
            error=ex is NotSupportedException ? ex.Message : "虚拟麦克风不可用，请检查设备后重新连接。";
            Dispose();
        }
    }
    public void Dispose(){output?.Dispose();output=null;}
}

// One 10 ms frame at 48 kHz converts to exactly 441 or 480 output samples
// per channel. Keep the signed PCM value in the high bits of 32-bit samples.
internal static class MicPcm
{
    internal static void Convert(ReadOnlySpan<byte> pcm,Span<byte> buffer,int rate,int channels,int bits)
    {
        if(rate==48000 && channels==1 && bits==16){pcm.CopyTo(buffer);return;}
        var src=MemoryMarshal.Cast<byte,short>(pcm);
        var dst=MemoryMarshal.Cast<byte,short>(buffer);
        int samples=rate/100, pos=0;
        for(int i=0;i<samples;i++){
            int index=i*480/samples, fraction=i*480%samples;
            short value=(short)(src[index]+(src[Math.Min(479,index+1)]-src[index])*fraction/samples);
            for(int ch=0;ch<channels;ch++){
                if(bits==32)dst[pos++]=0;
                dst[pos++]=value;
            }
        }
    }
}
