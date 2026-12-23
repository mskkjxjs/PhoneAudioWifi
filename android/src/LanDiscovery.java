package local.phoneaudio.wifi;

import android.net.wifi.WifiManager;
import android.os.SystemClock;
import android.util.Log;
import java.io.IOException;
import java.net.*;
import java.security.*;
import javax.crypto.Cipher;
import javax.crypto.spec.*;

// Discovery is independent of audio: no audio packets, persistent identifiers or
// addresses are broadcast. The reply goes only to the requesting UDP endpoint.
final class LanDiscovery implements AutoCloseable, Runnable {
    private static final int PORT=39853;
    private static final byte[] MAGIC={'E','B','D','1'};
    private final PlayerService service;
    private final DatagramSocket audio;
    private final Thread thread=new Thread(this,"EarBridgeDiscovery");
    private final WifiManager.MulticastLock lock;
    private final InetAddress local;
    private final SecretKeySpec key;
    private final SecureRandom random=new SecureRandom();
    private volatile MulticastSocket socket;
    private volatile boolean closed;
    volatile boolean addressChanged;
    LanDiscovery(PlayerService svc, DatagramSocket audio) {
        this.service=svc;this.audio=audio;local=audio.getLocalAddress();
        lock=svc.getSystemService(WifiManager.class).createMulticastLock("EarBridge:discovery");
        lock.setReferenceCounted(false);
        key=new SecretKeySpec(LocalSetup.key(svc),"AES");
    }
    void start(){thread.start();}
    public void close(){
        closed=true;
        MulticastSocket current=socket;
        if(current!=null)current.close();
        thread.interrupt();
        try{thread.join(350);}catch(InterruptedException e){Thread.currentThread().interrupt();}
    }
    private boolean running(){return !closed && service.alive && !audio.isClosed();}
    private void listenWhileIdle(boolean shouldListen){
        try{
            if(shouldListen && !lock.isHeld())lock.acquire();
            else if(!shouldListen && lock.isHeld())lock.release();
        }catch(RuntimeException ignored){ /* Unicast requests still work. */ }
    }
    private boolean changed(){
        if(local.getHostAddress().equals(PlayerService.ip()))return false;
        addressChanged=true;
        audio.close(); // release the old Wi-Fi address and wake the session immediately
        return true;
    }
    public void run(){
        try{
            while(running() && !changed()){
                try(MulticastSocket s=new MulticastSocket(null)){
                    socket=s;
                    s.setReuseAddress(true);s.bind(new InetSocketAddress(PORT));s.setSoTimeout(650);
                    NetworkInterface wifi=NetworkInterface.getByInetAddress(local);
                    if(wifi==null)throw new SocketException("Wi-Fi disconnected");
                    try{
                        s.setNetworkInterface(wifi);
                        s.joinGroup(new InetSocketAddress("239.255.77.52",PORT),wifi);
                    }catch(IOException e){Log.i("EarBridge","Group unavailable, using broadcast");}
                    int bits=32;
                    for(InterfaceAddress a:wifi.getInterfaceAddresses())
                        if(local.equals(a.getAddress()))bits=a.getNetworkPrefixLength();
                    if(bits<=0 || bits>32)bits=32;
                    receive(s,bits);
                }catch(IOException | GeneralSecurityException | RuntimeException e){
                    if(running()&&!changed()){
                        Log.w("EarBridge","Discovery retry: "+e.getClass().getSimpleName());
                        try{Thread.sleep(900);}catch(InterruptedException ignored){return;}
                    }
                }
            }
        }finally{listenWhileIdle(false);}
    }
    private boolean sameNetwork(InetAddress src,int prefix){
        if(!(src instanceof Inet4Address) || src.isMulticastAddress() || src.isLoopbackAddress() || src.isAnyLocalAddress())return false;
        byte[] x=src.getAddress(),y=local.getAddress();
        for(int i=0;i<4 && prefix>0;i++,prefix-=8){
            int mask=0xff<<(8-Math.min(prefix,8));
            if(((x[i]^y[i]) & mask)!=0)return false;
        }
        return true;
    }
    private void receive(MulticastSocket s,int bits) throws IOException,GeneralSecurityException {
        Cipher read=Cipher.getInstance("AES/GCM/NoPadding"),write=Cipher.getInstance("AES/GCM/NoPadding");
        byte[] buf=new byte[50],nonce=new byte[12],plain=new byte[17],reply=new byte[49];
        System.arraycopy(MAGIC,0,reply,0,4);
        DatagramPacket request=new DatagramPacket(buf,buf.length);
        DatagramPacket response=new DatagramPacket(reply,reply.length);
        long check=0,answered=0;
        while(running()){
            long now=SystemClock.elapsedRealtime();
            if(now>=check){
                if(changed())return;
                check=now+650;
                listenWhileIdle(!service.streaming);
            }
            request.setLength(buf.length);
            try{s.receive(request);}catch(SocketTimeoutException timeout){continue;}
            if(request.getLength()!=49 || !sameNetwork(request.getAddress(),bits) ||
                    buf[0]!='E' || buf[1]!='B' || buf[2]!='D' || buf[3]!='1')continue;
            long t=SystemClock.elapsedRealtime();
            if(t-answered<35)continue; // coalesce multicast and broadcast probes
            try{
                read.init(Cipher.DECRYPT_MODE,key,new GCMParameterSpec(128,buf,4,12));
                read.updateAAD(MAGIC);
                if(read.doFinal(buf,16,33,plain,0)!=17 || plain[0]!=1)continue;
            }catch(GeneralSecurityException invalid){continue;}
            plain[0]=2;
            random.nextBytes(nonce);
            System.arraycopy(nonce,0,reply,4,12);
            write.init(Cipher.ENCRYPT_MODE,key,new GCMParameterSpec(128,nonce));
            write.updateAAD(MAGIC);
            write.doFinal(plain,0,17,reply,16);
            response.setSocketAddress(request.getSocketAddress());
            try{s.send(response);answered=t;PlayerService.discoveries++;}
            catch(IOException ignored){if(!running())return;}
        }
    }
}