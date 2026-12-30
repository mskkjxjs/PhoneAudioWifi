package local.phoneaudio.wifi;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.*;
import android.os.*;
import android.util.*;
import android.view.*;
import android.widget.*;
import static android.Manifest.permission.*;
import static android.content.pm.PackageManager.PERMISSION_GRANTED;
import static local.phoneaudio.wifi.PlayerService.*;

public final class Main extends Activity {
    static final int TEAL=0xff007065, INK=0xff182834, SUB=0xff536573, BG=0xfff3f7f7,WHITE=0xffffffff;
    final Handler ui=new Handler(Looper.getMainLooper());
    TextView title,desc,sub,reading,ipText,modeHint,micHint;
    Button toggle,micButton;
    Button[] choices=new Button[3];
    Meter meter,micMeter;
    MicSender requested;
    int drawnMode=-1,drawnMic=-1,ticks;
    final Runnable refresh=new Runnable(){public void run(){update();ui.postDelayed(this,250);}};
    int d(int px){return Math.round(px*getResources().getDisplayMetrics().density);}
    GradientDrawable shape(int color,int r){
        GradientDrawable b=new GradientDrawable();b.setColor(color);b.setCornerRadius(d(r));return b;
    }
    LinearLayout box(boolean row){
        LinearLayout l=new LinearLayout(this);l.setOrientation(row?LinearLayout.HORIZONTAL:LinearLayout.VERTICAL);
        l.setGravity(Gravity.CENTER_VERTICAL);return l;
    }
    TextView txt(String t,int size,int color,boolean bold){
        TextView v=new TextView(this);v.setText(t);v.setTextSize(size);v.setTextColor(color);
        if(bold)v.setTypeface(Typeface.DEFAULT_BOLD);
        v.setLineSpacing(d(2),1);v.setIncludeFontPadding(false);return v;
    }
    void add(LinearLayout p,View v,int gap){
        LinearLayout.LayoutParams lp=new LinearLayout.LayoutParams(-1,-2);
        lp.topMargin=d(gap);p.addView(v,lp);
    }
    Button btn(String text,int color,int fg){
        Button b=new Button(this);b.setText(text);b.setAllCaps(false);b.setTextColor(fg);
        b.setTextSize(15);b.setMinHeight(d(48));b.setMinimumHeight(d(48));b.setPadding(d(3),d(5),d(3),d(5));
        b.setTypeface(Typeface.DEFAULT_BOLD);b.setStateListAnimator(null);b.setBackground(shape(color,14));return b;
    }
    final class Meter extends View{
        Paint pen=new Paint(Paint.ANTI_ALIAS_FLAG);
        Meter(){super(Main.this);}
        protected void onDraw(Canvas c){
            int pk=active!=null && state==1?peak:0;
            if(this==micMeter){
                MicSender mic=currentMic();
                pk=mic!=null && mic.enabled?mic.peak:0;
            }
            int count=pk<=2 ? 0:Math.max(0,Math.round((float)(1+Math.log10(pk/32768.0)/3)*36));
            float w=getWidth()/36f;
            for(int i=0;i<36;i++){
                pen.setColor(i<count?0xff13a288:0xffdfeaea);
                c.drawRoundRect(i*w,0,(i+0.69f)*w,getHeight(),d(2),d(2),pen);
            }
        }
    }
    protected void onCreate(Bundle saved){
        super.onCreate(saved);
        setVolumeControlStream(android.media.AudioManager.STREAM_MUSIC);
        mode=LocalSetup.prefs(this).getInt("mode",0);
        ScrollView root=new ScrollView(this);root.setFillViewport(true);root.setBackgroundColor(BG);
        LinearLayout col=box(false);col.setGravity(Gravity.TOP);
        root.addView(col,new FrameLayout.LayoutParams(-1,-2));
        root.setOnApplyWindowInsetsListener((v,in)->{
            Insets a=in.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout());
            col.setPadding(d(22)+a.left,d(28)+a.top,d(22)+a.right,d(24)+a.bottom);return in;
        });
        LinearLayout hero=box(true);
        ImageView logo=new ImageView(this);logo.setImageResource(R.drawable.mark);
        hero.addView(logo,new LinearLayout.LayoutParams(d(52),d(52)));
        LinearLayout brand=box(false);brand.setPadding(d(14),0,0,0);
        add(brand,txt("音频桥",24,INK,true),0);add(brand,txt("双向音频   /   Wi-Fi 直连",13,SUB,false),3);
        hero.addView(brand,new LinearLayout.LayoutParams(0,-2,1));add(col,hero,0);
        LinearLayout card=box(false);card.setBackground(shape(WHITE,22));card.setPadding(d(19),d(20),d(19),d(20));
        LinearLayout top=box(true);title=txt("",20,TEAL,true);
        top.addView(title,new LinearLayout.LayoutParams(0,-2,1));
        reading=txt("",13,SUB,false);top.addView(reading);add(card,top,0);
        meter=new Meter();LinearLayout.LayoutParams ml=new LinearLayout.LayoutParams(-1,d(22));ml.topMargin=d(19);card.addView(meter,ml);
        desc=txt("",14,INK,false);desc.setMinLines(2);add(card,desc,13);
        View divider=new View(this);divider.setBackgroundColor(0xffe2ebeb);
        LinearLayout.LayoutParams dl=new LinearLayout.LayoutParams(-1,d(1));dl.topMargin=d(12);card.addView(divider,dl);
        sub=txt("",13,SUB,false);add(card,sub,13);add(col,card,26);

