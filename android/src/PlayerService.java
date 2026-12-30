package local.phoneaudio.wifi;
import android.app.*;
import android.content.*;
import android.os.*;
import android.net.wifi.WifiManager;
import android.media.*;
import android.util.Log;
import java.net.*;
import java.util.*;
import static android.content.pm.ServiceInfo.*;

@SuppressWarnings("deprecation")
public final class PlayerService extends Service {
    static volatile PlayerService active;
    static volatile int mode;
    static volatile String status="未启动", detail="开始连接后，在电脑上启动音频桥。", report="", address="";
    static volatile int state, peak, queue, vol, max, lost;
    static final String[] names={"视频","通话音质","稳定"};
    static final String STOP="local.phoneaudio.wifi.STOP", CHANNEL="earbridge";
    static final String MIC_OFF="local.phoneaudio.wifi.MIC_OFF";
    volatile MicSender mic;
    volatile boolean alive;
    volatile boolean streaming;
    static volatile int discoveries;
    volatile DatagramSocket socket;
    private PowerManager.WakeLock wake;
    private WifiManager.WifiLock wifi;
    private Thread worker;
    private String notified="";
    static void setMode(Context c,int index) {
        mode=index;
        LocalSetup.prefs(c).edit().putInt("mode",index).apply();
    }
    static String debug(){
        PlayerService service=active;
        MicSender m=service==null?null:service.mic;
        return "running="+(active!=null)+" mode="+mode+" state="+state+" q="+queue+" vol="+vol+"/"+max+
            " mic="+(m!=null && m.enabled)+" micFrames="+(m==null?0:m.frames)+" micFlags="+(m==null?0:m.flags)+
            " peak="+peak+" lost="+lost+" discoveries="+discoveries+" address="+address+" "+report;
    }
    public IBinder onBind(Intent i){return null;}
    private Notification notification(String text){
        PendingIntent show=PendingIntent.getActivity(this,0,new Intent(this,Main.class),PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stop=PendingIntent.getService(this,1,new Intent(this,PlayerService.class).setAction(STOP),PendingIntent.FLAG_IMMUTABLE);
        boolean sending=mic!=null && mic.enabled;
        Notification.Builder note=new Notification.Builder(this,CHANNEL).setSmallIcon(R.drawable.note)
            .setContentTitle("音频桥  ·  "+(sending?"麦克风已开启":text))
            .setContentText(sending?"正在向已配对的电脑发送声音":"Wi-Fi 直连   /   "+names[mode]+"模式")
            .setContentIntent(show).setOngoing(true).setOnlyAlertOnce(true).setCategory(Notification.CATEGORY_TRANSPORT);
        if(sending){
            note.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE);
            PendingIntent mute=PendingIntent.getService(this,2,new Intent(this,PlayerService.class).setAction(MIC_OFF),PendingIntent.FLAG_IMMUTABLE);
            note.addAction(new Notification.Action.Builder(null,"关闭麦克风",mute).build());
        }
        return note.addAction(new Notification.Action.Builder(null,"断开连接",stop).build()).build();
    }
    synchronized void startMic(MicSender target){
        if(!alive || mic!=target || !target.ready() || target.busy())return;
        target.enabled=true;
        try {
            startForeground(42,notification(status),FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK|FOREGROUND_SERVICE_TYPE_MICROPHONE);
            target.start();
        }catch(RuntimeException e){
            target.error="请在手机上允许麦克风权限后重试。";
            stopMic(target);
        }
    }
    synchronized void stopMic(MicSender target){
        if(target==null || !target.enabled)return;
        target.enabled=false;
        if(alive && mic==target)
            startForeground(42,notification(status),FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);
    }
    synchronized void disconnect(){
        stopMic(mic);
        mic=null;
    }
    static String ip(){
        try {
            for(NetworkInterface nif:Collections.list(NetworkInterface.getNetworkInterfaces())){
                if(!nif.isUp() || !nif.getName().startsWith("wlan")) continue;
                for(InetAddress a:Collections.list(nif.getInetAddresses()))
                    if(a instanceof Inet4Address && !a.isLoopbackAddress()) return a.getHostAddress();
            }
        }catch(Exception ignored){}
        return "";
    }
    public void onCreate(){
        super.onCreate();
        active=this;
        mode=LocalSetup.prefs(this).getInt("mode",0);
        getSystemService(NotificationManager.class).createNotificationChannel(new NotificationChannel(CHANNEL,"音频传输",NotificationManager.IMPORTANCE_LOW));
        wake=getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"EarBridge:audio");
        wake.setReferenceCounted(false);
        wifi=getSystemService(WifiManager.class).createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY,"EarBridge:stream");
        wifi.setReferenceCounted(false);
    }
    synchronized void awake(boolean on){
        on &= alive;
        streaming=on;
        try {
            if(on && !wake.isHeld()) wake.acquire();
            if(on && !wifi.isHeld()) wifi.acquire();
            if(!on && wifi.isHeld()) wifi.release();
            if(!on && wake.isHeld()) wake.release();
        } catch(RuntimeException e){Log.w("EarBridge","Power management: "+e.getClass().getSimpleName());}
    }
    synchronized void update(int code,String msg,String sub){
        if(!alive)return;
        state=code; status=msg; detail=sub;
        if (!notified.equals(msg+mode)){
            notified=msg+mode;
            getSystemService(NotificationManager.class).notify(42,notification(msg));
        }
    }
    public int onStartCommand(Intent intent,int flags,int id){
        if(intent!=null && STOP.equals(intent.getAction())){stopSelf();return START_NOT_STICKY;}
        if(intent!=null && MIC_OFF.equals(intent.getAction())){
            stopMic(mic);
            if(!alive)stopSelf();
            return START_NOT_STICKY;
        }
        if(!alive){
            alive=true;
            startForeground(42,notification("准备连接"),FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK);
            worker=new Thread(this::run,"WifiAudio");
            worker.start();
        }
        return START_NOT_STICKY;
    }
    private void run(){
        while(alive){
            try {
                address=ip();
                if (address.isEmpty()){
                    update(0,"等待 Wi-Fi","请开启手机 Wi-Fi，并连接电脑所在的局域网。");
                    SystemClock.sleep(1000);continue;
                }
                try(DatagramSocket s=new DatagramSocket(new InetSocketAddress(address,39852));
                    LanDiscovery discovery=new LanDiscovery(this,s)){
                    socket=s; s.setReceiveBufferSize(65536);s.setSoTimeout(350);
                    discovery.start();
                    try {new Receiver(this,s).run();}
                    catch(SocketException e){if(!discovery.addressChanged && alive)throw e;}
                }
            }catch(Exception e){
                if(alive){
                    Log.e("EarBridge","Receiver restarted",e);
                    report="error="+e.getClass().getSimpleName();
                    update(0,"正在重连","正在恢复音频接收，请确认 Wi-Fi 连接。");
                    SystemClock.sleep(1200);
                }
            }finally{awake(false);}
        }
    }
    public void onDestroy(){
        alive=false;
        disconnect();
        DatagramSocket s=socket;if(s!=null)s.close();
        if(worker!=null)try{worker.join(800);}catch(InterruptedException ignored){}
        awake(false);
        active=null;state=peak=vol=queue=lost=0;status="已停止";detail="点击开始连接，连接同一局域网内的电脑。";
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }
}
