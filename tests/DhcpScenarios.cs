using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
using System.Diagnostics;

// This project uses only loopback addresses and synthetic samples. Neither the
// installed app's key nor Windows network settings are read or changed.
internal static class Capture {
    public delegate void OnSamples(ReadOnlySpan<byte> pcm);
    public static void Run(CancellationToken stop, OnSamples onBlock) {
        var sample=new byte[1920];sample[0]=sample[2]=8;
        while(!stop.WaitHandle.WaitOne(10))onBlock(sample);
    }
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
        int audio;
        public int Blocks=>Volatile.Read(ref audio);
        readonly Task worker;
        public TestPhone(string source,string target){
            ip=target;pc=IPAddress.Parse(source);
            var network=new Discovery.Lan(pc,24);
            discovery=Listen(network.Broadcast,39853);
            unicast=Listen(IPAddress.Parse(ip),39853);
            media=Listen(IPAddress.Parse(ip),39852);
            worker=Task.Run(Respond);
        }
        static Socket Listen(IPAddress addr,int port){
            var s=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
            s.Bind(new IPEndPoint(addr,port));
            s.IOControl(unchecked((int)0x9800000C),new byte[4],null);
            return s;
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
                    byte[] msg=new byte[54],packet=new byte[82];
                    msg[0]=6;msg[1]=1;msg[3]=4;msg[28]=25;
                    plain.AsSpan(4,8).CopyTo(msg.AsSpan(4));
                    WriteInt64BigEndian(msg.AsSpan(12),token);
                    plain.AsSpan(20,8).CopyTo(msg.AsSpan(20));
                    WriteInt32BigEndian(msg.AsSpan(34),25);
                    RandomNumberGenerator.Fill(packet.AsSpan(0,12));
                    aes.Encrypt(packet.AsSpan(0,12),msg,packet.AsSpan(12,54),packet.AsSpan(66,16));
                    media.SendTo(packet,source);
                }
            }
        }
        public void Dispose(){
            quit.Cancel();
            try{worker.GetAwaiter().GetResult();}
            finally{unicast.Dispose();discovery.Dispose();media.Dispose();quit.Dispose();}
        }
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
            }finally{
                token.Cancel();await running;
                File.Delete(Path.Combine(LinkConfig.Folder,"link.key"));
                File.Delete(Path.Combine(LinkConfig.Folder,"phone.txt"));
                Directory.Delete(LinkConfig.Folder);
            }
        }
    }
}