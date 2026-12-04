using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;

// Two real OS outputs on one disposable VM: the source desktop on the primary,
// the production viewer on the second. Observe the composited pixels after TLS.
internal static class DisplayLatency
{
    const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const int Frames = 100, StepMs = 33;
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    static double Milliseconds(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }
    static int Port(TcpListener server) { return ((IPEndPoint)server.LocalEndpoint).Port; }

    sealed class Relay : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly TcpClient upstream = new TcpClient { NoDelay = true };
        TcpClient downstream;
        public readonly int ClientPort;
        public Relay(int hostPort)
        {
            listener.Start();
            ClientPort = Port(listener);
            new Thread(delegate() {
                try {
                    downstream = listener.AcceptTcpClient();
                    downstream.NoDelay = true;
                    upstream.Connect(IPAddress.Loopback, hostPort);
                    var host = upstream.GetStream();
                    var viewer = downstream.GetStream();
                    new Thread(delegate() { Copy(viewer,host,false); }) { IsBackground = true }.Start();
                    Copy(host,viewer,true);
                } catch (SocketException) { } catch (ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
        }
        static void Copy(Stream from, Stream to, bool limited)
        {
            byte[] buf = new byte[16384];
            long next = Stopwatch.GetTimestamp();
            try {
                int n;
                while ((n = from.Read(buf, 0, buf.Length)) > 0) {
                    if (limited) {
                        long now = Stopwatch.GetTimestamp();
                        // Allow at most one 16 KiB burst of scheduler jitter.
                        next = Math.Max(next, now - Stopwatch.Frequency * buf.Length / 3750000L)
                            + Stopwatch.Frequency * n / 3750000L;
                        while (Stopwatch.GetTimestamp() < next) Thread.Sleep(0);
                    }
                    to.Write(buf,0,n);
                }
            } catch (IOException) { } catch (ObjectDisposedException) { }
        }
        public void Dispose() { listener.Stop(); upstream.Close(); if (downstream != null) downstream.Close(); }
    }

    sealed class Source : Form
    {
        readonly Bitmap pattern;
        internal int Generation;
        internal bool Motion;
        internal int KeysSeen;
        internal const int Cells = 10;
        internal Source(Rectangle location)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = location;
            DoubleBuffered = true;
            KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.X) { e.SuppressKeyPress = true; SetFrame(++KeysSeen); }
            };
            pattern = new Bitmap(location.Width, location.Height + 64, PixelFormat.Format24bppRgb);
            // Repeatable detailed background; changing only the barcode exercises desktop editing.
            var data = pattern.LockBits(new Rectangle(Point.Empty, pattern.Size),ImageLockMode.WriteOnly,pattern.PixelFormat);
            try {
                byte[] row = new byte[data.Stride];
                var noise = new Random(41);
                for (int y = 0; y < pattern.Height; y++) {
                    for (int x = 0; x < pattern.Width; x++) {
                        byte v = (byte)(noise.Next(120) + ((y / 5 + x / 15) % 2 == 0 ? 120 : 0));
                        row[x*3]=v; row[x*3+1]=v; row[x*3+2]=v;
                    }
                    Marshal.Copy(row,0,IntPtr.Add(data.Scan0,y*data.Stride),row.Length);
                }
            } finally { pattern.UnlockBits(data); }
        }
        internal Rectangle Marker { get { return new Rectangle(ClientSize.Width/2 - Cells*8, ClientSize.Height/2 - 12, Cells*16, 24); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(pattern,0,Motion ? -((Generation * 11) % 61) : 0);
            var r = Marker;
            // Black then white delimiters; remaining eight bars encode the update number.
            for (int b=0;b<Cells;b++) {
                bool white = b==1 || (b>=2 && (Generation & (1<<(b-2)))!=0);
                e.Graphics.FillRectangle(white ? Brushes.White : Brushes.Black, r.X+b*16,r.Y,16,r.Height);
            }
        }
        internal void SetFrame(int i)
        {
            Generation = i;
            if (Motion) Invalidate(); else Invalidate(Marker);
            Update();
        }
        protected override void Dispose(bool disposing) { if (disposing) pattern.Dispose(); base.Dispose(disposing); }
    }

