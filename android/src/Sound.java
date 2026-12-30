package local.phoneaudio.wifi;

import android.content.*;
import android.media.*;
import android.os.*;
import android.util.Log;
import java.util.*;

final class Sound implements AutoCloseable {
    static final int PLAY=1, WAIT=2, CALL=3, WARM=4, UNAVAILABLE=5, MIC_ONLY=6;
    final AudioManager am;
    final Context ctx;
    final Handler main=new Handler(Looper.getMainLooper());
    final byte[] silence=new byte[960];
    final AudioFormat fmt=new AudioFormat.Builder().setSampleRate(48000)
        .setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(AudioFormat.CHANNEL_OUT_MONO).build();
    volatile AudioTrack track;
    volatile boolean invalid;
    int profile=-1, state=WAIT, volume, max, ahead, route, over, under, total, peak, buffer;
    long checkAt,requestAt,blockedAt;
    boolean claiming;
    AudioAttributes attrs;
    Sound(Context c){ctx=c;am=c.getSystemService(AudioManager.class);}
    boolean good(int type){
        return profile==1 ? type==AudioDeviceInfo.TYPE_BLUETOOTH_SCO :
            type==AudioDeviceInfo.TYPE_BLUETOOTH_A2DP || type==AudioDeviceInfo.TYPE_BLE_HEADSET;
    }
    int current(AudioTrack t) {
        List<AudioDeviceInfo> routes=t.getRoutedDevices();
        return routes.size()==1 ? routes.get(0).getType() : 0;
    }
    final AudioRouting.OnRoutingChangedListener change=r->{
        AudioTrack t=(AudioTrack)r;
        if(track!=t) return;
        try {
            if(!good(current(t))){
                invalid=true; t.setVolume(0f); t.pause(); t.flush();
            }
        }catch(RuntimeException ignored){}
    };
    void stopAudio(){
        AudioTrack t=track;track=null;
        if(t!=null){
            try{t.removeOnRoutingChangedListener(change);t.setVolume(0);t.pause();t.flush();}
            catch(RuntimeException ignored){}finally{t.release();}
        }
        route=ahead=peak=0;
    }
    void clearVoice(){
        if(!claiming)return;
        claiming=false;
        try{am.clearCommunicationDevice();}catch(RuntimeException ignored){}
        try{am.setMode(AudioManager.MODE_NORMAL);}catch(RuntimeException ignored){}
    }
    public void close(){stopAudio();clearVoice();state=WAIT;checkAt=0;}
    private void failVoice(long now){
        close(); state=UNAVAILABLE; blockedAt=now+15000;
    }
    private boolean mediaAvailable(){
        try{
            List<AudioDeviceInfo> ds=am.getAudioDevicesForAttributes(attrs);
            return ds.size()==1 && good(ds.get(0).getType());
        }catch(SecurityException e){
            for(AudioDeviceInfo d:am.getDevices(AudioManager.GET_DEVICES_OUTPUTS))if(good(d.getType()))return true;
            return false;
        }
    }
    private AudioDeviceInfo voiceDevice(){
        for(AudioDeviceInfo d:am.getAvailableCommunicationDevices())
            if(d.getType()==AudioDeviceInfo.TYPE_BLUETOOTH_SCO)return d;
        return null;
    }
    int poll(long now){
        if(profile!=PlayerService.mode){
            close(); profile=PlayerService.mode; invalid=false;checkAt=blockedAt=0;
            attrs=new AudioAttributes.Builder()
                .setUsage(profile==1? AudioAttributes.USAGE_VOICE_COMMUNICATION : (profile==2 ? AudioAttributes.USAGE_MEDIA:AudioAttributes.USAGE_GAME))
                .setContentType(profile==1 ? AudioAttributes.CONTENT_TYPE_SPEECH:AudioAttributes.CONTENT_TYPE_MOVIE)
                .setSpatializationBehavior(AudioAttributes.SPATIALIZATION_BEHAVIOR_NEVER)
                .setAllowedCapturePolicy(AudioAttributes.ALLOW_CAPTURE_BY_NONE).build();
        }
        if(!invalid && now<checkAt)return state;
        checkAt=now+(track==null?100:180);
        if(invalid){close();invalid=false;return state=WAIT;}
        int mode=am.getMode();
        if(mode!=AudioManager.MODE_NORMAL && !(claiming && mode==AudioManager.MODE_IN_COMMUNICATION)){
            close();return state=CALL;
        }
        if (profile==1){
            if(now<blockedAt)return state=UNAVAILABLE;
            try{
                AudioDeviceInfo d=voiceDevice();
                if(d==null){close();return state=UNAVAILABLE;}
                if(!claiming){
                    claiming=true;requestAt=now;
                    am.setMode(AudioManager.MODE_IN_COMMUNICATION);
                    if(!am.setCommunicationDevice(d)){failVoice(now);return state;}
                    return state=WARM;
                }
                AudioDeviceInfo route=am.getCommunicationDevice();
                if (route==null || !good(route.getType())){
                    stopAudio();
                    if(now-requestAt>5500){failVoice(now);return state;}
                    return state=WARM;
                }
            }catch(RuntimeException e){
                Log.w("EarBridge","Call audio unavailable",e);failVoice(now);return state;
            }
        }else if(!mediaAvailable()){
            close();return state=WAIT;
        }
        int stream=profile==1? AudioManager.STREAM_VOICE_CALL:AudioManager.STREAM_MUSIC;
        volume=am.getStreamVolume(stream);max=am.getStreamMaxVolume(stream);
        if(track!=null && !good(current(track))){close();return state=WAIT;}
        if(track==null){
            if(now<blockedAt)return state=WAIT;
            if(!open()){
                stopAudio();
                if(profile==1){
                    if(now-requestAt>5500){failVoice(now);return state;}
                    return state=WARM;
                }
                blockedAt=now+750;return state=WAIT;
            }
        }
        return state=PLAY;
    }
    private boolean open(){
        int cap=profile==2?100:profile==1?55:42;
        int start=profile==2?58:profile==1?23:18;
        int min=AudioTrack.getMinBufferSize(48000,AudioFormat.CHANNEL_OUT_MONO,AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack t=new AudioTrack.Builder().setContext(ctx).setAudioAttributes(attrs).setAudioFormat(fmt)
            .setTransferMode(AudioTrack.MODE_STREAM).setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .setBufferSizeInBytes(Math.max(min,48*2*cap)).build();
        track=t;invalid=false;total=over=under=0;
        t.setVolume(0);
        buffer=t.setBufferSizeInFrames(cap*48);
        t.setStartThresholdInFrames(start*48);
        t.play();
        for(int n=0; n<start+10;n+=10) {
            int r=t.write(silence,0,960,AudioTrack.WRITE_NON_BLOCKING);
            if(r<=0)break;
            total+=r/2;
        }
        long deadline=SystemClock.elapsedRealtime()+850;
        while(t.getPlaybackHeadPosition()==0 && SystemClock.elapsedRealtime()<deadline)
            SystemClock.sleep(4);
        route=current(t);
        if (!good(route)) return false;
        t.addOnRoutingChangedListener(change,main);
        int extra=(start+4)*48-(total-t.getPlaybackHeadPosition());
        while(extra>0){
            int n=t.write(silence,0,Math.min(960,extra*2),AudioTrack.WRITE_NON_BLOCKING);
            if(n<=0)break;extra-=n/2;total+=n/2;
        }
        t.setVolume(profile==1?0.45f:1f);
        return true;
    }
    void accept(byte[] b,int offset,boolean empty){
        AudioTrack t=track;
        if(t==null || invalid || profile!=PlayerService.mode)return;
        if(!good(current(t))){t.setVolume(0f);invalid=true;return;}
        int n=t.write(empty ? silence:b,empty ? 0:offset,960,AudioTrack.WRITE_NON_BLOCKING);
        if(n<0){invalid=true;return;}
        if(n<960)++over;
        total+=n/2;
        if(!empty)for(int i=offset;i<offset+n;i+=2)
            peak=Math.max(peak,Math.abs((b[i]&255)|(b[i+1]<<8)));
    }
    void stats(){
        if(track==null)return;
        under=track.getUnderrunCount();
        ahead=Math.min(Math.max(0,total-track.getPlaybackHeadPosition()),Math.max(0,buffer))/48;
    }
}
