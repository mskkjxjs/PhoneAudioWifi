using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal static class Program
{
    const string SignalName = @"Local\PhoneAudioWifi_1f759a77_";
    internal static readonly EventWaitHandle Reveal = new(false,EventResetMode.AutoReset,SignalName+"Show");
    internal static readonly EventWaitHandle Exit = new(false,EventResetMode.AutoReset,SignalName+"Exit");
    [STAThread]
    public static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
#if DEBUG
        if(args.Contains("--probe")){
            var key=args.Contains("--unpaired") ? System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) : LinkConfig.Secret;
            string cached=args.Contains("--cached") ? LinkConfig.Endpoint:"";
            var sw=System.Diagnostics.Stopwatch.StartNew();
            foreach(var n in Discovery.Interfaces())
                Console.WriteLine($"Local {n.Local}/{n.Prefix} broadcast {n.Broadcast}");
            var found=Discovery.Find(key,cached,CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"Discovery {found?.ToString()??"none"} after {sw.ElapsedMilliseconds} ms");
            return;
        }
        if (args.Contains("--icon")) { Art.CreateIcon(); return; }
        if (args.Contains("--preview")) {
            using var form = new Player(false, true);
            form.Preview();
            return;
        }
#endif
        using var mutex = new Mutex(true,SignalName+"Mutex",out bool first);
        if (!first) {
            if (args.Contains("--exit")) Exit.Set();
            else Reveal.Set();
            return;
        }
        if (args.Contains("--exit")) return;
        try { Application.Run(new Player(args.Contains("--tray"),false)); }
        finally { mutex.ReleaseMutex(); }
    }
}

internal static class Art
{
    internal static readonly Color Teal = Color.FromArgb(0,112,101);
    internal static readonly Color Ink = Color.FromArgb(24,40,52);
    internal static readonly Color Muted = Color.FromArgb(83,101,115);
    internal static readonly Color Divider = Color.FromArgb(224,231,234);
    internal static readonly Color Canvas = Color.FromArgb(244,247,248);

    internal static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d=Math.Min(2*r,Math.Min(w,h));
        path.AddArc(x,y,d,d,180,90);
        path.AddArc(x+w-d,y,d,d,270,90);
        path.AddArc(x+w-d,y+h-d,d,d,0,90);
        path.AddArc(x,y+h-d,d,d,90,90);
        path.CloseFigure();
        return path;
    }
    internal static void Fill(Graphics g,Color color,float x,float y,float w,float h,float r)
    {
        using var path=Rounded(x,y,w,h,r);
        using var brush=new SolidBrush(color);
        g.FillPath(brush,path);
    }
    internal static void Logo(Graphics g,float x,float y,float size)
    {
        var saved=g.Save();
        g.TranslateTransform(x,y);
        g.ScaleTransform(size/48,size/48);
        Fill(g,Teal,0,0,48,48,13);
        using var white=new Pen(Color.White,3.3f) { StartCap=LineCap.Round, EndCap=LineCap.Round };
        g.DrawArc(white,10,9,28,28,180,180);
        Fill(g,Color.White,8.4f,21,7.8f,14,3.9f);
        Fill(g,Color.White,31.8f,21,7.8f,14,3.9f);
        Fill(g,Color.FromArgb(137,249,217),22.5f,19,3,18,1.5f);
        Fill(g,Color.FromArgb(137,249,217),18.2f,24,2.4f,8,1.2f);
        Fill(g,Color.FromArgb(137,249,217),27.4f,24,2.4f,8,1.2f);
        g.Restore(saved);
    }
#if DEBUG
    internal static void CreateIcon()
    {
        using var output=new BinaryWriter(File.Create("PhoneAudio.ico"));
        int[] sizes={16,24,32,48,64,128,256};
        output.Write((ushort)0); output.Write((ushort)1); output.Write((ushort)sizes.Length);
        var all=new List<byte[]>();
        int offset=6+16*sizes.Length;
        foreach (int s in sizes)
        {
            using var bitmap=new Bitmap(s,s,PixelFormat.Format32bppArgb);
            using var g=Graphics.FromImage(bitmap);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Logo(g,0,0,s);
            using var encoded=new MemoryStream();
            bitmap.Save(encoded,ImageFormat.Png);
            byte[] data=encoded.ToArray();
            output.Write((byte)s);output.Write((byte)s);output.Write((ushort)0);
            output.Write((ushort)1);output.Write((ushort)32);
            output.Write(data.Length);output.Write(offset);offset+=data.Length;
            all.Add(data);
        }
        foreach (var data in all) output.Write(data);
    }
#endif
}

internal sealed class ActionButton : Button
{
    internal bool Primary;
    bool hovered,down;
    internal ActionButton(string caption,EventHandler onClick)
    {
        Text=caption;
        FlatStyle=FlatStyle.Flat;
        FlatAppearance.BorderSize=0;
        Cursor=Cursors.Hand;
        UseVisualStyleBackColor=false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint|ControlStyles.ResizeRedraw,true);
        Click+=onClick;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(Art.Canvas);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        float s=DeviceDpi/96f;
        Color bg=!Enabled ? Color.FromArgb(229,234,236) : Primary ?
            down ? Color.FromArgb(0,72,64) : hovered ? Color.FromArgb(0,93,83) : Art.Teal :
            down ? Color.FromArgb(212,230,226) : hovered ? Color.FromArgb(235,248,245) : Color.White;
        using var path=Art.Rounded(1,1,Width-2,Height-2,10*s);
        using var brush=new SolidBrush(bg);
        g.FillPath(brush,path);
        if (!Primary) {
            using var pen=new Pen(Color.FromArgb(209,221,223),s);
            g.DrawPath(pen,path);
        }
        using var font=new Font("Microsoft YaHei UI",14*s,FontStyle.Bold,GraphicsUnit.Pixel);
        TextRenderer.DrawText(g,Text,font,ClientRectangle,!Enabled? Art.Muted:Primary? Color.White:Art.Teal,
            TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
        if(Focused&&ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-6,-6));
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered=true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered=down=false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down=true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down=false; Invalidate(); }
}
