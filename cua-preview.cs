using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        SetProcessDPIAware();
        try
        {
            if (args.Length >= 1 && args[0] == "stop")
            {
                string me = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(me))
                {
                    try { if (p.Id != System.Diagnostics.Process.GetCurrentProcess().Id) p.Kill(); } catch { }
                }
                return;
            }
            if (args.Length < 2 || args[0] != "watch") { Log("usage: cua-preview watch <hwnd> [longEdge] [x] [y] [--port N] [--idle ms]"); return; }
            long h;
            if (!long.TryParse(args[1], out h)) { Log("bad hwnd"); return; }
            int longEdge = 360;
            int? px = null, py = null;
            int port = 8790, idle = 15000;
            int posIndex = 0;
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length) { int.TryParse(args[++i], out port); continue; }
                if (args[i] == "--idle" && i + 1 < args.Length) { int.TryParse(args[++i], out idle); continue; }
                int v;
                if (int.TryParse(args[i], out v))
                {
                    if (posIndex == 0) longEdge = v;
                    else if (posIndex == 1) px = v;
                    else if (posIndex == 2) py = v;
                    posIndex++;
                }
            }
            Application.EnableVisualStyles();
            Application.Run(new PreviewForm(new IntPtr(h), Math.Max(240, Math.Min(720, longEdge)), px, py, port, idle));
        }
        catch (Exception ex) { Log("fatal: " + ex); }
    }

    public static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cua-preview.log"), DateTime.Now.ToString("HH:mm:ss ") + s + "\r\n"); }
        catch { }
    }
}

class MiniHttp
{
    TcpListener listener;
    int port;
    Action<string, string, string, Action<int, string>> handler;

    public int Port { get { return port; } }

    public bool Start(int startPort, Action<string, string, string, Action<int, string>> h)
    {
        handler = h;
        for (int p = startPort; p < startPort + 30; p++)
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, p);
                listener.Start();
                port = p;
                Thread t = new Thread(Loop);
                t.IsBackground = true;
                t.Start();
                return true;
            }
            catch { }
        }
        return false;
    }

    void Loop()
    {
        while (true)
        {
            try
            {
                TcpClient c = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(delegate(object o) { Handle((TcpClient)o); }, c);
            }
            catch { break; }
        }
    }

    static int FindHeaderEnd(byte[] b, int n)
    {
        for (int i = 0; i + 3 < n; i++)
            if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
        return -1;
    }

    void Handle(TcpClient c)
    {
        try
        {
            using (c)
            {
                c.ReceiveTimeout = 3000;
                NetworkStream ns = c.GetStream();
                byte[] buf = new byte[65536];
                int total = 0;
                int headerEnd = -1;
                while (headerEnd < 0)
                {
                    int n = ns.Read(buf, total, buf.Length - total);
                    if (n <= 0) break;
                    total += n;
                    headerEnd = FindHeaderEnd(buf, total);
                }
                if (headerEnd < 0) return;
                string head = Encoding.UTF8.GetString(buf, 0, headerEnd);
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] rl = lines[0].Split(' ');
                if (rl.Length < 2) return;
                string method = rl[0];
                string path = rl[1];
                int contentLength = 0;
                foreach (string l in lines)
                {
                    if (l.ToLowerInvariant().StartsWith("content-length:"))
                        int.TryParse(l.Substring(15).Trim(), out contentLength);
                }
                int bodyStart = headerEnd + 4;
                int need = bodyStart + contentLength;
                while (total < need && total < buf.Length)
                {
                    int n = ns.Read(buf, total, Math.Min(buf.Length - total, 65536));
                    if (n <= 0) break;
                    total += n;
                }
                string body = contentLength > 0 ? Encoding.UTF8.GetString(buf, bodyStart, Math.Max(0, Math.Min(contentLength, total - bodyStart))) : "";
                int code = 200;
                string resp = "{\"ok\":true}";
                handler(method, path, body, delegate(int c2, string r) { code = c2; resp = r; });
                byte[] outb = Encoding.UTF8.GetBytes("HTTP/1.1 " + code + " OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + Encoding.UTF8.GetByteCount(resp) + "\r\nConnection: close\r\n\r\n" + resp);
                ns.Write(outb, 0, outb.Length);
                ns.Flush();
            }
        }
        catch { }
    }
}