        LinearLayout microphone=box(false);
        microphone.setBackground(shape(WHITE,22));microphone.setPadding(d(19),d(16),d(19),d(16));
        LinearLayout controls=box(true);
        controls.addView(txt("手机麦克风",17,INK,true),new LinearLayout.LayoutParams(0,-2,1));
        micButton=btn("开启麦克风",TEAL,WHITE);
        micButton.setOnClickListener(v->toggleMic());
        controls.addView(micButton,new LinearLayout.LayoutParams(d(115),-2));
        add(microphone,controls,0);
        micMeter=new Meter();
        LinearLayout.LayoutParams level=new LinearLayout.LayoutParams(-1,d(15));level.topMargin=d(12);
        microphone.addView(micMeter,level);
        micHint=txt("",13,SUB,false);add(microphone,micHint,12);
        add(col,microphone,14);

        add(col,txt("播放模式",17,INK,true),20);
        LinearLayout row=box(true);row.setBackground(shape(0xffe2ebea,18));row.setPadding(d(4),d(4),d(4),d(4));
        for(int i=0;i<3;++i){
            final int index=i;
            choices[i]=btn(names[i],Color.TRANSPARENT,SUB);
            choices[i].setTextSize(14);choices[i].setOnClickListener(v->{setMode(this,index);update();});
            row.addView(choices[i],new LinearLayout.LayoutParams(0,d(46),1));
        }
        add(col,row,11);
        modeHint=txt("",14,SUB,false);modeHint.setMinLines(2);add(col,modeHint,12);
        toggle=btn("开始连接",TEAL,WHITE);
        toggle.setOnClickListener(v->{
            Intent service=new Intent(this,PlayerService.class);
            if(active==null)startForegroundService(service);else stopService(service);
            ui.postDelayed(this::update,120);
        });
        add(col,toggle,16);
        ipText=txt("",14,SUB,false);ipText.setGravity(Gravity.CENTER);ipText.setTextIsSelectable(true);add(col,ipText,17);
        TextView pair=txt("配对新电脑",14,TEAL,true);pair.setGravity(Gravity.CENTER);pair.setMinHeight(d(46));
        pair.setOnClickListener(v->pair());add(col,pair,4);
        setContentView(root);
        if(saved==null && active==null)startForegroundService(new Intent(this,PlayerService.class));
        update();
    }
    MicSender currentMic(){
        PlayerService service=active;
        return service==null?null:service.mic;
    }
    void toggleMic(){
        MicSender m=currentMic();
        if(m==null)return;
        if(m.enabled)m.service.stopMic(m);
        else if(m.ready()){
            if(checkSelfPermission(RECORD_AUDIO)==PERMISSION_GRANTED)m.service.startMic(m);
            else {
                requested=m;
                requestPermissions(new String[]{RECORD_AUDIO,POST_NOTIFICATIONS},1);
            }
        }
        update();
    }
    public void onRequestPermissionsResult(int request,String[] permissions,int[] grants){
        super.onRequestPermissionsResult(request,permissions,grants);
        if(request!=1)return;
        MicSender m=requested;requested=null;
        if(m==null || m!=currentMic())return;
        if(checkSelfPermission(RECORD_AUDIO)==PERMISSION_GRANTED)m.service.startMic(m);
        else m.error="请在应用权限中允许使用麦克风。";
        update();
    }
    void updateMic(){
        MicSender mic=currentMic();
        boolean sending=mic!=null && mic.enabled;
        boolean available=mic!=null && mic.ready() && !mic.busy();
        int button=sending?2:available?1:0;
        if(drawnMic!=button){
            drawnMic=button;
            micButton.setEnabled(sending || available);
            micButton.setText(sending?"关闭麦克风":"开启麦克风");
            micButton.setBackground(shape(sending?0xffa33125:available?TEAL:0xffe2ebeb,14));
            micButton.setTextColor(sending || available?WHITE:SUB);
        }
        String address=mic==null?"":((java.net.InetSocketAddress)mic.peer).getAddress().getHostAddress();
        micHint.setText(mic==null?"连接电脑后可单独使用，无需蓝牙耳机。":
            (mic.flags&1)==0?"请更新电脑端以使用麦克风。":
            (mic.flags&2)==0?"电脑没有可用的虚拟麦克风，请检查连接设置。":
            sending?"正在发送至 "+address+"，锁屏后仍会继续。":
            !mic.error.isEmpty()?mic.error:"开启后将声音发送至 "+address+"，断连后自动关闭。");
        micMeter.invalidate();
    }
    void pair(){
        String code=Base64.encodeToString(LocalSetup.key(this),Base64.NO_WRAP);
        new AlertDialog.Builder(this).setTitle("配对新电脑")
            .setMessage("已配对的电脑会在同一局域网内自动找到手机。新电脑只需在「连接设置」填入配对密钥，手机地址可留空。请勿把密钥发给他人。")
            .setPositiveButton("复制密钥",(dialog,which)->{
                ClipData clip=ClipData.newPlainText("音频桥配对密钥",code);
                PersistableBundle options=new PersistableBundle();options.putBoolean(ClipDescription.EXTRA_IS_SENSITIVE,true);
                clip.getDescription().setExtras(options);getSystemService(ClipboardManager.class).setPrimaryClip(clip);
            }).setNegativeButton("取消",null).show();
    }
    void update(){
        boolean on=active!=null;
        title.setText(status);title.setTextColor(state==Sound.PLAY || state==Sound.WAIT || state==Sound.MIC_ONLY?TEAL:INK);
        desc.setText(detail);
        reading.setText(on && state==1?"音量  "+vol+" / "+max:"");
        sub.setText(on&&state==1?"接收缓冲约 "+queue+" ms    ·    48 kHz 单声道":"仅通过蓝牙耳机播放");
        if(ticks++%8==0 || !on){
            String addr=on?address:ip();
            ipText.setText(addr.length()==0?"请连接 Wi-Fi":"自动发现   ·   "+addr);
        }
        toggle.setText(on?"断开连接":"开始连接");
        updateMic();
        if(drawnMode!=mode){
            drawnMode=mode;
            for(int i=0;i<3;i++){
                choices[i].setTextColor(i==mode?TEAL:SUB);
                choices[i].setBackground(shape(i==mode?WHITE:Color.TRANSPARENT,14));
            }
            modeHint.setText(mode==0?"优先缩短声音延迟，适合看视频。耳机自身的蓝牙延迟仍会影响同步。":
                mode==1?"使用蓝牙通话通道和通话音量。如需同时使用手机麦克风，建议切回视频模式。":
                "增加接收缓冲。Wi-Fi 信号波动、声音断续时可切换到此模式。");
            setVolumeControlStream(mode==1?android.media.AudioManager.STREAM_VOICE_CALL:android.media.AudioManager.STREAM_MUSIC);
        }
        meter.invalidate();
    }
    protected void onResume(){super.onResume();ui.post(refresh);}
    protected void onPause(){ui.removeCallbacks(refresh);super.onPause();}
}
