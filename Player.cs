using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Drawing.Imaging;
using static Art;

internal sealed class Player : Form
{
    const int W=478,H=436;
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer pulse=new() { Interval=100 };
    readonly ActionButton toggle,test,hide;
    readonly ActionButton config;
    readonly ToolStripMenuItem traySwitch=new("停止传输");
    readonly ToolStripMenuItem trayTest=new("播放试听音");
    readonly ToolTip balloon=new(){AutoPopDelay=10000};
    readonly bool minimized,preview;
    readonly string gainFile=Path.Combine(LinkConfig.Folder,"volume.txt");
    CancellationTokenSource? lifetime;
    Task? run;
    Bridge bridge=new();
    bool dragging,quitting,closing,starting;
    float meter;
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
        Text="耳机桥 WiFi";
        Icon=Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        if (minimized) { ShowInTaskbar=false; WindowState=FormWindowState.Minimized; }
        if (File.Exists(gainFile) && int.TryParse(File.ReadAllText(gainFile),out int value))
            bridge.Gain=Math.Clamp(value,0,100);

        toggle=new("停止传输",async (_,_)=>await Toggle()) {Primary=true,TabIndex=0};
        test=new("试听",(_,_)=>Tone()) {TabIndex=1};
        hide=new("收起到托盘",(_,_)=>ToTray()) {TabIndex=2};
        config=new("连接设置",async (_,_)=>await Configure()){TabIndex=3};
        Controls.AddRange([toggle,test,hide,config]);
        balloon.SetToolTip(test,"仅在手机蓝牙耳机中播放一段短提示音");
        balloon.SetToolTip(hide,"双击托盘图标可以重新打开窗口，关闭窗口则退出程序");
        var menu=new ContextMenuStrip();
        menu.Items.Add("打开耳机桥 WiFi",null,(_,_)=>Restore());
        menu.Items.Add(trayTest);
        menu.Items.Add(traySwitch);
        menu.Items.Add("连接设置",null,async (_,_)=>{Restore();await Configure();});
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出",null,(_,_)=>Close());
        traySwitch.Click+=async (_,_)=>await Toggle();
        trayTest.Click+=(_,_)=>Tone();
        tray=new NotifyIcon { Icon=Icon,Text="耳机桥 WiFi",ContextMenuStrip=menu,Visible=!preview };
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
        toggle.SetBounds(Px(25),Px(333),Px(178),Px(46));
        test.SetBounds(Px(214),Px(333),Px(96),Px(46));
        hide.SetBounds(Px(321),Px(333),Px(132),Px(46));
        config.SetBounds(Px(349),Px(389),Px(104),Px(34));
        Invalidate();
    }
    async Task Configure()
    {
        if(starting||closing)return;
        using var dialog=new Form {Text="连接设置", ClientSize=new Size(Px(392),Px(285)),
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
        var save=new ActionButton("保存并连接",(_,_)=>{
            if(addr.Text.Trim().Length>0 && !LinkConfig.Local(addr.Text.Trim())){
                MessageBox.Show(dialog,"请留空自动发现，或填写手机的局域网 IPv4 地址。");return;
            }
            try {LinkConfig.Save(addr.Text.Trim(),key.Text.Trim());dialog.DialogResult=DialogResult.OK;}
            catch(FormatException){MessageBox.Show(dialog,"请从手机复制完整的配对密钥。");}
            catch(IOException ex){MessageBox.Show(dialog,ex.Message);}
        }){Primary=true};
        Add(save,22,222,348,43);dialog.AcceptButton=save;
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
        bridge=new Bridge { Gain=bridge.Gain, State=new("START") };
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
        "PLAY" => s.Volume==0 ? "手机已静音" : "已连接",
        "KEY" => "等待配对",
        "SEARCH" => "查找手机",
        "NO_SCO" => "切换模式",
        "CALL" => "通话暂停",
        "OFF" => "已停止",
        "WAIT" => "等待耳机",
        "RETRY" => "正在重连",
        _ => "连接中"
    };
    string Hint(MonitorState s) => s.Code switch {
        "OFF" => "开始传输后，电脑声音会送到手机的蓝牙耳机。",
        "WAIT" => "请将蓝牙耳机连接到手机，并开启媒体音频。",
        "CALL" => "手机正在通话，结束后会自动继续播放。",
        "RETRY" => "请确认手机已开启接收，两端连接同一局域网。",
        "SEARCH" => "正在局域网内查找已配对的手机。请保持手机端接收。",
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
        string status=Status(s), tip="耳机桥 WiFi · "+status;
        if (tray.Text!=tip) tray.Text=tip;
        string label=Live ? "停止传输":"开始传输";
        if (toggle.Text!=label) traySwitch.Text=toggle.Text=label;
        test.Enabled=trayTest.Enabled=s.Code=="PLAY" && bridge.Gain>0;
        if(!Visible) return;
        meter=Math.Max(meter*0.67f,s.Peak>2 ? Math.Clamp((float)(1+Math.Log10(s.Peak/32768.0)/3),0,1):0);
        if (meter<0.02f) meter=0;
        if (lastHint!=s.Detail) {
            lastHint=s.Detail;
            balloon.SetToolTip(this,lastHint);
        }
        Invalidate();
    }
    void ChangeVolume(int v)
    {
        bridge.Gain=Math.Clamp(v,0,100);
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Left && e.Y>=Px(280) && e.Y<=Px(321) && e.X>=Px(20) && e.X<=Px(458)) {
            Capture=dragging=true;
            ChangeVolume((int)Math.Round((e.X/ScaleFactor-32)*100/414));
        }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor=e.Y>=Px(280)&&e.Y<=Px(321)? Cursors.Hand : Cursors.Default;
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
        bool connected=s.Code=="PLAY", unavailable=s.Code is "RETRY" or "WAIT" or "KEY" or "CALL" or "NO_SCO";
        void Label(string text,float x,float y,float width,float size,Color c,bool bold=false,bool right=false) {
            using var font=new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular,GraphicsUnit.Pixel);
            using var brush=new SolidBrush(c);
            using var format=new StringFormat { Alignment=right ? StringAlignment.Far:StringAlignment.Near,
                LineAlignment=StringAlignment.Center, FormatFlags=StringFormatFlags.NoWrap,Trimming=StringTrimming.EllipsisCharacter };
            g.DrawString(text,font,brush,new RectangleF(x,y,width,28),format);
        }
        Logo(g,25,23,46);
        Label("耳机桥 WiFi",82,19,200,21,Ink,true);
        Label("电脑音频  /  局域网直连",83,43,260,12,Muted);
        Color dot=unavailable? Color.FromArgb(155,88,0):connected? Teal:Muted;
        Color pill=unavailable? Color.FromArgb(255,239,211):connected? Color.FromArgb(213,243,233):Divider;
        Fill(g,pill,350,29,103,32,16);
        Fill(g,dot,363,41,8,8,4);
        Label(Status(s),377,30,75,13,dot,true);

        Fill(g,Divider,24,87,430,149,17);
        Fill(g,Color.White,25,88,428,147,16);
        Label("手机接收电平",43,101,176,14,Ink,true);
        Label(s.Max>0 ? $"手机音量  {s.Volume} / {s.Max}" : "手机音量  —",235,101,199,13,Muted,false,true);
        for(int i=0; i<44; ++i) {
            Color c=i<Math.Round(meter*44) ? (i>=40 ? Color.FromArgb(234,161,48):Color.FromArgb(16,157,134)) : Color.FromArgb(223,234,234);
            Fill(g,c,45+8.85f*i,137,6.1f,18,2);
        }
        Label(Hint(s),43,160,393,13.5f,Ink);
        Fill(g,Divider,45,193,388,1,0.5f);
        Label(s.Link.Length>0 ? s.Link : "Wi-Fi  ·  自动发现",43,199,206,12.3f,Muted);
        Label(s.Code=="PLAY" ? $"缓冲 {s.Buffer} ms  ·  单声道" : "48 kHz  ·  单声道",258,199,176,12.3f,Muted,false,true);

        Label("传输音量",24,250,185,14.5f,Ink,true);
        Label(bridge.Gain+"%",288,250,167,15,Teal,true,true);
        float center=32+414*bridge.Gain/100f;
        Fill(g,Color.FromArgb(211,223,226),28,295,422,7,3.5f);
        Fill(g,Teal,28,295,center-24,7,3.5f);
        Fill(g,Teal,center-10,288.5f,20,20,10);
        Fill(g,Color.White,center-5,293.5f,10,10,5);
        Label("仅用耳机时，可静音 Windows 主音量。",24,391,315,12.5f,Muted);
    }
#if DEBUG
    internal void Preview()
    {
        Show();
        bridge.State=new("PLAY","192.168.172.115  ·  视频","",0,8,25,3210,24);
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
