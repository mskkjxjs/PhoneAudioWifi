package local.phoneaudio.wifi;

import android.media.*;
import android.os.SystemClock;
import java.net.*;
import java.nio.ByteBuffer;
import java.security.SecureRandom;
import javax.crypto.Cipher;
import javax.crypto.spec.*;

// One verified peer for the lifetime of this object. The network worker can
// revoke a stream, but only the foreground activity can enable one.
final class MicSender implements Runnable {
    final PlayerService service;
    final DatagramSocket socket;
    final SocketAddress peer;
    final SecretKeySpec key;
    final long client,server;
    volatile int flags,stamp,peak,frames;
    volatile long seen;
    volatile boolean enabled;
    volatile String error="";
    private volatile Thread worker;
    private int sequence;

    MicSender(PlayerService svc,DatagramSocket socket,SocketAddress peer,SecretKeySpec key,long client,long server){
        this.service=svc;this.socket=socket;this.peer=peer;this.key=key;this.client=client;this.server=server;
    }
    void refresh(int flags,int stamp,long now){
        this.flags=flags;this.stamp=stamp;seen=now;
        if(enabled && !ready())service.stopMic(this);
    }
    boolean ready(){return (flags&3)==3 && SystemClock.elapsedRealtime()-seen<1500;}
    boolean busy(){return worker!=null;}
    void start(){
        error="";peak=frames=0;
        worker=new Thread(this,"PhoneMicrophone");
        worker.start();
    }
    boolean live(){return enabled && service.alive && service.mic==this && ready() && !socket.isClosed();}
    AudioRecord open(){
        int mono=AudioFormat.CHANNEL_IN_MONO, pcm=AudioFormat.ENCODING_PCM_16BIT;
        int size=AudioRecord.getMinBufferSize(48000,mono,pcm);
        AudioRecord recorder=new AudioRecord.Builder().setContext(service)
            .setAudioSource(MediaRecorder.AudioSource.MIC)
            .setAudioFormat(new AudioFormat.Builder().setSampleRate(48000)
                .setChannelMask(mono).setEncoding(pcm).build())
            .setBufferSizeInBytes(Math.max(size,960*5)).build();
        try {
            AudioManager manager=service.getSystemService(AudioManager.class);
            for(AudioDeviceInfo d:manager.getDevices(AudioManager.GET_DEVICES_INPUTS)){
                if(d.getType()==AudioDeviceInfo.TYPE_BUILTIN_MIC){recorder.setPreferredDevice(d);break;}
            }
            recorder.startRecording();
            if(recorder.getRecordingState()!=AudioRecord.RECORDSTATE_RECORDING)throw new IllegalStateException();
            return recorder;
        } catch(RuntimeException ex){recorder.release();throw ex;}
    }
    public void run(){
        AudioRecord recorder=null;
        try {
            android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO);
            Cipher cipher=Cipher.getInstance("AES/GCM/NoPadding");
            SecureRandom random=new SecureRandom();
            byte[] data=new byte[988],wire=new byte[1016],iv=new byte[12];
            ByteBuffer header=ByteBuffer.wrap(data);
            header.put(0,(byte)7).putLong(4,client).putLong(12,server);
            DatagramPacket packet=new DatagramPacket(wire,wire.length,peer);
            if(!live())return;
            recorder=open();
            long nextMeter=0;
            int high=0;
            while(live()){
                int pos=28;
                while(pos<data.length && live()){
                    int n=recorder.read(data,pos,data.length-pos,AudioRecord.READ_BLOCKING);
                    if(n<=0)throw new IllegalStateException();
                    pos+=n;
                }
                if(!live())break;
                for(int i=28;i<data.length;i+=2)
                    high=Math.max(high,Math.abs((data[i]&255)|(data[i+1]<<8)));
                long now=SystemClock.elapsedRealtime();
                if(now>=nextMeter){
                    AudioDeviceInfo input=recorder.getRoutedDevice();
                    if(input!=null && input.getType()!=AudioDeviceInfo.TYPE_BUILTIN_MIC){
                        error="请切回视频模式或断开外接麦克风。";break;
                    }
                    peak=high;high=0;nextMeter=now+150;
                }
                // Echo the last PC timestamp so late frames can be discarded
                // without trying to synchronize the two devices' clocks.
                header.putInt(20,stamp).putInt(24,++sequence);
                random.nextBytes(iv);System.arraycopy(iv,0,wire,0,12);
                cipher.init(Cipher.ENCRYPT_MODE,key,new GCMParameterSpec(128,iv));
                cipher.doFinal(data,0,data.length,wire,12);
                if(!live())break;
                socket.send(packet);
                ++frames;
            }
        } catch(Exception ex){
            if(live())error="麦克风不可用，请检查权限和其他录音应用。";
        } finally {
            if(recorder!=null)recorder.release();
            service.stopMic(this);
            worker=null;
        }
    }
}
