using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

// Only the discovery packets go to a group. The paired receiver proves it knows
// the key by echoing the fresh random challenge in its own authenticated reply.
internal static class Discovery
{
#if LAN_TEST
    // Tests use free loopback ports even if Windows reserves the LAN range.
    internal static int Port,AudioPort;
#else
    internal const int Port=39853,AudioPort=39852;
#endif
    static readonly IPAddress Group=IPAddress.Parse("239.255.77.52");
    internal sealed record Route(IPAddress Local,IPAddress Phone,string Via);
    internal sealed record Lan(IPAddress Local,int Prefix)
    {
        uint Address=>ReadUInt32BigEndian(Local.GetAddressBytes());
        uint Mask=>uint.MaxValue<<(32-Prefix);
        public bool Contains(IPAddress address)
        {
            if(address.AddressFamily!=AddressFamily.InterNetwork || address.Equals(Local) ||
               address.GetAddressBytes()[0]>=224 || IPAddress.IsLoopback(address)!=IPAddress.IsLoopback(Local))return false;
            uint remote=ReadUInt32BigEndian(address.GetAddressBytes());
            return ((remote^Address)&Mask)==0 && (Prefix>=31 || ((remote & ~Mask)!=0 && (remote | Mask)!=uint.MaxValue));
        }
        public IPAddress Broadcast {
            get {
                byte[] bytes=new byte[4];WriteUInt32BigEndian(bytes,Address|~Mask);
                return new(bytes);
            }
        }
    }
    internal static Lan[] Interfaces(){
#if LAN_TEST
        return DhcpScenarios.Links;
#else
        var links=new List<Lan>();
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()) {
            if(nic.OperationalStatus!=OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)continue;
            try {
                foreach(var entry in nic.GetIPProperties().UnicastAddresses) {
                    if(entry.Address.AddressFamily!=AddressFamily.InterNetwork || IPAddress.IsLoopback(entry.Address)
                       || entry.PrefixLength is <=0 or >31 || entry.Address.Equals(IPAddress.Any)
                       || entry.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Duplicate
                         or DuplicateAddressDetectionState.Invalid or DuplicateAddressDetectionState.Tentative)continue;
                    links.Add(new(entry.Address,entry.PrefixLength));
                }
            }catch(NetworkInformationException){}
        }
        return links.Distinct().ToArray();
#endif
    }
    static readonly byte[] Magic="EBD1"u8.ToArray();
    internal static byte[] Seal(AesGcm box,byte op,ReadOnlySpan<byte> challenge){
        byte[] message=new byte[49];
        Magic.CopyTo(message,0);
        RandomNumberGenerator.Fill(message.AsSpan(4,12));
        Span<byte> plain=stackalloc byte[17];plain[0]=op;challenge.CopyTo(plain[1..]);
        box.Encrypt(message.AsSpan(4,12),plain,message.AsSpan(16,17),message.AsSpan(33,16),Magic);
        return message;
    }
    internal static bool Valid(AesGcm box,byte[] packet,ReadOnlySpan<byte> challenge){
        if(packet.Length<49 || !packet.AsSpan(0,4).SequenceEqual(Magic))return false;
        Span<byte> reply=stackalloc byte[17];
        try{box.Decrypt(packet.AsSpan(4,12),packet.AsSpan(16,17),packet.AsSpan(33,16),reply,Magic);}
        catch(CryptographicException){return false;}
        return reply[0]==2 && reply[1..].SequenceEqual(challenge);
    }
    static async Task<Route?> Query(Lan lan,byte[] key,IPAddress? hint,CancellationToken stop)
    {
        try {
            using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
            socket.EnableBroadcast=true;
            socket.Bind(new IPEndPoint(lan.Local,0));
            socket.IOControl(unchecked((int)0x9800000C),new byte[4],null);
            try {
                socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,lan.Local.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastTimeToLive,1);
                socket.MulticastLoopback=false;
            } catch(SocketException){}
            using var aes=new AesGcm(key,16);
            byte[] incoming=new byte[80];
            async Task<Route?> Probe(int delay,string via,params IPAddress[] targets){
                byte[] challenge=RandomNumberGenerator.GetBytes(16);
                byte[] request=Seal(aes,1,challenge);
                bool sent=false;
                foreach(var dest in targets.Distinct()){
                    try {socket.SendTo(request,new IPEndPoint(dest,Port));sent=true;}
                    catch(SocketException){}
                }
                if(!sent)return null;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(delay);
                try{
                    while(!deadline.IsCancellationRequested){
                        SocketReceiveFromResult result=await socket.ReceiveFromAsync(incoming.AsMemory(),SocketFlags.None,
                            new IPEndPoint(IPAddress.Any,0),deadline.Token);
                        if(result.ReceivedBytes!=49 || result.RemoteEndPoint is not IPEndPoint from
                           || from.Port!=Port || !lan.Contains(from.Address))continue;
                        if(Valid(aes,incoming,challenge))return new(lan.Local,from.Address,via);
                    }
                }catch(OperationCanceledException)when(!stop.IsCancellationRequested){}
                return null;
            }
            if(hint!=null && lan.Contains(hint)){
                var known=await Probe(175,"cache",hint);
                if(known!=null)return known;
            }
            // Do not scan individual addresses. Send on this interface only.
            if(IPAddress.IsLoopback(lan.Local))return await Probe(500,"lan",lan.Broadcast);
            if(lan.Prefix<31){
                var found=await Probe(480,"lan",lan.Broadcast,Group);
                if(found!=null)return found;
            }
            stop.ThrowIfCancellationRequested();
            return await Probe(760,"lan",IPAddress.Broadcast,Group);
        }catch(SocketException){return null;}
        catch(OperationCanceledException)when(stop.IsCancellationRequested){return null;}
    }
    internal static async Task<Route?> Find(byte[] key,string saved,CancellationToken stop,Lan[]? useInterfaces=null){
        var links=useInterfaces??Interfaces();
        IPAddress.TryParse(saved,out var hint);
        using var round=CancellationTokenSource.CreateLinkedTokenSource(stop);
        var pending=links.Select(n=>Query(n,key,hint,round.Token)).ToList();
        try{
            while(pending.Count>0){
                var done=await Task.WhenAny(pending);
                pending.Remove(done);
                if(await done is Route found)return found;
            }
        }
        finally{
            round.Cancel();
            await Task.WhenAll(pending);
        }
        stop.ThrowIfCancellationRequested();
        // A router may filter discovery but allow the old direct audio handshake.
        // Never send samples before the phone's authenticated session reply.
        if(hint!=null && links.FirstOrDefault(l=>l.Contains(hint)) is Lan hit)
            return new(hit.Local,hint,"direct");
        return null;
    }
}
