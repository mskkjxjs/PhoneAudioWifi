using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class LinkConfig
{
#if LAN_TEST
    public static readonly string Folder = Directory.CreateTempSubdirectory("earbridge-test-").FullName;
#else
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PhoneAudioWifi");
#endif
    static readonly string IpFile=Path.Combine(Folder,"phone.txt");
    static readonly string KeyFile=Path.Combine(Folder,"link.key");
    static readonly string OnlyFile=Path.Combine(Folder,"mic-only.txt");
    public static bool MicOnly => File.Exists(OnlyFile);
    public static void SetMicOnly(bool enabled) {
        Directory.CreateDirectory(Folder);
        if(enabled)File.WriteAllText(OnlyFile,"1");else File.Delete(OnlyFile);
    }
    public static string Endpoint => File.Exists(IpFile) ? File.ReadAllText(IpFile).Trim() : "";
    public static byte[] Secret => File.Exists(KeyFile)? Convert.FromBase64String(File.ReadAllText(KeyFile).Trim()):[];
    public static bool Local(string s) {
        if (!IPAddress.TryParse(s,out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork)return false;
        byte[] a=ip.GetAddressBytes();
        return a[0]==10 || (a[0]==192 && a[1]==168) || (a[0]==172 && a[1]>=16 && a[1]<=31)
            || Discovery.Interfaces().Any(lan=>lan.Contains(ip));
    }
    static readonly object Gate=new();
    public static void Remember(string ip,string expected) {
        if(ip==expected)return;
        lock(Gate){
            try {
                if(Endpoint!=expected)return; // settings may have changed while the request was in flight
                Directory.CreateDirectory(Folder);
                File.WriteAllText(IpFile+".new",ip);
                File.Move(IpFile+".new",IpFile,true);
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    public static void Save(string address,string key) {
        Directory.CreateDirectory(Folder);
        if(key.Length>0) {
            if(Convert.FromBase64String(key).Length!=32)throw new FormatException();
            File.WriteAllText(KeyFile,key);
        } else if(Secret.Length!=32) throw new FormatException();
        lock(Gate)File.WriteAllText(IpFile,address);
    }
}
internal record MonitorState(string Code,string Link="",string Detail="",int Type=0,int Volume=0,int Max=0,int Peak=0,
    int Buffer=0,int Rtt=0,int Lost=0,int Glitches=0,int Drops=0);
internal record MicState(string Input="",string Error="",bool Live=false,int Peak=0);
internal sealed class Bridge
{
    public volatile MonitorState State=new("OFF");
    public volatile MicState Mic=new();
    public volatile bool MicOnly;
    public volatile int Gain=75;
    public int Beep;
    static int Tick => unchecked((int)(Stopwatch.GetTimestamp()*(1000.0/Stopwatch.Frequency)));
    public async Task Run(CancellationToken stop)
    {
        while(!stop.IsCancellationRequested)
        {
            try {
                Mic=new();
                string ip=LinkConfig.Endpoint;
                byte[] key=LinkConfig.Secret;
                if(key.Length!=32) State=new("KEY");
                else {
                    State=new("SEARCH",ip);
                    var route=await Discovery.Find(key,ip,stop);
                    if(route==null)State=new("RETRY",ip);
                    else {
                        using var session=new Session(this,key,route,ip);
                        await session.Start(stop);
                    }
                }
            }
            catch(Exception e) when(!stop.IsCancellationRequested) {State=new("RETRY",Detail:e.Message);}
            catch(Exception) when(stop.IsCancellationRequested){break;}
            if(!stop.IsCancellationRequested)try{await Task.Delay(480,stop);}catch(OperationCanceledException){break;}
        }
        State=new("OFF");
        Mic=new();
    }
    // All packets are AES-GCM authenticated, with a fresh 96-bit nonce.
    // The receiver creates a new session ID after inactivity. Out-of-date audio isn't repeated.
    sealed class Session: IDisposable
    {
        readonly Bridge app;
        readonly Socket udp=new(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
        readonly AesGcm enc,dec;
        readonly long client=ReadInt64BigEndian(RandomNumberGenerator.GetBytes(8));
        readonly byte[] data=new byte[988],wire=new byte[1016];
        readonly string ip,saved;
        readonly IPAddress local;
        int changed;
        volatile bool micReady;
        long server;
        int seq,lastReply,lastRx,code,lastProbe;
        int tone=-1,fill;
        float scale;
        double position=1, step=1;
        int previous;
        int profile=-1, lastUnder, lastShort, boost, nextDecay;
        double average;
        bool audible;
        public Session(Bridge bridge,byte[] key,Discovery.Route route,string hint){
            app=bridge;ip=route.Phone.ToString();saved=hint;local=route.Local;scale=app.Gain/100f;
            enc=new(key,16);dec=new(key,16);
            udp.SendTimeout=120;udp.ReceiveTimeout=250;udp.ReceiveBufferSize=65536;
            udp.IOControl(unchecked((int)0x9800000C),new byte[4],null);
            udp.Bind(new IPEndPoint(local,0));
            udp.Connect(new IPEndPoint(route.Phone,Discovery.AudioPort));
        }
        void NetworkChanged(object? sender,EventArgs e)=>Interlocked.Exchange(ref changed,1);
        void Send(byte op,int length=0){
            data[0]=op;
            // Flags: understands mic feedback, has virtual input, skip playback.
            data[1]=(byte)(1 | (micReady?2:0) | (app.MicOnly?4:0));
            WriteInt64BigEndian(data.AsSpan(4),client);
            WriteInt64BigEndian(data.AsSpan(12),Interlocked.Read(ref server));
            WriteInt32BigEndian(data.AsSpan(20),Tick);
            WriteInt32BigEndian(data.AsSpan(24),++seq);
            int n=length+28;
            RandomNumberGenerator.Fill(wire.AsSpan(0,12));
            enc.Encrypt(wire.AsSpan(0,12),data.AsSpan(0,n),wire.AsSpan(12,n),wire.AsSpan(n+12,16));
            udp.Send(wire,0,n+28,SocketFlags.None);
        }
        // The PC and the phone have separate audio clocks. Correct slow drift
        // with a bounded adjustment. A brief underrun only adds a few ms.
        void Tune(int mode,int queued,int underruns,int shortWrites){
            int now=Tick;
            if(mode!=profile){
                profile=mode;average=queued;boost=0;lastUnder=underruns;lastShort=shortWrites;
                nextDecay=now+12000;
                Volatile.Write(ref step,1.0);
                return;
            }
            if(underruns>lastUnder){
                boost=Math.Min(7,boost+3);nextDecay=now+15000;
            } else if(shortWrites>lastShort){
                boost=Math.Max(0,boost-3);
            } else if(now-nextDecay>=0){
                boost=Math.Max(0,boost-1);nextDecay=now+6000;
            }
            lastUnder=underruns;lastShort=shortWrites;
            average+=(queued-average)*0.27;
            double goal=(mode==2?63:mode==1?26:23)+boost;
            double error=average-goal;
            double correction=Math.Abs(error)<1.5?0:Math.Clamp(error*0.00055,-0.004,0.004);
            Volatile.Write(ref step,1.0+correction);
        }
        void Handle(CancellationToken stop){
            byte[] packet=new byte[1016],p=new byte[988];
            string[] names=["视频","通话音质","稳定"];
            string[] states=["WARM","PLAY","WAIT","CALL","WARM","NO_SCO","MIC_ONLY"];
            using var mic=new MicReceiver();
            micReady=mic.Ready;
            bool confirmed=false;
            while(!stop.IsCancellationRequested){
                // Do not keep sending to a stale DHCP lease. A new discovery
                // round enumerates current adapters and binds a fresh source.
                if(Tick-Volatile.Read(ref lastRx)>1600 ||
                    (Interlocked.Exchange(ref changed,0)!=0 && !Discovery.Interfaces().Any(l=>l.Local.Equals(local)&&l.Contains(IPAddress.Parse(ip))))){
                    app.State=new("SEARCH");
                    return;
                }
                int n;
                try{n=udp.Receive(packet);}
                catch(SocketException ex) when(ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset or SocketError.MessageSize){continue;}
                if(n is not (82 or 83 or 1016)) continue;
                try{dec.Decrypt(packet.AsSpan(0,12),packet.AsSpan(12,n-28),packet.AsSpan(n-16,16),p.AsSpan(0,n-28));}
                catch(CryptographicException){continue;}
                if(ReadInt64BigEndian(p.AsSpan(4))!=client)continue;
                int Get(int pos)=>ReadInt32BigEndian(p.AsSpan(pos));
                int index=Get(24),rtt=Tick-Get(20);
                long token=ReadInt64BigEndian(p.AsSpan(12));
                if(n==1016){
                    if(p[0]==7 && confirmed && token==Interlocked.Read(ref server) && rtt is >=0 and <900){
                        mic.Accept(index,p.AsSpan(28));
                        micReady=mic.Ready;
                    }
                    continue;
                }
                if(p[0]!=6 || p[1]>=states.Length || p[2]>=names.Length || token==0)continue;
                if (index-lastReply<=0 || rtt>1900 || rtt<0)continue;
                if(Interlocked.Read(ref server)!=0 && token!=Interlocked.Read(ref server)) continue;
                Interlocked.Exchange(ref server,token);lastReply=index;
                if(!confirmed) {confirmed=true; LinkConfig.Remember(ip,saved);}
                app.Mic=mic.Report(n==83,n==83 && p[54]==1);
                if(p[1]==1)Tune(p[2],Get(34),Get(42),Get(46));
                else profile=-1;
                Volatile.Write(ref lastRx,Tick);Volatile.Write(ref code,p[1]);
                app.State=new(states[p[1]],ip+"  ·  "+(p[1]==6?"仅麦克风":names[p[2]]),
                    $"{ip}    网络往返 {rtt} ms    接收缓冲 {Get(34)} ms    丢帧 {Get(38)}",
                    p[2],p[3],p[28],Get(30),Get(34),rtt,Get(38),Get(42),Get(46));
            }
        }
        void CaptureBlock(ReadOnlySpan<byte> pcm){
            int now=Tick;
            if(now-Volatile.Read(ref lastRx)>1400)return;
            if(app.MicOnly || Volatile.Read(ref code)!=1 || pcm.IsEmpty){
                fill=0;tone=-1;audible=false;position=1;previous=0;Interlocked.Exchange(ref app.Beep,0);
                if(now-lastProbe>=160) {lastProbe=now; Send(Interlocked.Read(ref server)==0?(byte)1:(byte)4);}
                return;
            }
            if(Interlocked.Exchange(ref app.Beep,0)>0)tone=0;
            var samples=MemoryMarshal.Cast<byte,short>(pcm);
            var bytes=data.AsSpan(28);
            float target=app.Gain/100f;
            double interval=Volatile.Read(ref step);
            for(int i=0;i+1<samples.Length;i+=2){
                scale+=(target-scale)*0.006f;
                int v=(samples[i]+samples[i+1])/2;
                if(tone>=0){
                    int part=tone%12960;
                    double envelope=Math.Clamp(Math.Min(part,10800-part)/1100.0,0,1);
                    v+=(int)(4200*envelope*Math.Sin(2*Math.PI*(tone<12960?523.25:659.25)*part/48000.0));
                    if(++tone>=25920)tone=-1;
                }
                int current=Math.Clamp((int)(v*scale),-32768,32767);
                while(position<=1.0){
                    short value=(short)Math.Round(previous+(current-previous)*position);
                    WriteInt16LittleEndian(bytes[fill..],value);
                    audible|=value>2||value< -2;
                    if((fill+=2)==960){
                        Send(2,audible?960:0);
                        fill=0;audible=false;
                    }
                    position+=interval;
                }
                previous=current;
                position-=1.0;
            }
        }
        public async Task Start(CancellationToken token){
            using var conn=CancellationTokenSource.CreateLinkedTokenSource(token);
            var cancel=conn.Token;
            NetworkChange.NetworkAddressChanged+=NetworkChanged;
            lastRx=Tick;lastProbe=Tick-250;
            app.State=new("START",ip);
            var replies=Task.Factory.StartNew(()=>Handle(cancel),cancel,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            var audio=Task.Factory.StartNew(()=>{
                Thread.CurrentThread.Priority=ThreadPriority.AboveNormal;
                while(!cancel.IsCancellationRequested){
                    if(app.MicOnly){
                        CaptureBlock([]);
                        cancel.WaitHandle.WaitOne(90);
                    } else Capture.Run(cancel,CaptureBlock,()=>app.MicOnly);
                }
            },cancel,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            try{await await Task.WhenAny(replies,audio);}
            finally{
                NetworkChange.NetworkAddressChanged-=NetworkChanged;
                conn.Cancel();
                try{await Task.WhenAll(replies,audio).WaitAsync(TimeSpan.FromSeconds(1));}catch{}
                app.Mic=new();
                if(audio.IsCompleted && Interlocked.Read(ref server)!=0)try{Send(3);Send(3);}catch{}
            }
        }
        public void Dispose(){udp.Dispose();enc.Dispose();dec.Dispose();}
    }
}