    sealed class Observer : IDisposable
    {
        readonly int startX, startY;
        readonly int[] offsets;
        readonly Bitmap line;
        readonly Graphics graphics;
        internal Observer(Rectangle display, Source source)
        {
            var size=source.ClientSize;
            double scale=Math.Min((double)display.Width/size.Width,(double)display.Height/size.Height);
            int width=(int)Math.Round(size.Width*scale),height=(int)Math.Round(size.Height*scale);
            int left=display.Left+(display.Width-width)/2,top=display.Top+(display.Height-height)/2;
            var marker=source.Marker;
            startX=left+(int)Math.Round((marker.X+8)*scale);
            startY=top+(int)Math.Round((marker.Y+12)*scale);
            offsets=Enumerable.Range(0,Source.Cells).Select(b=>left+(int)Math.Round((marker.X+8+b*16)*scale)-startX).ToArray();
            line=new Bitmap(offsets.Last()+1,1);
            graphics=Graphics.FromImage(line);
        }
        internal int Frame()
        {
            graphics.CopyFromScreen(startX,startY,0,0,line.Size);
            int result=0;
            for (int b=0;b<offsets.Length;b++) {
                int level=line.GetPixel(offsets[b],0).R;
                if (level>55 && level<200 || b==0 && level>55 || b==1 && level<200) return -1;
                if (b>=2 && level>=200) result|=1<<(b-2);
            }
            return result;
        }
        public void Dispose() { graphics.Dispose(); line.Dispose(); }
    }
    static void Measure(Source source, Observer observer, Version version, bool motion)
    {
        // Use a distinct idle marker between scenarios and await its full path.
        source.Motion=motion;
        source.SetFrame(244);
        long start=Stopwatch.GetTimestamp();
        while(true) {
            Application.DoEvents();
            if (observer.Frame()==244) break;
            if (Milliseconds(Stopwatch.GetTimestamp()-start)>10000) throw new Exception("Viewer did not present calibration marker");
            Thread.Sleep(5);
        }
        long[] issued = new long[Frames+1];
        var latency = new List<double>();
        var ages = new List<double>();
        int published=0, seen=0;
        long origin=Stopwatch.GetTimestamp(), nextSample=origin;
        while (seen<Frames) {
            Application.DoEvents();
            long now=Stopwatch.GetTimestamp();
            if (published<Frames && Milliseconds(now-origin)>=published*StepMs) {
                ++published;
                issued[published]=now;
                source.SetFrame(published);
            }
            if (now>=nextSample) {
                nextSample=now+Stopwatch.Frequency/100;
                int frame=observer.Frame();
                long observed=Stopwatch.GetTimestamp();
                if (frame>=1 && frame<=published && frame>=seen) {
                    double age=Milliseconds(observed-issued[frame]);
                    if (frame>seen) {latency.Add(age); seen=frame;}
                    if (published>5 && published<Frames) ages.Add(age);
                }
            }
            if (Milliseconds(now-origin)>23000) throw new Exception("Viewer never reached final frame, last="+seen);
            Thread.Sleep(1);
        }
        if (latency.Count<3 || ages.Count==0) throw new Exception("Too few distinct observed frames");
        Func<List<double>,double,double> quantile=(v,q)=>v.OrderBy(d=>d).ElementAt((int)Math.Ceiling(q*v.Count)-1);
        Console.WriteLine("DISPLAY LATENCY version={0} mode={1} link_mbit=30 source={2}x{3} changes={4} observed={5} elapsed_ms={6:F1} presented_p50_ms={7:F1} presented_p95_ms={8:F1} sampled_age_p95_ms={9:F1} final_ms={10:F1}",
            version,motion?"scroll":"edit",source.Width,source.Height,Frames,latency.Count,Milliseconds(Stopwatch.GetTimestamp()-origin),
            quantile(latency,.5),quantile(latency,.95),quantile(ages,.95),latency.Last());
    }
    static void MeasureTyping(Source source, Observer observer, Version version)
    {
        var view = Application.OpenForms.Cast<Form>().Single(f=>f.GetType().Name=="MonitorWindow");
        source.Activate();
        SetForegroundWindow(source.Handle);
        source.Motion=false;
        source.SetFrame(244);
        var warmup=Stopwatch.StartNew();
        while(true) {
            Application.DoEvents();
            if(observer.Frame()==244 && GetForegroundWindow()==source.Handle) break;
            if(warmup.ElapsedMilliseconds>8000) throw new Exception("Could not focus and calibrate the typing fixture");
            Thread.Sleep(2);
        }
        var delays = new List<double>();
        for(int i=1;i<=24;i++) {
            var between=Stopwatch.StartNew();
            while(between.ElapsedMilliseconds<150) { Application.DoEvents(); Thread.Sleep(2); }
            if(GetForegroundWindow()!=source.Handle || !source.ContainsFocus)
                throw new Exception("Refusing to send the test key outside the benchmark source window.");
            var down=Message.Create(view.Handle,0x100,(IntPtr)(int)Keys.X,(IntPtr)1);
            var up=Message.Create(view.Handle,0x101,(IntPtr)(int)Keys.X,(IntPtr)1);
            long issued=Stopwatch.GetTimestamp();
            if(!view.PreProcessMessage(ref down) || !view.PreProcessMessage(ref up))
                throw new Exception("Viewer did not route the test key.");
            while(true) {
                Application.DoEvents();
                if(source.KeysSeen==i && observer.Frame()==i) break;
                if(Milliseconds(Stopwatch.GetTimestamp()-issued)>4500) throw new Exception("Key did not return visible pixels.");
                Thread.Sleep(2);
            }
            delays.Add(Milliseconds(Stopwatch.GetTimestamp()-issued));
        }
        delays.Sort();
        Console.WriteLine("TYPING LATENCY version={0} link_mbit=30 source={1}x{2} samples={3} key_to_pixels_p50_ms={4:F1} key_to_pixels_p95_ms={5:F1}",
            version,source.Width,source.Height,delays.Count,delays[(delays.Count-1)/2],delays[(int)Math.Ceiling(.95*delays.Count)-1]);
    }
    [STAThread]
    static int Main(string[] args)
    {
        try {
            if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" || !Environment.UserInteractive)
                throw new InvalidOperationException("Run the two-output test on the disposable Windows runner.");
            var screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ToArray();
            if (screens.Length!=2 || screens[0].Bounds.IntersectsWith(screens[1].Bounds)) throw new Exception("Need two extended displays.");
            var a=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            var h=a.GetType("DuetDesk.HostEngine",true);
            var v=a.GetType("DuetDesk.ViewerSession",true);
            var w=a.GetType("DuetDesk.Wire",true);
            Action<string> log=s=>Console.WriteLine("SESSION "+s);
            Func<Rectangle[]> output=()=>new[]{screens[1].Bounds};
            var freePort=new TcpListener(IPAddress.Loopback,0);
            freePort.Start(); int hostPort=Port(freePort); freePort.Stop();
            using (var source=new Source(screens[0].Bounds))
            using (var observer=new Observer(screens[1].Bounds,source))
            using (var host=(IDisposable)Activator.CreateInstance(h,Instance,null,new object[]{log},null))
            using (var viewer=(IDisposable)Activator.CreateInstance(v,Instance,null,new object[]{log,output},null))
            using (var cert=(X509Certificate2)w.GetMethod("NewCertificate",Static).Invoke(null,null))
            using (var relay=new Relay(hostPort)) {
                source.Show(); source.Refresh();
                string pin=(string)w.GetMethod("Fingerprint",Static).Invoke(null,new object[]{cert});
                Func<string,bool> allow=peer=>peer=="127.0.0.1";
                h.GetMethod("Start",Instance).Invoke(host,new object[]{IPAddress.Loopback,hostPort,cert,"394821",allow});
                v.GetMethod("Start",Instance,null,new[]{typeof(string),typeof(int),typeof(string),typeof(string),typeof(int)},null)
                    .Invoke(viewer,new object[]{"127.0.0.1",relay.ClientPort,"394821",pin,1});
                Measure(source,observer,a.GetName().Version,false);
                Measure(source,observer,a.GetName().Version,true);
                MeasureTyping(source,observer,a.GetName().Version);
            }
            return 0;
        } catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
