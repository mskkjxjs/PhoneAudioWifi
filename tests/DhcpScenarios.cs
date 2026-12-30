using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
using System.Diagnostics;

// This project uses only loopback addresses and synthetic samples. Neither the
// installed app's key nor Windows network settings are read or changed.
internal static class Capture {
    public delegate void OnSamples(ReadOnlySpan<byte> pcm);
    public static void Run(CancellationToken stop, OnSamples onBlock, Func<bool> paused) {
        var sample=new byte[1920];sample[0]=sample[2]=8;
        while(!stop.WaitHandle.WaitOne(10) && !paused())onBlock(sample);
    }
}

// A real device must never be opened by these tests.
internal sealed class VirtualMic : IDisposable {
    internal record Route(string InputName);
    public static bool Available=true;
    public static Route? Find()=>Available?new("test"):null;
    public static int Writes,Invalid,Closed;
    public VirtualMic(Route route){}
    public void Write(ReadOnlySpan<byte> pcm,bool gap){
        if(pcm.Length!=960 || ReadInt16LittleEndian(pcm)!=-12000)Interlocked.Increment(ref Invalid);
        Interlocked.Increment(ref Writes);
    }
    public void Dispose()=>Interlocked.Increment(ref Closed);
}

internal static class DhcpScenarios {
    internal static volatile Discovery.Lan[] Links=[];
    static readonly byte[] Key=RandomNumberGenerator.GetBytes(32);
    static readonly Bridge Sender=new();
    sealed class TestPhone:IDisposable {
        readonly Socket discovery,unicast,media;
        readonly IPAddress pc;
        readonly CancellationTokenSource quit=new();
        public readonly string ip;
        public volatile bool MicEnabled;
        readonly bool modern;
        int micSeq;
        int audio;
        public int Blocks=>Volatile.Read(ref audio);
        readonly Task worker;
        public TestPhone(string source,string target,bool modern=false){
            this.modern=modern;
            ip=target;pc=IPAddress.Parse(source);
            var network=new Discovery.Lan(pc,24);
            discovery=Listen(network.Broadcast,0);
            Discovery.Port=((IPEndPoint)discovery.LocalEndPoint!).Port;
            unicast=Listen(IPAddress.Parse(ip),Discovery.Port);
            media=Listen(IPAddress.Parse(ip),0);
            Discovery.AudioPort=((IPEndPoint)media.LocalEndPoint!).Port;
            worker=Task.Run(Respond);
        }
        static Socket Listen(IPAddress addr,int port){
            var s=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
            s.Bind(new IPEndPoint(addr,port));
            s.IOControl(unchecked((int)0x9800000C),new byte[4],null);
            return s;
        }
        byte[] Reply(AesGcm aes,byte[] msg,EndPoint pc){
            var wire=new byte[msg.Length+28];
            RandomNumberGenerator.Fill(wire.AsSpan(0,12));
            aes.Encrypt(wire.AsSpan(0,12),msg,wire.AsSpan(12,msg.Length),wire.AsSpan(msg.Length+12,16));
            media.SendTo(wire,pc);
            return wire;
        }
        void MicFrames(AesGcm aes,byte[] reply,EndPoint pc,bool enabled){
            var msg=new byte[988];
            reply.AsSpan(4,20).CopyTo(msg.AsSpan(4));
            msg[0]=7;
            WriteInt32BigEndian(msg.AsSpan(24),++micSeq);
            if(enabled)WriteInt16LittleEndian(msg.AsSpan(28),-12000);
            var frame=Reply(aes,msg,pc);
            // Only the first copy, while enabled, may reach the render device.
            media.SendTo(frame,pc);
            WriteInt16LittleEndian(msg.AsSpan(28),1);
            Reply(aes,msg,pc);
            WriteInt32BigEndian(msg.AsSpan(24),micSeq+1);
            msg[12]^=1;Reply(aes,msg,pc);msg[12]^=1;
            msg[4]^=1;Reply(aes,msg,pc);msg[4]^=1;
            WriteInt32BigEndian(msg.AsSpan(20),ReadInt32BigEndian(msg.AsSpan(20))-5000);
            Reply(aes,msg,pc);
            frame[^1]^=1;media.SendTo(frame,pc);
        }
        void Respond(){
            using var aes=new AesGcm(Key,16);
            var wire=new byte[1150];var plain=new byte[988];
            long token=ReadInt64BigEndian(RandomNumberGenerator.GetBytes(8));
            while(!quit.IsCancellationRequested){
                var sockets=new List<Socket>{discovery,unicast,media};
                Socket.Select(sockets,null,null,40000);
                foreach(var s in sockets){
                    EndPoint source=new IPEndPoint(IPAddress.Any,0);
                    int n=s.ReceiveFrom(wire,ref source);
                    if(!((IPEndPoint)source).Address.Equals(pc))continue;
                    if(s!=media){
                        if(n!=49)continue;
                        aes.Decrypt(wire.AsSpan(4,12),wire.AsSpan(16,17),wire.AsSpan(33,16),plain.AsSpan(0,17),"EBD1"u8);
                        if(plain[0]!=1)continue;
                        unicast.SendTo(Discovery.Seal(aes,2,plain.AsSpan(1,16)),source);
                        continue;
                    }
                    if(n!=56 && n!=1016)continue;
                    aes.Decrypt(wire.AsSpan(0,12),wire.AsSpan(12,n-28),wire.AsSpan(n-16,16),plain.AsSpan(0,n-28));
                    if(plain[0]==3)continue;
                    if(plain[0]!=1 && ReadInt64BigEndian(plain.AsSpan(12))!=token)continue;
                    if(plain[0]==2 && n==1016)Interlocked.Increment(ref audio);
                    byte[] msg=new byte[modern?55:54];
                    bool enabled=MicEnabled && (plain[1]&3)==3 && plain[0]!=1;
                    if(modern)msg[54]=(byte)(enabled?1:0);
                    msg[0]=6;msg[1]=(byte)((plain[1]&4)!=0?6:1);msg[3]=4;msg[28]=25;
                    plain.AsSpan(4,8).CopyTo(msg.AsSpan(4));
                    WriteInt64BigEndian(msg.AsSpan(12),token);
                    plain.AsSpan(20,8).CopyTo(msg.AsSpan(20));
                    WriteInt32BigEndian(msg.AsSpan(34),25);
                    Reply(aes,msg,source);
                    if(modern)MicFrames(aes,msg,source,enabled);
                }
            }
        }
        public void Dispose(){
            quit.Cancel();
            try{worker.GetAwaiter().GetResult();}
            finally{unicast.Dispose();discovery.Dispose();media.Dispose();quit.Dispose();}
        }
    }
    static void CheckFormats(){
        var pcm=new byte[960];
        static int Tone(int i,int rate)=>(int)(16000*Math.Sin(2*Math.PI*1000*i/rate));
        for(int i=0;i<480;i++)WriteInt16LittleEndian(pcm.AsSpan(i*2),(short)Tone(i,48000));
        foreach(int rate in new[]{44100,48000})
        foreach(int channels in new[]{1,2})
        foreach(int bits in new[]{16,32}){
            var buffer=new byte[rate/100*channels*bits/8];
            MicPcm.Convert(pcm,buffer,rate,channels,bits);
            for(int i=0;i<buffer.Length*8/bits;i++){
                var sample=buffer.AsSpan(i*bits/8);
                int actual=bits==16?ReadInt16LittleEndian(sample):ReadInt32LittleEndian(sample)>>16;
                if(Math.Abs(actual-Tone(i/channels,rate))>40)
                    throw new Exception($"Incorrect PCM conversion {rate} Hz {channels} ch {bits} bits");
            }
        }
        Console.WriteLine("PASS mic PCM rate, channels and sample width");
    }
    static async Task MicrophoneCase(){
        using var phone=new TestPhone("127.47.0.2","127.47.0.3",true);
        Sender.MicOnly=true;
        Links=[new(IPAddress.Parse("127.47.0.2"),24)];
        async Task Check(string label,Func<bool> ok,int max=4000){
            var time=Stopwatch.StartNew();
            while(!ok() && time.ElapsedMilliseconds<max)await Task.Delay(20);
            if(!ok())throw new Exception($"FAIL {label} {Sender.State} {Sender.Mic}");
            Console.WriteLine("PASS "+label);
        }
        await Check("mic defaults off",()=>Sender.State.Code=="MIC_ONLY" && Sender.Mic.Input=="test",8500);
        await Task.Delay(400);
        if(VirtualMic.Writes!=0 || phone.Blocks!=0)throw new Exception("audio before opt-in");
        phone.MicEnabled=true;
        await Check("mic without playback",()=>Sender.Mic.Live && Sender.Mic.Peak==12000 && VirtualMic.Writes>=3);
        if(phone.Blocks!=0)throw new Exception("captured PC while mic-only");
        Sender.MicOnly=false;
        await Check("duplex",()=>Sender.Mic.Live && phone.Blocks>12);
        phone.MicEnabled=false;
        await Check("release virtual device",()=>!Sender.Mic.Live && VirtualMic.Closed==1);
        int writes=VirtualMic.Writes;
        await Task.Delay(250);
        if(writes!=VirtualMic.Writes || VirtualMic.Invalid!=0)throw new Exception("unexpected microphone audio");
        VirtualMic.Available=false;
        using var missing=new MicReceiver();
        VirtualMic.Available=true;
        if(missing.Ready || missing.Report(true,true).Live)throw new Exception("missing device fallback");
        Console.WriteLine("PASS disabled, duplicate, stale, invalid session and missing device");
    }
    static async Task Case(string label,string local,string remote){
        using var phone=new TestPhone(local,remote);
        var elapsed=Stopwatch.StartNew();
        Links=[new(IPAddress.Parse(local),24)];
        while(elapsed.ElapsedMilliseconds<8500){
            if(Sender.State.Code=="PLAY" && phone.Blocks>=15 && LinkConfig.Endpoint==remote){
                Console.WriteLine($"PASS {label}  {local} -> {remote}  {phone.Blocks} audio frames after {elapsed.ElapsedMilliseconds} ms");return;
            }
            await Task.Delay(30);
        }
        throw new Exception($"FAIL {label}, frames={phone.Blocks} state={Sender.State.Code} detail={Sender.State.Detail}");
    }
    public static async Task Main(){
        CheckFormats();
        using var token=new CancellationTokenSource();
        LinkConfig.Save("127.44.0.90",Convert.ToBase64String(Key));
        await CaseStart();
        async Task CaseStart(){
            var running=Sender.Run(token.Token);
            try{
                await Case("expired cache", "127.44.0.10","127.44.0.20");
                await Case("phone only", "127.44.0.10","127.44.0.21");
                await Case("PC only", "127.44.0.11","127.44.0.21");
                await Case("both and new subnet", "127.45.0.12","127.45.0.22");
                Links=[];
                await Task.Delay(3050);
                if(Sender.State.Code=="PLAY")throw new Exception("stale PLAY while disconnected");
                await Case("offline then rejoin","127.46.0.15","127.46.0.24");
                await MicrophoneCase();
            }finally{
                token.Cancel();await running;
                File.Delete(Path.Combine(LinkConfig.Folder,"link.key"));
                File.Delete(Path.Combine(LinkConfig.Folder,"phone.txt"));
                Directory.Delete(LinkConfig.Folder);
            }
        }
    }
}
