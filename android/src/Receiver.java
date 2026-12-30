package local.phoneaudio.wifi;

import android.os.SystemClock;
import java.net.*;
import java.nio.ByteBuffer;
import java.security.*;
import javax.crypto.*;
import javax.crypto.spec.*;

final class Receiver {
    final PlayerService svc;
    final DatagramSocket socket;
    final SecureRandom random=new SecureRandom();
    final SecretKeySpec key;
    final Cipher dec,enc;
    final byte[] rx=new byte[1100],plain=new byte[1100],reply=new byte[55],tx=new byte[120],iv=new byte[12];
    final ByteBuffer input=ByteBuffer.wrap(plain),out=ByteBuffer.wrap(reply);
    final DatagramPacket packet=new DatagramPacket(rx,rx.length);
    final DatagramPacket answer=new DatagramPacket(tx,tx.length);
    final Sound sound;
    SocketAddress peer;
    long client,server,activeAt,lastReport,drift;
    int lastSeq,lost,lastCode,baseline,late,received;
    boolean verified;
    Receiver(PlayerService s,DatagramSocket d)throws Exception {
        svc=s;socket=d;key=new SecretKeySpec(LocalSetup.key(s),"AES");
        dec=Cipher.getInstance("AES/GCM/NoPadding");enc=Cipher.getInstance("AES/GCM/NoPadding");
        sound=new Sound(s);
    }
    void reset(){
        svc.disconnect();
        peer=null;verified=false;client=server=activeAt=lastReport=0;
        lastSeq=lost=late=received=0;lastCode=-1;baseline=Integer.MAX_VALUE;
        sound.close();svc.awake(false);
        PlayerService.peak=PlayerService.lost=PlayerService.queue=0;
        PlayerService.report="idle";
        svc.update(0,"等待电脑","在同一局域网打开「音频桥」，地址变化后会自动重连。");
    }
    void send(int code,int stamp,int seq) throws Exception {
        sound.stats();
        out.clear();
        out.put((byte)6).put((byte)code).put((byte)PlayerService.mode).put((byte)sound.volume);
        out.putLong(client).putLong(server).putInt(stamp).putInt(seq);
        out.put((byte)sound.max).put((byte)sound.route).putInt(sound.peak).putInt(sound.ahead)
           .putInt(lost+late).putInt(sound.under).putInt(sound.over).putInt(sound.total);
        random.nextBytes(iv);System.arraycopy(iv,0,tx,0,12);
        enc.init(Cipher.ENCRYPT_MODE,key,new GCMParameterSpec(128,iv));
        MicSender mic=svc.mic;
        reply[54]=(byte)(mic!=null && mic.enabled?1:0);
        int n=enc.doFinal(reply,0,(plain[1]&1)==0?54:55,tx,12);
        answer.setSocketAddress(peer);answer.setLength(n+12);socket.send(answer);
        if(!verified)return;
        PlayerService.peak=sound.peak; PlayerService.queue=sound.ahead;
        PlayerService.vol=sound.volume; PlayerService.max=sound.max; PlayerService.lost=lost+late;
        PlayerService.report="recv="+received+" writeFrames="+sound.total+" route="+sound.route+
            " capacity="+sound.buffer+" short="+sound.over+" underruns="+sound.under+" late="+late;
        sound.peak=0;
        switch (code){
            case Sound.MIC_ONLY:
                svc.update(code,"已连接","电脑已选择仅用麦克风，暂停播放电脑声音。");break;
            case Sound.PLAY:
                svc.update(code,"已连接",PlayerService.mode==1?"蓝牙通话通道已接通，音量键调节通话音量。":"声音通过蓝牙耳机播放，音量键调节媒体音量。");break;
            case Sound.CALL:
                svc.update(code,"通话中","通话结束后自动恢复。");break;
            case Sound.WAIT:
                svc.update(code,"已连接","播放电脑声音需连接蓝牙耳机。麦克风可单独使用。");break;
            case Sound.UNAVAILABLE:
                svc.update(code,"通话通道不可用","请开启耳机的通话音频，或切回视频模式。");break;
            default:svc.update(code,"正在连接耳机","正在确认蓝牙音频输出。");
        }
    }
    void run()throws Exception {
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO);
        reset();
        try{
            while(svc.alive){
                long now=SystemClock.elapsedRealtime();
                if(peer!=null && now-activeAt>2100)reset();
                packet.setLength(rx.length);
                try{socket.receive(packet);}catch(SocketTimeoutException timeout){continue;}
                int len=packet.getLength();
                if(len!=56 && len!=1016)continue;
                int n;
                try{
                    dec.init(Cipher.DECRYPT_MODE,key,new GCMParameterSpec(128,rx,0,12));
                    n=dec.doFinal(rx,12,len-12,plain,0);
                }catch(GeneralSecurityException invalid){continue;}
                int op=plain[0];
                long cid=input.getLong(4),sid=input.getLong(12);
                int stamp=input.getInt(20),seq=input.getInt(24);
                now=SystemClock.elapsedRealtime();
                if(op==1){
                    if(peer!=null && (cid!=client || !peer.equals(packet.getSocketAddress())))continue;
                    if(peer==null){
                        peer=packet.getSocketAddress();client=cid;server=random.nextLong();activeAt=now;
                    }
                    send(Sound.WARM,stamp,seq);continue;
                }
                if(peer==null || !peer.equals(packet.getSocketAddress()) || cid!=client || sid!=server ||
                        (seq-lastSeq<=0 && lastSeq!=0))continue;
                if(op==3){reset();continue;}
                if(op!=2 && op!=4)continue;
                if(!verified){
                    verified=true;svc.awake(true);
                    svc.mic=new MicSender(svc,socket,peer,key,client,server);
                }
                MicSender mic=svc.mic;
                if(mic==null)break;
                mic.refresh(plain[1],stamp,now);
                activeAt=now;
                int gap=lastSeq==0?0:seq-lastSeq-1;
                lastSeq=seq;
                int code;
                if((plain[1]&4)!=0){
                    if(lastCode!=Sound.MIC_ONLY)sound.close();
                    code=Sound.MIC_ONLY;
                } else code=sound.poll(now);
                if(op==2 && code==Sound.PLAY){
                    received++;
                    int delta=(int)now-stamp;
                    if(now-drift>=5000){drift=now;if(baseline<Integer.MAX_VALUE-2)baseline+=2;}
                    if(delta<baseline || delta-baseline>1500)baseline=delta;
                    if(gap>0)lost+=gap;
                    if(delta-baseline>(PlayerService.mode==2?90:38)){++late;}
                    else{
                        if(gap==1 && sound.ahead<20)sound.accept(plain,28,true);
                        sound.accept(plain,28,n==28);
                    }
                }else baseline=Integer.MAX_VALUE;
                if(op!=2 || code!=lastCode || now-lastReport>=200){
                    lastReport=now;lastCode=code;
                    send(code,stamp,seq);
                }
            }
        } finally {svc.disconnect();sound.close();svc.awake(false);}
    }
}
