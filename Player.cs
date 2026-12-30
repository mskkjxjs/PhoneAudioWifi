using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Drawing.Imaging;
using static Art;

internal sealed class Player : Form
{
    const int W=478,H=556;
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer pulse=new() { Interval=100 };
    readonly ActionButton toggle,test,hide;
    readonly ActionButton config;
    readonly CheckBox micOnly=new(){Text="仅用麦克风",AutoSize=true,ForeColor=Teal,BackColor=Color.White,TabIndex=4};
    readonly ToolStripMenuItem traySwitch=new("停止传输");
    readonly ToolStripMenuItem trayTest=new("播放试听音");
    readonly ToolTip balloon=new(){AutoPopDelay=10000};
    readonly bool minimized,preview;
    readonly string gainFile=Path.Combine(LinkConfig.Folder,"volume.txt");
    CancellationTokenSource? lifetime;
    Task? run;
    Bridge bridge=new();
    bool dragging,quitting,closing,starting;
    float meter,micMeter;
    string lastHint="";
    float ScaleFactor => DeviceDpi/96f;
    int Px(int x) => (int)Math.Round(x*ScaleFactor);
    bool Live => lifetime!=null && !lifetime.IsCancellationRequested;

    internal Player(bool minimized,bool preview)
    {
        this.minimized=minimized;this.preview=preview;
        AutoScaleMode=AutoScaleMode.None;
        StartPosition=FormStartPosition.CenterScreen;
        FormBorderStyle=FormBorderStyle.FixedSingle;
        MaximizeBox=false;
        DoubleBuffered=true;
        BackColor=Canvas;
        Text="音频桥";
        Icon=Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        if (minimized) { ShowInTaskbar=false; WindowState=FormWindowState.Minimized; }
        if (File.Exists(gainFile) && int.TryParse(File.ReadAllText(gainFile),out int value))
            bridge.Gain=Math.Clamp(value,0,100);

        toggle=new("停止传输",async (_,_)=>await Toggle()) {Primary=true,TabIndex=0};
        test=new("试听",(_,_)=>Tone()) {TabIndex=1};
        hide=new("收起到托盘",(_,_)=>ToTray()) {TabIndex=2};
        config=new("连接设置",async (_,_)=>await Configure()){TabIndex=3};
        micOnly.Font=new Font("Microsoft YaHei UI",10);
        micOnly.Checked=!preview && LinkConfig.MicOnly;
        micOnly.CheckedChanged+=(_,_)=>{
            bridge.MicOnly=micOnly.Checked;
            try{LinkConfig.SetMicOnly(micOnly.Checked);}catch(IOException){}catch(UnauthorizedAccessException){}
            RefreshUi();
        };
        Controls.AddRange([toggle,test,hide,config,micOnly]);
        balloon.SetToolTip(micOnly,"暂停采集电脑声音，只接收手机麦克风。请在手机上开启麦克风。");
        balloon.SetToolTip(test,"仅在手机蓝牙耳机中播放一段短提示音");
        balloon.SetToolTip(hide,"双击托盘图标可以重新打开窗口，关闭窗口则退出程序");
        var menu=new ContextMenuStrip();
        menu.Items.Add("打开音频桥",null,(_,_)=>Restore());
        menu.Items.Add(trayTest);
        menu.Items.Add(traySwitch);
        menu.Items.Add("连接设置",null,async (_,_)=>{Restore();await Configure();});
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出",null,(_,_)=>Close());
        traySwitch.Click+=async (_,_)=>await Toggle();
        trayTest.Click+=(_,_)=>Tone();
        tray=new NotifyIcon { Icon=Icon,Text="音频桥",ContextMenuStrip=menu,Visible=!preview };
        tray.MouseClick+=(_,e)=>{if (e.Button==MouseButtons.Left) Restore();};
        pulse.Tick+=(_,_)=>RefreshUi();
        Shown+=(_,_)=>{
            if(preview) return;
            if(minimized) ToTray();
            StartBridge();
            pulse.Start();
            RefreshUi();
        };
        FormClosing+=ClosePlayer;
        FormClosed+=(_,_)=>{ pulse.Dispose(); tray.Visible=false; tray.Dispose(); menu.Dispose(); balloon.Dispose(); };
        PositionUi();
        DpiChanged+=(_,_)=>BeginInvoke(PositionUi);
        HandleCreated+=(_,_)=>PositionUi();
    }
    void PositionUi()
    {
        ClientSize=new(Px(W),Px(H));
        micOnly.Location=new(Px(434)-micOnly.PreferredSize.Width,Px(277)-micOnly.PreferredSize.Height/2);
        toggle.SetBounds(Px(25),Px(453),Px(178),Px(46));
        test.SetBounds(Px(214),Px(453),Px(96),Px(46));
        hide.SetBounds(Px(321),Px(453),Px(132),Px(46));
        config.SetBounds(Px(349),Px(509),Px(104),Px(34));
        Invalidate();
    }
    async Task Configure()
    {
        if(starting||closing)return;
        using var dialog=new Form {Text="连接设置", ClientSize=new Size(Px(392),Px(398)),
            BackColor=Canvas,StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,
            FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,
            AutoScaleMode=AutoScaleMode.None,Font=new Font("Microsoft YaHei UI",10)};
        void Add(Control c,int x,int y,int w,int h) {
            c.SetBounds(Px(x),Px(y),Px(w),Px(h));dialog.Controls.Add(c);
        }
        Add(new Label{Text="上次连接的手机地址（可留空）",ForeColor=Ink},22,18,350,24);
        var addr=new TextBox {Text=LinkConfig.Endpoint,PlaceholderText="自动发现已配对的手机"};
        Add(addr,22,44,348,32);
        Add(new Label{Text="配对密钥（已配对时留空）",ForeColor=Ink},22,89,350,24);
        var key=new TextBox {UseSystemPasswordChar=true,MaxLength=128};
        Add(key,22,116,348,32);
        Add(new Label{Text="IP 变化后会自动查找手机。若网络限制自动发现，可填写手机首页显示的地址。", ForeColor=Muted},22,156,348,61);
        using var mic=new MicReceiver();
        Add(new Label{Text=mic.Ready?"手机麦克风 · 已检测到输入设备":"手机麦克风 · 设备不可用",ForeColor=Ink},22,215,348,24);
        Add(new Label{Text=mic.Ready?mic.InputName:VirtualMic.Steam,ForeColor=mic.Ready?Teal:Muted,AutoEllipsis=true},22,244,348,25);
        string help=mic.Ready?"在 QQ 或会议软件中选择上面的输入设备。音频桥不会更改 Windows 默认麦克风。":
            "请在 Windows 中启用此设备的播放和录音端，再保存并连接。仅用耳机听电脑声音时无需此设备。";
        Add(new Label{Text=help,ForeColor=Muted},22,274,348,58);
        var save=new ActionButton("保存并连接",(_,_)=>{
            if(addr.Text.Trim().Length>0 && !LinkConfig.Local(addr.Text.Trim())){
                MessageBox.Show(dialog,"请留空自动发现，或填写手机的局域网 IPv4 地址。");return;
            }
            try {LinkConfig.Save(addr.Text.Trim(),key.Text.Trim());dialog.DialogResult=DialogResult.OK;}
            catch(FormatException){MessageBox.Show(dialog,"请从手机复制完整的配对密钥。");}
            catch(IOException ex){MessageBox.Show(dialog,ex.Message);}
        }){Primary=true};
        Add(save,22,335,348,43);dialog.AcceptButton=save;
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        await StopBridge(); StartBridge();
    }
    void ToTray()
    {
        Hide();
        ShowInTaskbar=false;
    }
    void Restore()
    {
        if(closing) return;
        ShowInTaskbar=true;
        WindowState=FormWindowState.Normal;
        Show(); Activate(); BringToFront(); Invalidate();
    }
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if(IsHandleCreated && WindowState==FormWindowState.Minimized && Visible) ToTray();
    }
    void SaveVolume()
    {
        try {
            Directory.CreateDirectory(LinkConfig.Folder);
            File.WriteAllText(gainFile,bridge.Gain.ToString());
        } catch(IOException) { } catch(UnauthorizedAccessException) { }
    }
    void StartBridge()
    {
        if (Live || closing) return;
        lifetime=new CancellationTokenSource();
        var token=lifetime.Token;
        bridge=new Bridge { Gain=bridge.Gain, State=new("START"),MicOnly=micOnly.Checked };
        run=Task.Run(()=>bridge.Run(token));
    }
    async Task StopBridge()
    {
        var cts=lifetime;
        if (cts==null) return;
        cts.Cancel();
        if (run!=null) {
            try { await run.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
        if (cts==lifetime) { lifetime=null; cts.Dispose(); }
        bridge.State=new("OFF");
    }
    async Task Toggle()
    {
        if(starting || closing) return;
        starting=true;
        toggle.Enabled=traySwitch.Enabled=false;
        if(Live) await StopBridge(); else StartBridge();
        starting=false;
        if(closing) return;
        toggle.Enabled=traySwitch.Enabled=true;
        RefreshUi();
    }
    async void ClosePlayer(object? sender,FormClosingEventArgs e)
    {
        if (quitting || preview) return;
        e.Cancel=true;
        if (closing) return;
        closing=true;
        pulse.Stop();
        tray.Visible=false;
        SaveVolume();
        Hide();
        await Task.Yield();
        await StopBridge();
        quitting=true;
        Close();
    }
    void Tone() => Interlocked.Exchange(ref bridge.Beep,1);
    static string Status(MonitorState s) => s.Code switch {
        "MIC_ONLY" or "WAIT" => "已连接",
        "PLAY" => s.Volume==0 ? "手机已静音" : "已连接",
        "KEY" => "等待配对",
        "SEARCH" => "查找手机",
        "NO_SCO" => "切换模式",
        "CALL" => "通话暂停",
        "OFF" => "已停止",
        "RETRY" => "正在重连",
        _ => "连接中"
    };
    string Hint(MonitorState s) => s.Code switch {
        "OFF" => "点击开始传输，连接已配对的手机。",
        "MIC_ONLY" => "已暂停采集电脑声音，可单独使用手机麦克风。",
        "WAIT" => "播放电脑声音需连接蓝牙耳机。麦克风可单独使用。",
        "CALL" => "手机正在通话，结束后会自动继续播放。",
        "RETRY" => "请确认手机已开始连接，两端连接同一局域网。",
        "SEARCH" => "正在局域网内查找已配对的手机。请打开手机端。",
        "KEY" => "请在连接设置粘贴手机端「配对新电脑」的密钥。",
        "NO_SCO" => "通话通道无法使用，请在手机切回视频模式。",
        "PLAY" when s.Volume==0 => "手机已静音，请用手机音量键调高音量。",
        "PLAY" when bridge.Gain==0 => "传输音量为零，请向右拖动下方滑块。",
        "PLAY" when s.Peak>2 || meter>0.05 => "蓝牙耳机正在播放电脑声音。",
        "PLAY" => "已就绪，可在电脑上播放音乐或点击试听。",
        "WARM" => "正在确认手机的蓝牙输出。",
        _ => "正在连接同一局域网内的手机。"
    };
    void RefreshUi()
    {
        if (Program.Exit.WaitOne(0)) { Close(); return; }
        if (Program.Reveal.WaitOne(0)) Restore();
        var s=bridge.State;
        string status=Status(s), tip="音频桥 · "+status+(bridge.Mic.Live?" · 麦克风已开启":"");
        if (tray.Text!=tip) tray.Text=tip;
        string label=Live ? "停止传输":"开始传输";
        if (toggle.Text!=label) traySwitch.Text=toggle.Text=label;
        test.Enabled=trayTest.Enabled=!bridge.MicOnly && s.Code=="PLAY" && bridge.Gain>0;
        if(!Visible) return;
        meter=Level(meter,s.Code=="PLAY"?s.Peak:0);
        micMeter=Level(micMeter,bridge.Mic.Peak);
        if (lastHint!=s.Detail) {
            lastHint=s.Detail;
            balloon.SetToolTip(this,lastHint);
        }
        Invalidate();
    }
    static float Level(float old,int peak)
    {
        var current=Math.Max(old*0.67f,peak>2?Math.Clamp((float)(1+Math.Log10(peak/32768.0)/3),0,1):0);
        return current<0.02f?0:current;
    }
    void ChangeVolume(int v)
    {
        bridge.Gain=Math.Clamp(v,0,100);
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Left && e.Y>=Px(400) && e.Y<=Px(441) && e.X>=Px(20) && e.X<=Px(458)) {
            Capture=dragging=true;
            ChangeVolume((int)Math.Round((e.X/ScaleFactor-32)*100/414));
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor=e.Y>=Px(400)&&e.Y<=Px(441)? Cursors.Hand : Cursors.Default;
        if(dragging) ChangeVolume((int)Math.Round((e.X/ScaleFactor-32)*100/414));
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(dragging) { Capture=dragging=false; SaveVolume(); }
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys keyData)
    {
        if (keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down) {
            ChangeVolume(bridge.Gain+(keyData is Keys.Up or Keys.Right ? 2:-2));
            return true;
        }
        return base.ProcessCmdKey(ref msg,keyData);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        g.ScaleTransform(ScaleFactor,ScaleFactor);
        var s=bridge.State;
        bool connected=s.Code is "PLAY" or "WAIT" or "MIC_ONLY", unavailable=s.Code is "RETRY" or "KEY" or "CALL" or "NO_SCO";
        void Label(string text,float x,float y,float width,float size,Color c,bool bold=false,bool right=false) {
            using var font=new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular,GraphicsUnit.Pixel);
            using var brush=new SolidBrush(c);
            using var format=new StringFormat { Alignment=right ? StringAlignment.Far:StringAlignment.Near,
                LineAlignment=StringAlignment.Center, FormatFlags=StringFormatFlags.NoWrap,Trimming=StringTrimming.EllipsisCharacter };
            g.DrawString(text,font,brush,new RectangleF(x,y,width,28),format);
        }
        Logo(g,25,23,46);
        Label("音频桥",82,19,200,21,Ink,true);
        Label("双向音频  /  局域网直连",83,43,260,12,Muted);
        Color dot=unavailable? Color.FromArgb(155,88,0):connected? Teal:Muted;
        Color pill=unavailable? Color.FromArgb(255,239,211):connected? Color.FromArgb(213,243,233):Divider;
        Fill(g,pill,350,29,103,32,16);
        Fill(g,dot,363,41,8,8,4);
        Label(Status(s),377,30,75,13,dot,true);

        Fill(g,Divider,24,87,430,149,17);
        Fill(g,Color.White,25,88,428,147,16);
        Label("手机接收电平",43,101,176,14,Ink,true);
        Label(s.Code=="PLAY" && s.Max>0 ? $"手机音量  {s.Volume} / {s.Max}" : "手机音量  —",235,101,199,13,Muted,false,true);
        void Meter(float level,int y){
            for(int i=0; i<44; ++i) {
                Color c=i<Math.Round(level*44) ? (i>=40 ? Color.FromArgb(234,161,48):Color.FromArgb(16,157,134)) : Color.FromArgb(223,234,234);
                Fill(g,c,45+8.85f*i,y,6.1f,18,2);
            }
        }
        Meter(meter,137);
        Label(Hint(s),43,160,393,13.5f,Ink);
        Fill(g,Divider,45,193,388,1,0.5f);
        Label(s.Link.Length>0 ? s.Link : "Wi-Fi  ·  自动发现",43,199,206,12.3f,Muted);
        Label(s.Code=="PLAY" ? $"缓冲 {s.Buffer} ms  ·  单声道" : "48 kHz  ·  单声道",258,199,176,12.3f,Muted,false,true);

        var mic=bridge.Mic;
        Fill(g,Divider,24,248,430,108,17);
        Fill(g,Color.White,25,249,428,106,16);
        Label("手机麦克风",43,263,105,14,Ink,true);
        Label(mic.Live?"传输中":mic.Error!=""?"不可用":"已关闭",143,263,110,13,mic.Live?Teal:Muted);
        Meter(micMeter,298);
        string info=mic.Error!=""?mic.Error:mic.Live?"输入设备  ·  "+mic.Input:
            mic.Input!=""?"在手机上点「开启麦克风」，无需连接耳机。":"连接后可在手机上开启麦克风。";
        Label(info,43,320,395,13,Ink);
        Label("电脑传输音量",24,370,185,14.5f,Ink,true);
        Label(bridge.Gain+"%",288,370,167,15,Teal,true,true);
        float center=32+414*bridge.Gain/100f;
        Fill(g,Color.FromArgb(211,223,226),28,415,422,7,3.5f);
        Fill(g,Teal,28,415,center-24,7,3.5f);
        Fill(g,Teal,center-10,408.5f,20,20,10);
        Fill(g,Color.White,center-5,413.5f,10,10,5);
        Label(mic.Live?"可在手机或通知栏关闭麦克风。":mic.Input!="" && mic.Error==""?"输入设备  ·  "+mic.Input:
            "仅用耳机时，可静音 Windows 主音量。",24,511,315,12.5f,Muted);
    }
#if DEBUG
    internal void Preview()
    {
        Show();
        bridge.Gain=75;
        bridge.State=new("PLAY","192.168.172.115  ·  视频","",0,8,25,3210,24);
        bridge.Mic=new("麦克风 (Steam Streaming Microphone)",Live:true);
        micMeter=0.48f;
        meter=0.615f;
        using var img=new Bitmap(ClientSize.Width,ClientSize.Height);
        using var g=Graphics.FromImage(img);
        g.Clear(Canvas);
        OnPaint(new PaintEventArgs(g,ClientRectangle));
        g.ResetTransform();
        foreach(Control control in Controls) {
            using var item=new Bitmap(control.Width,control.Height);
            control.DrawToBitmap(item,control.ClientRectangle);
            g.DrawImageUnscaled(item,control.Location);
        }
        img.Save("obj/preview.png",ImageFormat.Png);
        Close();
    }
#endif
}