class PreviewForm : Form
{
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct DWM_THUMBNAIL_PROPERTIES
    {
        public int dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        public int fVisible;
        public int fSourceClientAreaOnly;
    }
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr phThumbnailId);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnailId, ref DWM_THUMBNAIL_PROPERTIES props);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    const int DWM_TNP_RECTDESTINATION = 0x1;
    const int DWM_TNP_OPACITY = 0x4;
    const int DWM_TNP_VISIBLE = 0x8;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;

    IntPtr src;
    IntPtr thumb = IntPtr.Zero;
    double aspect;
    double srcW = 1, srcH = 1;
    int longEdge;
    string srcTitle = "";
    bool showBar = false;
    bool dragging = false;
    bool resizing = false;
    Point dragOffset;
    System.Windows.Forms.Timer checkTimer;
    System.Windows.Forms.Timer animTimer;

    // pointer overlay state
    double ptrLx, ptrLy;            // source-window-local coordinates (window rect px)
    bool hasPointer = false;
    DateTime lastPointerUtc = DateTime.MinValue;
    DateTime clickUtc = DateTime.MinValue;
    double clickLx, clickLy;
    int idleMs = 15000;
    MiniHttp http;
    int wantedPort = 8790;
    PointerOverlay overlay;

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public PreviewForm(IntPtr srcHwnd, int edge, int? x, int? y, int port, int idle)
    {
        src = srcHwnd;
        longEdge = edge;
        idleMs = idle;
        wantedPort = port;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(20, 20, 20);
        DoubleBuffered = true;
        Text = "CuaPreview";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

        RECT r;
        if (GetWindowRect(src, out r))
        {
            double w = Math.Max(1, r.Right - r.Left), h = Math.Max(1, r.Bottom - r.Top);
            srcW = w; srcH = h;
            aspect = w / h;
            ClientSize = ComputeSize(edge);
        }
        else
        {
            aspect = 16.0 / 9.0;
            ClientSize = new Size(360, 225);
        }
        StringBuilder sb = new StringBuilder(512);
        GetWindowText(src, sb, sb.Capacity);
        srcTitle = sb.ToString();
        if (srcTitle.Length > 46) srcTitle = srcTitle.Substring(0, 45) + "…";

        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        int px2 = x ?? (wa.Right - ClientSize.Width - 24);
        int py2 = y ?? (wa.Top + 24);
        Location = new Point(px2, py2);

        checkTimer = new System.Windows.Forms.Timer();
        checkTimer.Interval = 400;
        checkTimer.Tick += delegate { if (!IsWindow(src)) { Program.Log("source window gone, closing"); Close(); } };

        animTimer = new System.Windows.Forms.Timer();
        animTimer.Interval = 33;
        animTimer.Tick += delegate
        {
            if (hasPointer)
            {
                if ((DateTime.UtcNow - lastPointerUtc).TotalMilliseconds > idleMs)
                {
                    hasPointer = false;
                    Program.Log("pointer idle-hidden");
                }
                RefreshOverlay();
            }
        };
    }

    Size ComputeSize(int edgeArg)
    {
        double edge = edgeArg;
        // never upscale past the source window's native pixel size
        double nativeLong = Math.Max(srcW, srcH);
        if (nativeLong > 0 && edge > nativeLong) edge = nativeLong;
        int w, h;
        if (aspect >= 1.0) { w = (int)Math.Round(edge); h = (int)Math.Round(edge / aspect); }
        else { h = (int)Math.Round(edge); w = (int)Math.Round(edge * aspect); }
        return new Size(Math.Max(80, w), Math.Max(60, h));
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        int hr = DwmRegisterThumbnail(this.Handle, src, out thumb);
        Program.Log("DwmRegisterThumbnail hr=" + hr + " src=" + src + " size=" + ClientSize.Width + "x" + ClientSize.Height);
        if (hr != 0) thumb = IntPtr.Zero;
        UpdateThumb();
        checkTimer.Start();
        animTimer.Start();
        http = new MiniHttp();
        if (http.Start(wantedPort, HandleHttp)) Program.Log("http listening 127.0.0.1:" + http.Port);
        else Program.Log("http bind failed from port " + wantedPort);
        overlay = new PointerOverlay(this);
        overlay.Show(this);
        overlay.Bounds = Bounds;
        overlay.Render();
    }

    public void DrawPointerOn(Graphics g, int w, int h)
    {
        if (!hasPointer) return;
        RECT r;
        double sw = 1, sh = 1;
        if (GetWindowRect(src, out r)) { sw = Math.Max(1, r.Right - r.Left); sh = Math.Max(1, r.Bottom - r.Top); }
        float kx = (float)(w / sw), ky = (float)(h / sh);
        float px = (float)(ptrLx * kx), py = (float)(ptrLy * ky);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        // click feedback: glow disc + expanding rings + sparkles
        double ce = (DateTime.UtcNow - clickUtc).TotalMilliseconds;
        if (ce >= 0 && ce < 900)
        {
            float cx = (float)(clickLx * kx), cy = (float)(clickLy * ky);
            double t = ce / 900.0;
            float gr = 8 + (float)t * 18;
            int ga = (int)((1 - t) * 95);
            using (SolidBrush glow = new SolidBrush(Color.FromArgb(ga, 90, 225, 255)))
                g.FillEllipse(glow, cx - gr, cy - gr, gr * 2, gr * 2);
            for (int i = 0; i < 2; i++)
            {
                double ti = t - i * 0.2;
                if (ti < 0 || ti > 1) continue;
                float rad = 6 + (float)(1 - Math.Pow(1 - ti, 2)) * 28;
                int alpha = (int)((1 - ti) * 235);
                using (Pen pen = new Pen(Color.FromArgb(alpha, 100, 230, 255), 2.2f))
                    g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2, rad * 2);
            }
            // little sparkles burst
            for (int i = 0; i < 6; i++)
            {
                double ang = i * Math.PI / 3.0 + 0.35;
                float dist = 8 + (float)(1 - Math.Pow(1 - t, 2)) * 24;
                float sx = cx + (float)Math.Cos(ang) * dist;
                float sy = cy + (float)Math.Sin(ang) * dist;
                int sa = (int)((1 - t) * 200);
                if (sa <= 0) continue;
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(sa, 180, 245, 255)))
                    g.FillEllipse(sb, sx - 1.6f, sy - 1.6f, 3.2f, 3.2f);
            }
        }

        // arrowhead pointer: classic cursor arrow without the stem (tail notch kept), tip at pointer position
        PointF[] basePts = new PointF[] {
            new PointF(0f, 0f), new PointF(0f, 18f), new PointF(4.4f, 14f), new PointF(12.7f, 12.6f)
        };
        float s = 1.25f;
        PointF[] pts = new PointF[basePts.Length];
        for (int i = 0; i < basePts.Length; i++) pts[i] = new PointF(px + basePts[i].X * s, py + basePts[i].Y * s);

        // soft cyan outer glow
        using (Pen glow = new Pen(Color.FromArgb(46, 110, 232, 255), 11f))
        {
            glow.LineJoin = LineJoin.Round;
            g.DrawPolygon(glow, pts);
        }
        // soft drop shadow (a few translucent offset strokes)
        using (Pen sh1 = new Pen(Color.FromArgb(26, 0, 0, 0), 8.5f))
        using (Pen sh2 = new Pen(Color.FromArgb(40, 0, 0, 0), 4.6f))
        {
            sh1.LineJoin = LineJoin.Round; sh2.LineJoin = LineJoin.Round;
            g.DrawPolygon(sh1, Offset(pts, 1.8f, 3.0f));
            g.DrawPolygon(sh2, Offset(pts, 1.2f, 2.0f));
        }
        // white rounded outline
        using (Pen outline = new Pen(Color.White, 3.8f))
        {
            outline.LineJoin = LineJoin.Round;
            g.DrawPolygon(outline, pts);
        }
        // glossy gradient fill
        using (LinearGradientBrush fill = new LinearGradientBrush(
            new PointF(px, py), new PointF(px + 19f, py + 26f),
            Color.FromArgb(255, 160, 248, 255), Color.FromArgb(255, 8, 146, 224)))
        {
            fill.SetSigmaBellShape(0.35f);
            g.FillPolygon(fill, pts);
        }
        // specular highlight
        using (SolidBrush hl = new SolidBrush(Color.FromArgb(175, 255, 255, 255)))
            g.FillEllipse(hl, px + 3.0f, py + 3.2f, 3.0f, 7.8f);
        // tiny tip dot
        using (SolidBrush tip = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
            g.FillEllipse(tip, px - 0.5f, py - 0.5f, 3.0f, 3.0f);

        g.SmoothingMode = SmoothingMode.Default;
    }

    static PointF[] Offset(PointF[] p, float dx, float dy)
    {
        PointF[] q = new PointF[p.Length];
        for (int i = 0; i < p.Length; i++) q[i] = new PointF(p[i].X + dx, p[i].Y + dy);
        return q;
    }

    void RefreshOverlay()
    {
        if (overlay != null) overlay.Render();
    }

    void HandleHttp(string method, string path, string body, Action<int, string> respond)
    {
        if (path == "/status")
        {
            RECT r;
            GetWindowRect(src, out r);
            string js = "{\"ok\":true,\"hwnd\":" + src.ToInt64() + ",\"port\":" + (http != null ? http.Port : 0) +
                ",\"preview\":[" + Left + "," + Top + "," + ClientSize.Width + "," + ClientSize.Height + "]" +
                ",\"src\":[" + r.Left + "," + r.Top + "," + (r.Right - r.Left) + "," + (r.Bottom - r.Top) + "]" +
                ",\"pointer\":" + (hasPointer ? "[" + ptrLx.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "," + ptrLy.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "]" : "null") + "}";
            respond(200, js);
            return;
        }
        if (path == "/clear")
        {
            BeginInvoke((MethodInvoker)delegate { hasPointer = false; RefreshOverlay(); });
            respond(200, "{\"ok\":true}");
            return;
        }
        if (path == "/pointer")
        {
            try
            {
                RECT r;
                GetWindowRect(src, out r);
                double w = Math.Max(1, r.Right - r.Left), h = Math.Max(1, r.Bottom - r.Top);
                double lx = 0, ly = 0;
                double rx, ry;
                if (TryNumber(body, "rx", out rx) && TryNumber(body, "ry", out ry))
                {
                    lx = rx * w; ly = ry * h;
                }
                else
                {
                    double x, y;
                    if (!TryNumber(body, "x", out x) || !TryNumber(body, "y", out y)) { respond(400, "{\"ok\":false,\"error\":\"need rx,ry or x,y\"}"); return; }
                    string space = ExtractString(body, "space");
                    if (space == "window") { lx = x; ly = y; }
                    else { lx = x - r.Left; ly = y - r.Top; }
                }
                bool click = body.IndexOf("\"click\"", StringComparison.OrdinalIgnoreCase) >= 0;
                double tmp;
                if (TryNumber(body, "idle_ms", out tmp) && tmp > 0) idleMs = (int)tmp;
                BeginInvoke((MethodInvoker)delegate
                {
                    ptrLx = lx; ptrLy = ly;
                    hasPointer = true;
                    lastPointerUtc = DateTime.UtcNow;
                    if (click) { clickUtc = DateTime.UtcNow; clickLx = lx; clickLy = ly; Program.Log("click at " + lx.ToString("0") + "," + ly.ToString("0")); }
                    RefreshOverlay();
                });
                Program.Log("pointer " + lx.ToString("0") + "," + ly.ToString("0") + (click ? " click" : ""));
                respond(200, "{\"ok\":true}");
                return;
            }
            catch (Exception ex) { respond(400, "{\"ok\":false,\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}"); return; }
        }
        respond(404, "{\"ok\":false,\"error\":\"not found\"}");
    }

    static bool TryNumber(string s, string key, out double v)
    {
        v = 0;
        Match m = Regex.Match(s, "\"" + key + "\"\\s*:\\s*(-?[0-9]+(?:\\.[0-9]+)?)");
        if (!m.Success) return false;
        return double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }

    static string ExtractString(string s, string key)
    {
        Match m = Regex.Match(s, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : "";
    }

    void UpdateThumb()
    {
        if (thumb == IntPtr.Zero) return;
        DWM_THUMBNAIL_PROPERTIES p = new DWM_THUMBNAIL_PROPERTIES();
        p.dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_VISIBLE | DWM_TNP_OPACITY;
        p.rcDestination = new RECT { Left = 0, Top = 0, Right = ClientSize.Width, Bottom = ClientSize.Height };
        p.opacity = 255;
        p.fVisible = 1;
        DwmUpdateThumbnailProperties(thumb, ref p);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateThumb();
        Invalidate();
        if (overlay != null) { overlay.Bounds = Bounds; overlay.Render(); }
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        if (overlay != null) { overlay.Bounds = Bounds; overlay.Render(); }
    }

    Rectangle CloseRect() { return new Rectangle(ClientSize.Width - 26, 3, 22, 20); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        if (thumb == IntPtr.Zero)
        {
            g.DrawString("无法获取窗口预览", new Font("Microsoft YaHei UI", 9f), Brushes.Gainsboro, 12, 12);
            return;
        }
        if (showBar)
        {
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(210, 28, 28, 30)))
                g.FillRectangle(bg, 0, 0, ClientSize.Width, 26);
            using (Font f = new Font("Microsoft YaHei UI", 8.5f))
            using (SolidBrush br = new SolidBrush(Color.White))
            {
                StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(srcTitle, f, br, new RectangleF(8, 4, ClientSize.Width - 40, 18), sf);
                g.DrawString("✕", f, br, CloseRect().X + 4, 3);
            }
        }
        using (Pen pen = new Pen(Color.FromArgb(120, 200, 200, 200)))
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            g.DrawLine(pen, w - 10, h - 3, w - 3, h - 10);
            g.DrawLine(pen, w - 6, h - 3, w - 3, h - 6);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            Point mp = Control.MousePosition;
            Location = new Point(mp.X - dragOffset.X, mp.Y - dragOffset.Y);
            return;
        }
        if (resizing)
        {
            int newW = Control.MousePosition.X - Left;
            int newH = Control.MousePosition.Y - Top;
            bool portrait = aspect < 1.0;
            Size sz;
            if (!portrait)
            {
                int edge = Math.Max(160, Math.Min(720, newW));
                sz = ComputeSize(edge);
            }
            else
            {
                int hh = Math.Max(160, Math.Min(720, newH));
                sz = ComputeSize(hh);
            }
            ClientSize = sz;
            return;
        }
        bool overClose = showBar && CloseRect().Contains(e.Location);
        bool overCorner = (ClientSize.Width - e.X <= 14 && ClientSize.Height - e.Y <= 14);
        Cursor = (overClose || overCorner) ? Cursors.Hand : Cursors.SizeAll;
        if (!showBar) { showBar = true; Invalidate(); }
        else Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!dragging && !resizing) { showBar = false; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (showBar && CloseRect().Contains(e.Location)) { Close(); return; }
        if (ClientSize.Width - e.X <= 14 && ClientSize.Height - e.Y <= 14) { resizing = true; Capture = true; return; }
        dragging = true;
        dragOffset = new Point(Control.MousePosition.X - Left, Control.MousePosition.Y - Top);
        Capture = true;
        showBar = true;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        dragging = false;
        resizing = false;
        Capture = false;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { if (thumb != IntPtr.Zero) { DwmUnregisterThumbnail(thumb); thumb = IntPtr.Zero; } } catch { }
        try { checkTimer.Stop(); animTimer.Stop(); } catch { }
        try { if (overlay != null) { overlay.Close(); overlay = null; } } catch { }
        base.OnFormClosed(e);
    }
}

/// <summary>Per-pixel-alpha layered overlay that draws the agent pointer above the DWM thumbnail.</summary>
class PointerOverlay : Form
{
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int ULW_ALPHA = 0x02;
    const byte AC_SRC_OVER = 0x00;
    const byte AC_SRC_ALPHA = 0x01;

    PreviewForm owner;
    Bitmap bmp;

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public PointerOverlay(PreviewForm o)
    {
        owner = o;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        SetStyle(ControlStyles.Opaque, true);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    public void Render()
    {
        if (owner == null || !IsHandleCreated) return;
        int w = Width, h = Height;
        if (w <= 0 || h <= 0) return;
        if (bmp == null || bmp.Width != w || bmp.Height != h)
        {
            if (bmp != null) bmp.Dispose();
            bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        }
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            owner.DrawPointerOn(g, w, h);
        }
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(memDc, hBmp);
        POINT ptDst = new POINT { x = Left, y = Top };
        SIZE size = new SIZE { cx = w, cy = h };
        POINT ptSrc = new POINT { x = 0, y = 0 };
        BLENDFUNCTION blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        UpdateLayeredWindow(Handle, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        SelectObject(memDc, old);
        DeleteObject(hBmp);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);
    }
}
