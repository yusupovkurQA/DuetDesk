using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// Production host and viewer, separate source/viewer UI threads, disposable extended desktop.
// A third thread samples composited output pixels independently of the input cadence.
internal static class DisplayLatency
{
    const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const int Changes = 100, MaxChanges = 200, Calibration = 244, DocumentRow = 28;
    enum Scene { Typing, Editing, Scroll, Stress, Click, Redraw }
    static int diagnosticEpoch;
    static Color EpochColor { get {return Color.FromArgb(32+(diagnosticEpoch%4)*58,32+((diagnosticEpoch/4)%4)*58,209);} }
    static bool IsKey(Scene scene) { return scene==Scene.Typing || scene==Scene.Editing; }
    static long Now { get { return Stopwatch.GetTimestamp(); } }
    static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }
    static long Ticks(int ms) { return Stopwatch.Frequency * ms / 1000; }
    static int Port(TcpListener server) { return ((IPEndPoint)server.LocalEndpoint).Port; }
    static double P(List<double> values, double q) { return values.OrderBy(x => x).ElementAt((int)Math.Ceiling(q * values.Count) - 1); }
    // Keep fine-grained timing local to the observer, input driver, and link shaper.
    // Changing the process timer resolution would also alter the measured release's waits.
    internal sealed class Deadline : WaitHandle
    {
        [DllImport("kernel32.dll", EntryPoint="CreateWaitableTimerExW", ExactSpelling=true, SetLastError=true)]
        static extern SafeWaitHandle CreateTimer(IntPtr attributes, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr arg, bool resume);
        internal Deadline()
        {
            SafeWaitHandle=CreateTimer(IntPtr.Zero,IntPtr.Zero,2,0x100002);
            if(SafeWaitHandle.IsInvalid) throw new System.ComponentModel.Win32Exception();
        }
        internal void Until(long deadline)
        {
            long remaining=deadline-Now;
            if(remaining<=0) return;
            long due=-Math.Max(1L,remaining*10000000L/Stopwatch.Frequency);
            if(!SetWaitableTimer(SafeWaitHandle,ref due,0,IntPtr.Zero,IntPtr.Zero,false))
                throw new System.ComponentModel.Win32Exception();
            WaitOne();
        }
    }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);

    sealed class Relay : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly List<TcpClient> connections = new List<TcpClient>();
        readonly object downstreamClock = new object();
        long nextDownstream;
        internal readonly int ClientPort;
        internal long VideoBytes;
        internal volatile int AlternateAudioPort;
        internal Relay(int hostPort)
        {
            listener.Start();
            ClientPort = Port(listener);
            new Thread(delegate() {
                try {
                    for(int i=0;;i++) {
                        var peer=listener.AcceptTcpClient();
                        var server=new TcpClient { NoDelay=true };
                        peer.NoDelay=true;
                        lock(connections) { connections.Add(peer); connections.Add(server); }
                        server.Connect(IPAddress.Loopback,i>0 && AlternateAudioPort!=0 ? AlternateAudioPort : hostPort);
                        var host=server.GetStream(); var viewer=peer.GetStream();
                        bool video=i==0;
                        new Thread(delegate() { Copy(viewer,host,false,video); }) { IsBackground=true }.Start();
                        new Thread(delegate() { Copy(host,viewer,true,video); }) { IsBackground=true }.Start();
                    }
                } catch (SocketException) { } catch (ObjectDisposedException) { }
            }) { IsBackground=true }.Start();
        }
        void Copy(Stream from, Stream to, bool limited, bool video)
        {
            byte[] buf = new byte[16384];
            try {
                using(var pacing=limited ? new Deadline() : null)
                for (int n; (n = from.Read(buf, 0, buf.Length)) > 0;) {
                    if (limited) {
                        long slot;
                        lock(downstreamClock) {
                            nextDownstream = Math.Max(nextDownstream, Now - Stopwatch.Frequency * buf.Length / 3750000L)
                                + Stopwatch.Frequency * n / 3750000L;
                            slot=nextDownstream;
                        }
                        pacing.Until(slot);
                    }
                    to.Write(buf,0,n);
                    if (limited && video) Interlocked.Add(ref VideoBytes,n);
                }
            } catch (IOException) { } catch (ObjectDisposedException) { }
        }
        public void Dispose()
        {
            listener.Stop();
            lock(connections) foreach(var connection in connections) connection.Close();
        }
    }

    // Only the two PCs' local waveform endpoints are synthetic. Session negotiation, the
    // extra socket, TLS, flow control, PCM framing and transport share the normal release code.
    sealed class AudioLoad
    {
        readonly byte[][] pcm = new byte[2][];
        internal readonly int[] Received = new int[2];
        internal AudioLoad()
        {
            for(int i=0;i<pcm.Length;i++) {
                pcm[i]=new byte[480*(i==0 ? 2 : 1)*2];
                new Random(135+i).NextBytes(pcm[i]);
            }
        }
        sealed class Endpoint : RealProxy
        {
            readonly AudioLoad load;
            readonly int channel;
            readonly bool capture;
            readonly Deadline pacing;
            long next;
            internal Endpoint(Type contract,AudioLoad load,int channel,bool capture) : base(contract)
            {
                this.load=load; this.channel=channel; this.capture=capture;
                if(capture) pacing=new Deadline();
            }
            public override IMessage Invoke(IMessage request)
            {
                var call=(IMethodCallMessage)request; object result=null;
                switch(call.MethodName) {
                    case "Read":
                        if(!capture) throw new InvalidOperationException();
                        next=Math.Max(next+Ticks(10),Now);
                        pacing.Until(next);
                        result=load.pcm[channel];
                        break;
                    case "Write":
                        var data=(byte[])call.GetArg(0);
                        var expected=load.pcm[channel];
                        int blocks=data.Length/expected.Length;
                        if(capture || (blocks!=1 && blocks!=2) || data.Length%expected.Length!=0)
                            throw new IOException("Unexpected remote PCM duration.");
                        for(int block=0;block<blocks;block++)
                            for(int i=0;i<expected.Length;i++)
                                if(data[block*expected.Length+i]!=expected[i]) throw new IOException("Corrupted remote PCM block.");
                        Interlocked.Add(ref load.Received[channel],blocks);
                        break;
                    case "Dispose":
                        if(pacing!=null) pacing.Dispose();
                        break;
                    default: throw new NotSupportedException(call.MethodName);
                }
                return new ReturnMessage(result,null,0,call.LogicalCallContext,call);
            }
        }
        public object Open(Type contract,bool viewer,bool capture,bool microphone)
        {
            if(microphone!=(viewer==capture)) throw new IOException("Unexpected audio direction.");
            return new Endpoint(contract,this,microphone ? 1 : 0,capture).GetTransparentProxy();
        }
        internal void Attach(object node,bool viewer)
        {
            var property=node.GetType().GetProperty("AudioFactory",Instance);
            property.SetValue(node,Factory(property.PropertyType,viewer),null);
        }
        internal Delegate Factory(Type delegateType,bool viewer)
        {
            var contract=delegateType.GetGenericArguments().Last();
            var cap=Expression.Parameter(typeof(bool),"capture");
            var mic=Expression.Parameter(typeof(bool),"microphone");
            var open=Expression.Call(Expression.Constant(this),GetType().GetMethod("Open"),
                Expression.Constant(contract,typeof(Type)),Expression.Constant(viewer),cap,mic);
            return Expression.Lambda(delegateType,Expression.Convert(open,contract),cap,mic).Compile();
        }
        internal void Wait()
        {
            long end=Now+Ticks(9000);
            while(Now<end && (Volatile.Read(ref Received[0])<8 || Volatile.Read(ref Received[1])<8)) Thread.Sleep(10);
            if(Received[0]<8 || Received[1]<8) throw new IOException("Duplex audio load did not reach both receivers.");
        }
    }

    // Older releases have no audio extension. Use the released 1.6 audio companions as
    // a separate session routed over the same shaper; this models contention, not a feature of 1.5.
    sealed class Sidecar : IDisposable
    {
        readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
        IDisposable host,viewer;
        internal Sidecar(Relay relay,X509Certificate2 cert,string pin,AudioLoad audio,Action<string> log)
        {
            try {
                string path=Environment.GetEnvironmentVariable("DUET_QA_LOAD_EXE");
                var companion=Assembly.LoadFile(Path.GetFullPath(path)).GetType("DuetDesk.AudioCompanion",true);
                var serve=companion.GetMethod("Host",Static);
                var connect=companion.GetMethod("Viewer",Static);
                listener.Start();
                relay.AlternateAudioPort=Port(listener);
                host=(IDisposable)serve.Invoke(null,new object[]{listener,IPAddress.Loopback,cert,
                    audio.Factory(serve.GetParameters()[3].ParameterType,false),log});
                var token=companion.GetField("Token",Instance).GetValue(host);
                viewer=(IDisposable)connect.Invoke(null,new object[]{new IPEndPoint(IPAddress.Loopback,relay.ClientPort),
                    pin,token,audio.Factory(connect.GetParameters()[3].ParameterType,true),log});
                companion.GetMethod("SetOptions",Instance).Invoke(viewer,new object[]{3});
            } catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            if(viewer!=null) viewer.Dispose();
            if(host!=null) host.Dispose();
            listener.Stop();
        }
    }

    static readonly Color[] Colors = { Color.FromArgb(190,55,45), Color.FromArgb(32,113,190),
        Color.FromArgb(43,151,87), Color.FromArgb(214,157,31) };
    static int RowColor(int row, bool right)
    {
        uint hash = unchecked((uint)(row + 1) * 2654435761u);
        hash ^= hash >> 16;
        return (int)(hash >> (right ? 13 : 25)) & 3;
    }
    static int ProbeY(int height) { return height / 2 / DocumentRow * DocumentRow + DocumentRow / 2; }
    static Rectangle Marker(Size size) { return new Rectangle(size.Width / 2 - 80, ProbeY(size.Height) - 12, 160, 24); }
    static Rectangle Footer(Size size) { return new Rectangle(size.Width-192, size.Height-54, 160, 24); }
    static int Coordinate(int value,int source,int target)
    { return Math.Min(target-1,(int)Math.Round((value+.5)*target/source-.5)); }

    // WinForms' public Paint event fires before MonitorWindow paints the canvas. Timestamp
    // the return from the normal WM_PAINT handler; WM_PRINT and DrawToBitmap are excluded.
    internal sealed class PaintCompletion : NativeWindow, IDisposable
    {
        readonly Action<long> finished;
        readonly Action starting;
        internal PaintCompletion(Form window,Action<long> finished,Action starting=null)
        { this.finished=finished; this.starting=starting; AssignHandle(window.Handle); }
        protected override void WndProc(ref Message message)
        {
            if(message.Msg==0x000F && starting!=null) starting();
            base.WndProc(ref message);
            if(message.Msg==0x000F) finished(Now);
        }
        public void Dispose() { ReleaseHandle(); }
    }

    // Inspect the sequence in the already-painted canvas on its owning thread AFTER taking
    // the timestamp. This avoids any extra screen readback or redraw in the measured interval.
    // The independently composited screen sample below must also confirm every serialized key.
    sealed class PaintedFrames : IDisposable
    {
        readonly Form view;
        readonly Size source;
        readonly FieldInfo canvasField, sizeField, bitsField;
        readonly PaintCompletion hook;
        readonly IntPtr update;
        readonly Rectangle viewport;
        int centerState,footerState;
        internal long[] Times;
        internal Scene Mode;
        internal Action<int,int> GridAudit;
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int x1,int y1,int x2,int y2);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
        [DllImport("gdi32.dll")] static extern bool PtInRegion(IntPtr region,int x,int y);
        [DllImport("user32.dll")] static extern int GetUpdateRgn(IntPtr window,IntPtr region,bool erase);
        bool hasRegion;
        internal PaintedFrames(Form view,Size source)
        {
            this.view=view; this.source=source;
            canvasField=view.GetType().GetField("canvas",Instance);
            sizeField=canvasField.FieldType.GetField("Size",Instance);
            bitsField=canvasField.FieldType.GetField("bits",Instance);
            viewport=(Rectangle)view.GetType().GetProperty("ImageBounds",Instance).GetValue(view,null);
            update=CreateRectRgn(0,0,0,0);
            if(update==IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            hook=new PaintCompletion(view,Painted,delegate {
                hasRegion=Times!=null && GetUpdateRgn(view.Handle,update,false)>1;
            });
        }
        internal void Begin(Scene mode,long[] times)
        {
            Mode=mode; centerState=footerState=Calibration; Times=times;
        }
        int MarkerInCanvas(IntPtr pixels,Size size,Rectangle marker,ref int displayed)
        {
            int row=marker.Top+marker.Height/2;
            int y=Coordinate(row,source.Height,size.Height);
            int viewY=viewport.Top+Coordinate(row,source.Height,viewport.Height);
            int number=0;
            for(int bit=0;bit<10;bit++) {
                int col=marker.Left+8+16*bit;
                int x=Coordinate(col,source.Width,size.Width);
                int level=Marshal.ReadByte(pixels,(y*size.Width+x)*4+2);
                if(level>55 && level<200 || bit==0 && level>55 || bit==1 && level<200) return -1;
                if(bit<2) continue;
                int mask=1<<(bit-2);
                if(level>=200) number|=mask;
                if(PtInRegion(update,viewport.Left+Coordinate(col,source.Width,viewport.Width),viewY))
                    displayed=(displayed & ~mask) | (number & mask);
            }
            return number==displayed ? number : -1;
        }
        void Painted(long completed)
        {
            if(!hasRegion || Times==null) return;
            object canvas=canvasField.GetValue(view);
            if(canvas==null) return;
            GdiFlush(); // Synchronize CPU access to the DIB after the timed paint.
            IntPtr pixels=(IntPtr)bitsField.GetValue(canvas);
            var size=(Size)sizeField.GetValue(canvas);
            int frame=MarkerInCanvas(pixels,size,Marker(source),ref centerState);
            int footer=Mode==Scene.Editing ? MarkerInCanvas(pixels,size,Footer(source),ref footerState) : frame;
            if(frame<1 || frame>=Times.Length || footer!=frame) return;
            if(GridAudit!=null && size==source) {
                int wrong=0;
                for(int y=DocumentRow/2;y<size.Height;y+=DocumentRow) for(int side=0;side<2;side++) {
                    int x=side==0 ? 40 : size.Width-40;
                    var expected=Colors[RowColor(y/DocumentRow+frame,side!=0)];
                    var pixel=Color.FromArgb(Marshal.ReadInt32(pixels,(y*size.Width+x)*4));
                    if(Math.Abs(pixel.R-expected.R)>=48 || Math.Abs(pixel.G-expected.G)>=48 || Math.Abs(pixel.B-expected.B)>=48) wrong++;
                }
                GridAudit(frame,wrong);
            }
            Interlocked.CompareExchange(ref Times[frame],completed,0);
        }
        public void Dispose() { hook.Dispose(); DeleteObject(update); }
    }

    sealed class Source : Form
    {
        [DllImport("DisplayObserver.dll")] static extern int OpenFlipDocument(IntPtr parent,int w,int h,Rectangle marker,byte[] content,int bytes,out IntPtr handle);
        [DllImport("DisplayObserver.dll")] static extern int ShowFlipDocument(IntPtr handle,int row,int serial,out long begin,out long end);
        [DllImport("DisplayObserver.dll")] static extern void CloseFlipDocument(IntPtr handle);
        IntPtr flip;
        readonly Bitmap document, noise;
        readonly Bitmap[] pages=new Bitmap[7];
        readonly Font font = new Font("Consolas", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        Scene scene;
        int sequence, offset;
        string typed = "";
        internal readonly long[] Received = new long[MaxChanges + 1];
        internal readonly long[] Drawn = new long[MaxChanges + 1];
        internal Source(Rectangle location)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Bounds = location;
            DoubleBuffered = true;
            document = new Bitmap(Width, Height + (MaxChanges + 1) * DocumentRow, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(document)) {
                g.Clear(Color.White);
                for (int row = 0; row * DocumentRow < document.Height; row++) {
                    int y = row * DocumentRow;
                    if ((row & 1) != 0) g.FillRectangle(Brushes.WhiteSmoke, 0, y, Width, DocumentRow);
                    g.DrawLine(Pens.Silver, 0, y + DocumentRow - 1, Width, y + DocumentRow - 1);
                    for (int x = 70; x < Width - 85; x += 410) {
                        string text = String.Format(CultureInfo.InvariantCulture,
                            "{0:D5}    Order {1:D6}     Balance  {2,7:N2}", row + 1, 200491 + row + x, 193.0 + row * .73 + x);
                        g.DrawString(text, font, Brushes.Black, x, y + 5);
                    }
                    using (var left = new SolidBrush(Colors[RowColor(row,false)]))
                    using (var right = new SolidBrush(Colors[RowColor(row,true)])) {
                        g.FillRectangle(left,24,y+3,32,DocumentRow-6);
                        g.FillRectangle(right,Width-56,y+3,32,DocumentRow-6);
                    }
                }
            }
            // Independent, richly colored full-screen pages with fine text. Successive images
            // have no shared translation, unlike the historical high-texture scrolling scene.
            for(int i=0;i<pages.Length;i++) {
                pages[i]=new Bitmap(Width,Height,PixelFormat.Format24bppRgb);
                var random=new Random(874+i);
                using(var g=Graphics.FromImage(pages[i]))
                    for(int y=0;y<Height;y+=36)
                        for(int x=0;x<Width;x+=117) {
                            using(var fill=new SolidBrush(Color.FromArgb(random.Next(32,220),random.Next(32,220),random.Next(32,220))))
                                g.FillRectangle(fill,x,y,117,36);
                            g.DrawString(random.Next(10000000).ToString(),font,Brushes.Black,x+3,y+8);
                        }
            }
            noise = new Bitmap(Width, Height + 64, PixelFormat.Format24bppRgb);
            var data = noise.LockBits(new Rectangle(Point.Empty, noise.Size), ImageLockMode.WriteOnly, noise.PixelFormat);
            try {
                byte[] row = new byte[data.Stride];
                var random = new Random(41);
                for (int y = 0; y < noise.Height; y++) {
                    for (int x = 0; x < noise.Width; x++) {
                        byte v = (byte)(random.Next(120) + ((y / 5 + x / 15) % 2 == 0 ? 120 : 0));
                        row[x*3]=v; row[x*3+1]=v; row[x*3+2]=v;
                    }
                    Marshal.Copy(row,0,IntPtr.Add(data.Scan0,y*data.Stride),row.Length);
                }
            } finally { noise.UnlockBits(data); }
        }
        internal void Reset(Scene mode)
        {
            scene = mode; sequence = Calibration; offset = 0; typed = "";
            Array.Clear(Received,0,Received.Length);
            Array.Clear(Drawn,0,Drawn.Length);
            Activate(); SetForegroundWindow(Handle);
            Refresh();
            if(flip!=IntPtr.Zero) PublishFlip(0,Calibration);
        }
        internal void StartFlipDocument()
        {
            var refData=ReferenceDocument();
            var m=Marker(ClientSize);
            Marshal.ThrowExceptionForHR(OpenFlipDocument(Handle,Width,Height,new Rectangle(m.Left,m.Top,m.Right,m.Bottom),
                refData,refData.Length,out flip));
            Console.WriteLine("INTEGRITY SOURCE-RENDERER D3D11 flip-discard sync_interval=1 surfaces=2");
        }
        void PublishFlip(int firstRow,int serial)
        {
            long begin,end;
            Marshal.ThrowExceptionForHR(ShowFlipDocument(flip,firstRow,serial,out begin,out end));
            Console.WriteLine("INTEGRITY SUBMIT serial={0} begin_qpc={1} end_qpc={2} qpc_frequency={3}",serial,begin,end,Stopwatch.Frequency);
        }
        internal byte[] ReferenceDocument()
        {
            var data=document.LockBits(new Rectangle(Point.Empty,document.Size),ImageLockMode.ReadOnly,document.PixelFormat);
            try {
                byte[] rgb=new byte[document.Width*document.Height*3];
                for(int y=0;y<document.Height;y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),rgb,y*document.Width*3,document.Width*3);
                return rgb;
            } finally { document.UnlockBits(data); }
        }
        internal void Change(int step)
        {
            if (step < 1 || step >= Received.Length) throw new InvalidOperationException("Unexpected source input count: " + step);
            Interlocked.Exchange(ref Received[step],Now);
            sequence = step;
            offset = scene == Scene.Scroll ? step * DocumentRow : scene == Scene.Stress ? (step * 11) % 61 : 0;
            if(flip!=IntPtr.Zero) {
                PublishFlip(offset,sequence);
                Interlocked.Exchange(ref Drawn[step],Now); return;
            }
            if (IsKey(scene)) {
                typed += "x";
                Invalidate(EditArea);
                if(scene==Scene.Editing) Invalidate(Footer(ClientSize));
            } else if (scene==Scene.Click) Invalidate(Marker(ClientSize));
            else Invalidate();
            Update();
            Interlocked.Exchange(ref Drawn[step],Now);
        }
        Rectangle EditArea { get { var r=Marker(ClientSize); return new Rectangle(r.Left-2,r.Top-32,Math.Max(r.Width+4,252),60); } }
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (IsKey(scene) && Char.ToUpperInvariant(e.KeyChar) == 'X') {
                Change(typed.Length + 1);
                e.Handled = true;
            }
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if(scene==Scene.Click && e.Button==MouseButtons.Left && Marker(ClientSize).Contains(e.Location))
                Change(sequence==Calibration ? 1 : sequence+1);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (scene == Scene.Scroll && e.Delta < 0 && e.Delta % 120 == 0) {
                int prev = sequence == Calibration ? 0 : sequence;
                for (int i=1;i<=-e.Delta/120;i++) Change(prev+i);
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            // A missing child GPU surface must fail marker calibration.
            if(flip!=IntPtr.Zero) { e.Graphics.Clear(Color.Magenta); return; }
            var clip = e.ClipRectangle;
            var bitmap = scene==Scene.Redraw ? pages[sequence%pages.Length] : scene==Scene.Stress ? noise : document;
            e.Graphics.DrawImage(bitmap,clip,new Rectangle(clip.X,clip.Y+offset,clip.Width,clip.Height),GraphicsUnit.Pixel);
            var r = Marker(ClientSize);
            if (IsKey(scene)) {
                e.Graphics.FillRectangle(Brushes.White, EditArea);
                e.Graphics.DrawString(typed + "|",font,Brushes.Black,r.X,r.Y-24);
            }
            if(scene==Scene.Click)
                ControlPaint.DrawButton(e.Graphics,Rectangle.Inflate(r,4,4),ButtonState.Normal);
            if(scene==Scene.Redraw) {
                using(var left=new SolidBrush(Colors[RowColor(sequence,false)]))
                using(var right=new SolidBrush(Colors[RowColor(sequence,true)])) {
                    e.Graphics.FillRectangle(left,24,r.Top,32,r.Height);
                    e.Graphics.FillRectangle(right,Width-56,r.Top,32,r.Height);
                }
            }
            DrawMarker(e.Graphics,r);
            if(diagnosticEpoch!=0)
                using(var brush=new SolidBrush(EpochColor)) e.Graphics.FillRectangle(brush,r.Right+3,r.Top,14,r.Height);
            if(scene==Scene.Editing) DrawMarker(e.Graphics,Footer(ClientSize));
        }
        void DrawMarker(Graphics target,Rectangle r)
        {
            for (int b=0;b<10;b++) {
                bool white = b==1 || (b>=2 && (sequence & (1<<(b-2)))!=0);
                target.FillRectangle(white ? Brushes.White : Brushes.Black, r.X+b*16,r.Y,16,r.Height);
            }
        }
        protected override void Dispose(bool disposing)
        {
            if(flip!=IntPtr.Zero) {CloseFlipDocument(flip);flip=IntPtr.Zero;}
            if (disposing) { document.Dispose(); noise.Dispose(); foreach(var page in pages) page.Dispose(); font.Dispose(); }
            base.Dispose(disposing);
        }
    }

    sealed class Observer : IDisposable
    {
        readonly Rectangle dest;
        readonly Size source;
        readonly Bitmap line;
        readonly Graphics graphics;
        [DllImport("DisplayObserver.dll")] static extern int OpenObserver(int method,int monitorX,int monitorY,int left,int width,int center,int footer,out IntPtr handle);
        [DllImport("DisplayObserver.dll")] static extern int ReadObserver(IntPtr handle,[Out] byte[] rows,out long ticks,out int missed);
        [DllImport("DisplayObserver.dll")] static extern int WgcOptions(IntPtr handle,out long interval,out int cursor);
        [DllImport("DisplayObserver.dll")] internal static extern int DisplayRefresh(int x,int y,out int hz,out uint numerator,out uint denominator,out long qpcPeriod);
        [DllImport("DisplayObserver.dll")] static extern int CheckScrollImage(IntPtr capture,byte[] content,int bytes,int firstRow,int rowHeight,Rectangle marker,out int different,out int strong,out int wrongCells,out long rgbTotal);
        [DllImport("DisplayObserver.dll")] static extern IntPtr LastFullImage(IntPtr capture);
        [DllImport("DisplayObserver.dll")] static extern void CloseObserver(IntPtr handle);
        IntPtr capture;
        byte[] rows;
        int offset=-1;
        internal string Method = "GDI";
        internal long Timestamp;
        internal int Skipped;
        internal void CheckFullScroll(byte[] reference,int serial,out int different,out int strong,out int wrongCells,out long rgb)
        {
            var r=Marker(source);
            // RECT is L,T,R,B; System.Drawing.Rectangle stores X,Y,Width,Height.
            int hr=CheckScrollImage(capture,reference,reference.Length,serial*DocumentRow,DocumentRow,
                new Rectangle(r.Left,r.Top,r.Right,r.Bottom),out different,out strong,out wrongCells,out rgb);
            if(hr<0) Marshal.ThrowExceptionForHR(hr);
        }
        internal void SaveScrollEvidence(byte[] reference,int serial,string pass,string mode,int counter)
        {
            string folder=Environment.GetEnvironmentVariable("DUET_QA_SCREENSHOTS");
            if(String.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            string prefix=Path.Combine(folder,"integrity-"+pass+"-"+mode+"-"+serial+"-"+counter);
            byte[] output=new byte[source.Width*source.Height*3];
            Marshal.Copy(LastFullImage(capture),output,0,output.Length);
            for(int i=0;i<2;i++) using(var bitmap=new Bitmap(source.Width,source.Height,PixelFormat.Format24bppRgb)) {
                var data=bitmap.LockBits(new Rectangle(Point.Empty,source),ImageLockMode.WriteOnly,bitmap.PixelFormat);
                var bytes=i==0 ? output : reference;
                int firstRow=i==0 ? 0 : serial*DocumentRow;
                try {
                    for(int y=0;y<source.Height;y++) Marshal.Copy(bytes,(firstRow+y)*source.Width*3,
                        IntPtr.Add(data.Scan0,y*data.Stride),source.Width*3);
                } finally { bitmap.UnlockBits(data); }
                if(i==1) using(var gfx=Graphics.FromImage(bitmap)) {
                    var marker=Marker(source);
                    for(int b=0;b<10;b++) {
                        bool white=b==1 || (b>=2 && (serial & (1<<(b-2)))!=0);
                        gfx.FillRectangle(white ? Brushes.White : Brushes.Black,marker.X+b*16,marker.Y,16,marker.Height);
                    }
                }
                bitmap.Save(prefix+(i==0 ? "-observed.png" : "-expected.png"),ImageFormat.Png);
            }
        }
        IntPtr rawRow;
        internal int BgrFrame(IntPtr pixels,int stride,Scene scene,out bool coherent)
        {
            rawRow=IntPtr.Add(pixels,stride*ProbeY(source.Height));
            try { return Decode(scene,out coherent); } finally { rawRow=IntPtr.Zero; }
        }
        Color Pixel(int x)
        {
            if(rawRow!=IntPtr.Zero) {
                int pos=X(x)*3;
                return Color.FromArgb(Marshal.ReadByte(rawRow,pos+2),Marshal.ReadByte(rawRow,pos+1),Marshal.ReadByte(rawRow,pos));
            }
            if(offset<0) return line.GetPixel(X(x),0);
            int i=(offset+X(x))*4;
            return Color.FromArgb(rows[i+2],rows[i+1],rows[i]);
        }
        int X(int sourceX) { return Coordinate(sourceX,source.Width,dest.Width); }
        int Y(int sourceY) { return Coordinate(sourceY,source.Height,dest.Height); }
        internal Observer(Rectangle display, Size source,bool compositor=true,int forceMethod=0)
        {
            this.source=source;
            double scale=Math.Min((double)display.Width/source.Width,(double)display.Height/source.Height);
            int w=(int)Math.Round(source.Width*scale), h=(int)Math.Round(source.Height*scale);
            dest=new Rectangle(display.Left+(display.Width-w)/2,display.Top+(display.Height-h)/2,w,h);
            line=new Bitmap(w,1);
            graphics=Graphics.FromImage(line);
            if(compositor && Environment.GetEnvironmentVariable("DUET_QA_HIGH_RESOLUTION")=="1") {
                int top=dest.Top-display.Top;
                var footer=Footer(source);
                for(int method=forceMethod==0 ? 1 : forceMethod;method<=(forceMethod==0 ? 2 : forceMethod);method++) {
                    int hr=OpenObserver(method,display.Left,display.Top,dest.Left-display.Left,w,
                        top+Y(ProbeY(source.Height)),top+Y(footer.Top+footer.Height/2),out capture);
                    Console.WriteLine("OBSERVER method={0} HRESULT=0x{1:X8}",method,hr);
                    if(hr>=0) { Method=(method==1 || method==4) ? "DXGI" : "WGC"; rows=new byte[w*2*4]; break; }
                }
                if(capture==IntPtr.Zero) {
                    if(forceMethod!=0) throw new NotSupportedException("Required source observer unavailable: "+forceMethod);
                    throw new IOException("Both compositor timestamp observers are unavailable on this VM.");
                }
                if(Method=="WGC") {
                    long interval; int cursor;
                    int hr=WgcOptions(capture,out interval,out cursor);
                    Console.WriteLine("WGC OPTIONS status={0:X8} min_interval_100ns={1} capture_cursor={2}",hr,interval,cursor);
                }
            }
        }
        void Sample(int y) { offset=-1; graphics.CopyFromScreen(dest.Left,dest.Top+Y(y),0,0,line.Size); }
        bool Cell(int x, int row, bool right)
        {
            Color actual=Pixel(x), expected=Colors[RowColor(row,right)];
            return Math.Abs(actual.R-expected.R)<48 && Math.Abs(actual.G-expected.G)<48 && Math.Abs(actual.B-expected.B)<48;
        }
        internal int Frame(Scene scene, out bool coherent)
        {
            if(capture!=IntPtr.Zero) {
                int skipped; long time;
                int status=ReadObserver(capture,rows,out time,out skipped);
                if(status<0) Marshal.ThrowExceptionForHR(status);
                if(status>0) {
                    if(time<Timestamp || time>Now+Ticks(1)) throw new IOException("Compositor clock is outside QPC domain.");
                    Timestamp=time;
                    Skipped+=skipped;
                }
                offset=0;
            } else {
                Sample(ProbeY(source.Height)); Timestamp=Now;
            }
            return Decode(scene,out coherent);
        }
        internal int Decode(Scene scene, out bool coherent)
        {
            int y=ProbeY(source.Height);
            int result=ReadMarker(Marker(source));
            int row=scene==Scene.Redraw ? result : y/DocumentRow+(result==Calibration ? 0 : result);
            coherent=result>=0 && ((scene!=Scene.Scroll && scene!=Scene.Redraw) || (Cell(40,row,false) && Cell(source.Width-40,row,true)));
            if(diagnosticEpoch!=0 && Pixel(Marker(source).Right+8).ToArgb()!=EpochColor.ToArgb()) coherent=false;
            return result;
        }
        internal int FooterFrame()
        {
            var footer=Footer(source);
            if(capture!=IntPtr.Zero) offset=dest.Width; else Sample(footer.Top+footer.Height/2);
            return ReadMarker(footer);
        }
        int ReadMarker(Rectangle marker)
        {
            int result=0;
            for (int b=0;b<10;b++) {
                int level=Pixel(marker.Left+8+16*b).R;
                if (level>55 && level<200 || b==0 && level>55 || b==1 && level<200) return -1;
                if (b>=2 && level>=200) result|=1<<(b-2);
            }
            return result;
        }
        internal int CountWrongDocumentCells(int offsetRows)
        {
            int wrong=0;
            for(int y=DocumentRow/2;y<source.Height;y+=DocumentRow) {
                Sample(y);
                int row=y/DocumentRow+offsetRows;
                if(!Cell(40,row,false)) wrong++;
                if(!Cell(source.Width-40,row,true)) wrong++;
            }
            return wrong;
        }
        internal double DocumentPixelError(Rectangle primary)
        {
            // Compare both complete visible viewports after normalizing the monitor geometries.
            // Filtering before comparison reduces sensitivity to subpixel text and JPEG ringing.
            Size sample=new Size(Math.Min(source.Width,640),Math.Max(1,Math.Min(source.Width,640)*source.Height/source.Width));
            using(var expected=Snapshot(primary,sample))
            using(var actual=Snapshot(dest,sample)) {
                long error=0;
                for(int y=0;y<sample.Height;y++)
                    for(int x=0;x<sample.Width;x++) {
                        var a=expected.GetPixel(x,y); var b=actual.GetPixel(x,y);
                        error+=Math.Abs(a.R-b.R)+Math.Abs(a.G-b.G)+Math.Abs(a.B-b.B);
                    }
                return (double)error/(3*sample.Width*sample.Height);
            }
        }
        internal string NativeRgbError(Rectangle primary,Version version,string pass,string mode)
        {
            if(primary.Size!=dest.Size) return "NA"; // no interpolation on unequal viewports
            string prefix=null;
            string folder=Environment.GetEnvironmentVariable("DUET_QA_SCREENSHOTS");
            if(folder!=null && (pass=="ABCDEF-C" || pass=="ABCDEF-E" || pass=="ABCDEF-F" || pass=="CE-C" || pass=="CE-E")) {
                Directory.CreateDirectory(folder);
                prefix=Path.Combine(folder,version+"-"+pass+"-"+mode);
            }
            byte[] baseline=NativeRgb(primary,prefix==null ? null : prefix+"-source.png");
            byte[] output=NativeRgb(dest,prefix==null ? null : prefix+"-viewer.png");
            long error=0;
            for(int i=0;i<baseline.Length;i++) error+=Math.Abs((int)baseline[i]-output[i]);
            return (error/(double)baseline.Length).ToString("F4",CultureInfo.InvariantCulture);
        }
        internal static byte[] NativeRgb(Rectangle area,string png)
        {
            using(var bitmap=new Bitmap(area.Width,area.Height,PixelFormat.Format24bppRgb)) {
                using(var g=Graphics.FromImage(bitmap)) g.CopyFromScreen(area.Location,Point.Empty,area.Size);
                if(png!=null) bitmap.Save(png,ImageFormat.Png);
                var bits=bitmap.LockBits(new Rectangle(Point.Empty,area.Size),ImageLockMode.ReadOnly,bitmap.PixelFormat);
                try {
                    byte[] pixels=new byte[area.Width*area.Height*3];
                    for(int y=0;y<area.Height;y++)
                        Marshal.Copy(IntPtr.Add(bits.Scan0,y*bits.Stride),pixels,y*area.Width*3,area.Width*3);
                    return pixels;
                } finally { bitmap.UnlockBits(bits); }
            }
        }
        static Bitmap Snapshot(Rectangle area,Size sample)
        {
            var result=new Bitmap(sample.Width,sample.Height);
            using(var full=new Bitmap(area.Width,area.Height))
            using(var screen=Graphics.FromImage(full))
            using(var down=Graphics.FromImage(result)) {
                screen.CopyFromScreen(area.Location,Point.Empty,area.Size);
                down.InterpolationMode=InterpolationMode.HighQualityBicubic;
                down.DrawImage(full,new Rectangle(Point.Empty,sample),new Rectangle(Point.Empty,full.Size),GraphicsUnit.Pixel);
            }
            return result;
        }
        public void Dispose() { if(capture!=IntPtr.Zero) CloseObserver(capture); graphics.Dispose(); line.Dispose(); }
    }

    // Source uses a real message loop, including translation of native key input to WM_CHAR.
    sealed class SourceDesktop : IDisposable
    {
        internal readonly Source Window;
        readonly Thread ui;
        internal SourceDesktop(Rectangle display)
        {
            Source result=null;
            Exception failure=null;
            using (var ready=new ManualResetEvent(false)) {
                ui=new Thread(delegate() {
                    try {
                        using(var window=new Source(display)) {
                            window.Shown += delegate { result=window; ready.Set(); };
                            Application.Run(window);
                        }
                    } catch(Exception e) { failure=e; if(result==null) ready.Set(); }
                }) { IsBackground=true };
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                if(!ready.WaitOne(15000) || failure!=null || result==null)
                    throw new InvalidOperationException("Could not start the test source.",failure);
            }
            Window=result;
        }
        public void Dispose()
        {
            if(ui.IsAlive) Window.BeginInvoke(new MethodInvoker(Window.Close));
            ui.Join(2000);
        }
    }

    static void Calibrate(Source source, Observer observer, Scene scene)
    {
        source.Invoke(new MethodInvoker(delegate { source.Reset(scene); }));
        long start=Now;
        bool coherent;
        while(observer.Frame(scene,out coherent)!=Calibration || !coherent ||
            (scene==Scene.Editing && observer.FooterFrame()!=Calibration) || GetForegroundWindow()!=source.Handle) {
            if(Now-start>Ticks(15000)) throw new TimeoutException("Test source did not receive focus or its calibration marker did not reach the viewer: "+scene);
            Thread.Sleep(5);
        }
    }

    static void Send(Form view, IntPtr sourceHandle, Rectangle bounds, Scene scene)
    {
        if(GetForegroundWindow()!=sourceHandle) throw new InvalidOperationException("Test source lost the foreground.");
        if(IsKey(scene)) {
            var down=Message.Create(view.Handle,0x100,(IntPtr)(int)Keys.X,(IntPtr)1);
            var up=Message.Create(view.Handle,0x101,(IntPtr)(int)Keys.X,(IntPtr)1);
            if(!view.PreProcessMessage(ref down) || !view.PreProcessMessage(ref up)) throw new IOException("Viewer did not route the test key.");
        } else if(scene==Scene.Click) {
            var viewport=(Rectangle)view.GetType().GetProperty("ImageBounds",Instance).GetValue(view,null);
            int x=bounds.Width/2, y=ProbeY(bounds.Height);
            if(WindowFromPoint(new Point(bounds.Left+x,bounds.Top+y))!=sourceHandle)
                throw new InvalidOperationException("Click target is outside the fixture.");
            var click=new MouseEventArgs(MouseButtons.Left,1,viewport.Left+Coordinate(x,bounds.Width,viewport.Width),
                viewport.Top+Coordinate(y,bounds.Height,viewport.Height),0);
            view.GetType().GetMethod("OnMouseDown",Instance).Invoke(view,new object[]{click});
            view.GetType().GetMethod("OnMouseUp",Instance).Invoke(view,new object[]{click});
        } else {
            var sourceTarget=new Point(bounds.Left+bounds.Width/4,bounds.Top+bounds.Height/2);
            if(WindowFromPoint(sourceTarget)!=sourceHandle) throw new InvalidOperationException("Wheel target is outside the fixture.");
            double scale=Math.Min((double)view.ClientSize.Width/bounds.Width,(double)view.ClientSize.Height/bounds.Height);
            int x=view.ClientSize.Width/2-(int)Math.Round(bounds.Width*scale/4);
            var wheel = new MouseEventArgs(MouseButtons.None,0,x,view.ClientSize.Height/2,-120);
            view.GetType().GetMethod("OnMouseWheel",Instance).Invoke(view,new object[]{wheel});
        }
    }

    sealed class SourceScrollAudit : IDisposable
    {
        int closed;
        readonly Thread worker;
        Exception error;
        internal SourceScrollAudit(Rectangle bounds,Source source,byte[] content,string pass,string mode,int count)
        {
            worker=new Thread(delegate() {
                try {
                    // The 1.7 host already owns the same process's DXGI duplication for
                    // this output. WGC can independently observe either host version.
                    using(var observer=new Observer(bounds,bounds.Size,true,3))
                    using(var timer=new Deadline()) {
                        long last=0;
                        int frames=0,bad=0;
                        while(Volatile.Read(ref closed)==0) {
                            bool coherent; int serial=observer.Frame(Scene.Scroll,out coherent);
                            if(observer.Timestamp!=last && serial>=1 && serial<=count && source.Received[serial]>0) {
                                last=observer.Timestamp;
                                int different,strong,cells; long sum;
                                observer.CheckFullScroll(content,serial,out different,out strong,out cells,out sum);
                                frames++; if(cells!=0) {
                                    bad++;
                                    if(bad<=2) observer.SaveScrollEvidence(content,serial,pass,"source-"+mode,bad);
                                }
                                Console.WriteLine("INTEGRITY SOURCE pass={0} mode={1} serial={2} different_pixels={3} wrong_grid_cells={4} capture_qpc={5} read_qpc={6}",
                                    pass,mode,serial,different,cells,observer.Timestamp,Now);
                            }
                            timer.Until(Now+Ticks(2));
                        }
                        Console.WriteLine("INTEGRITY SOURCE-TOTAL pass={0} mode={1} frames={2} wrong={3}",pass,mode,frames,bad);
                    }
                } catch(Exception e) { error=e; }
            }){IsBackground=true};
            worker.Start();
        }
        public void Dispose()
        {
            Volatile.Write(ref closed,1);
            if(!worker.Join(4000)) throw new TimeoutException("Source grid audit did not finish.");
            if(error!=null) throw new IOException("Source grid audit failed.",error);
        }
    }

    static void Measure(Source source, Form view, Observer observer, PaintedFrames probe, Relay relay, Scene scene, Version version, string pass, Rectangle bounds,int rate=30)
    {
        string mode=scene.ToString().ToLowerInvariant()+(rate==60 ? "60" : "");
        Calibrate(source,observer,scene);
        string work=Environment.GetEnvironmentVariable("DUET_QA_SCENES");
        bool trace=work=="trace" || work=="atomic";
        bool auditScroll=work=="integrity" || trace;
        byte[] reference=auditScroll ? (byte[])source.Invoke(new Func<byte[]>(source.ReferenceDocument)) : null;
        int auditFrames=0,auditExact=0,auditWrongCells=0,auditStrong=0,auditSerialRegressions=0,auditLatest=0,auditColorEvidence=0;
        long auditStamp=0;
        bool keys=IsKey(scene) || scene==Scene.Click;
        int count=keys ? 32 : (rate==60 ? MaxChanges : Changes);
        long[] issued=new long[count+1], painted=new long[count+1], sampledAt=new long[count+1];
        var lat=new List<double>(); var firstRead=new List<double>(); var upstream=new List<double>(); var downstream=new List<double>();
        var ages=new List<double>(); var gaps=new List<double>(); var spacing=new List<double>();
        int seen=0, mismatch=0, stop=0;
        var sourceHandle=source.Handle;
        // Let the calibration frame settle. Quiet-desktop observations include both application
        // roles and the relay in this process, measured without any screen sampling.
        Thread.Sleep(350);
        if(scene==Scene.Typing) {
            long before=Interlocked.Read(ref relay.VideoBytes), tick=Now;
            using(var proc=Process.GetCurrentProcess()) {
                var oldCpu=proc.TotalProcessorTime;
                Thread.Sleep(1200);
                double elapsed=Ms(Now-tick);
                Console.WriteLine("IDLE version={0} pass={1} interval_ms={2:F1} downstream_bytes={3} process_cpu_ms_per_second={4:F1}",
                    version,pass,elapsed,Interlocked.Read(ref relay.VideoBytes)-before,
                    (proc.TotalProcessorTime-oldCpu).TotalMilliseconds*1000/elapsed);
            }
        }
        bool verifyPaint=keys && probe!=null;
        bool trackPaint=probe!=null && (keys || Environment.GetEnvironmentVariable("DUET_QA_HIGH_RESOLUTION")=="1");
        if(trackPaint) view.Invoke(new MethodInvoker(delegate {
            probe.Begin(scene,painted);
            if(trace) probe.GridAudit=(serial,wrong)=>Console.WriteLine("INTEGRITY CANVAS pass={0} mode={1} serial={2} wrong_grid_cells={3}",
                pass,mode,serial,wrong);
        }));
        var sourceAudit=trace ? new SourceScrollAudit(bounds,source,reference,pass,mode,count) : null;
        long bytes=Interlocked.Read(ref relay.VideoBytes), origin=Now;
        Exception driverFailure=null;
        var sender=new Thread(delegate() {
            try {
                using(var pacing=new Deadline())
                for(int i=1;i<=count && Volatile.Read(ref stop)==0;i++) {
                    if(i>1) {
                        if(keys) {
                            while(Volatile.Read(ref seen)<i-1 && Volatile.Read(ref stop)==0) pacing.Until(Now+Ticks(2));
                            if(Volatile.Read(ref stop)!=0) return;
                            // Inter-keystroke quiet time exceeds the 1.2 interaction window.
                            pacing.Until(Now+Ticks(150+(i*7)%29));
                        } else {
                            // Maintain 30 Hz without emitting compressed catch-up bursts after a stalled UI.
                            long period=rate==60 ? Stopwatch.Frequency/60 : Ticks(33);
                            pacing.Until(Math.Max(origin+(i-1)*period,Interlocked.Read(ref issued[i-1])+Ticks(rate==60 ? 14 : 28)));
                        }
                    }
                    int frame=i;
                    if(scene==Scene.Stress || scene==Scene.Redraw) {
                        source.Invoke(new MethodInvoker(delegate {
                            Interlocked.Exchange(ref issued[frame],Now);
                            source.Change(frame);
                        }));
                    } else {
                        view.Invoke(new MethodInvoker(delegate {
                            Interlocked.Exchange(ref issued[frame],Now);
                            Send(view,sourceHandle,bounds,scene);
                        }));
                    }
                }
            } catch(Exception e) { Volatile.Write(ref driverFailure,e); }
        }) { IsBackground=true };
        sender.Start();
        long lastSample=origin, lastPresent=0;
        var intervals=new List<double>();
        var deliveries=new List<int>();
        int oldSkipped=observer.Skipped;
        try {
            using(var pacing=new Deadline())
            while(Volatile.Read(ref seen)<count) {
                if(Volatile.Read(ref driverFailure)!=null) throw new IOException("The input driver failed.",driverFailure);
                bool coherent;
                int frame=observer.Frame(scene,out coherent);
                long sampled=observer.Timestamp, polled=Now;
                gaps.Add(Ms(polled-lastSample)); lastSample=polled;
                if(auditScroll && sampled!=auditStamp && frame>=1 && frame<=count && Interlocked.Read(ref issued[frame])!=0) {
                    auditStamp=sampled;
                    int different,strong,cells; long rgb;
                    observer.CheckFullScroll(reference,frame,out different,out strong,out cells,out rgb);
                    auditFrames++; if(different==0) auditExact++;
                    if(strong>auditStrong) auditStrong=strong;
                    if(cells!=0) auditWrongCells++;
                    if(cells!=0 && auditWrongCells<=2) observer.SaveScrollEvidence(reference,frame,pass,mode,auditWrongCells);
                    if(cells==0 && strong!=0 && auditColorEvidence<2)
                        observer.SaveScrollEvidence(reference,frame,pass,mode+"-rgb",++auditColorEvidence);
                    if(frame<auditLatest) auditSerialRegressions++;
                    auditLatest=frame;
                    Console.WriteLine("INTEGRITY FRAME pass={0} mode={1} serial={2} different_pixels={3} strong_pixels={4} wrong_grid_cells={5} rgb_sum={6}",
                        pass,mode,frame,different,strong,cells,rgb);
                }
                // A virtual output can supply a Present timestamp from the previous
                // refresh for an already updated surface. Content-integrity runs use
                // read completion for causality and never enter the latency comparison.
                if(auditScroll) sampled=polled;
                if(frame>=1 && frame<=count && Interlocked.Read(ref issued[frame])!=0) {
                    // Verify the distant status marker on the actual output, outside the
                    // central marker latency clock. The next key waits for both markers.
                    if(coherent && frame>Volatile.Read(ref seen) && scene==Scene.Editing)
                        coherent=observer.FooterFrame()==frame;
                    if(!coherent) mismatch++;
                    else if(frame>Volatile.Read(ref seen)) {
                        long sent=Interlocked.Read(ref issued[frame]), arrived=Interlocked.Read(ref source.Received[frame]);
                        if(arrived<sent || arrived>sampled) throw new IOException("Unexpected source timestamp at frame "+frame);
                        lat.Add(Ms(sampled-sent)); upstream.Add(Ms(arrived-sent)); downstream.Add(Ms(sampled-arrived));
                        firstRead.Add(Ms(polled-sent));
                        if(lastPresent!=0) intervals.Add(Ms(sampled-lastPresent));
                        lastPresent=sampled;
                        deliveries.Add(frame);
                        sampledAt[frame]=sampled;
                        Volatile.Write(ref seen,frame);
                    }
                }
                if(polled-origin>Ticks(35000)) throw new TimeoutException("Viewer did not reach final state in "+scene+
                    ", seen="+seen+", source_events="+source.Received.Count(t=>t!=0)+", incoherent_reads="+mismatch);
                if(seen<count) pacing.Until(Now+Ticks(2));
            }
        } finally {
            Volatile.Write(ref stop,1); sender.Join(2000);
            if(trackPaint) view.Invoke(new MethodInvoker(delegate { probe.Times=null; probe.GridAudit=null; }));
            if(sourceAudit!=null) sourceAudit.Dispose();
        }
        long scenarioBytes=Interlocked.Read(ref relay.VideoBytes)-bytes;
        if(auditScroll) {
            long pixels=bounds.Width*bounds.Height-Marker(bounds.Size).Width*Marker(bounds.Size).Height;
            Console.WriteLine("INTEGRITY SUMMARY pass={0} mode={1} checked_frames={2} pixels_per_frame={3} exact_frames={4} frames_with_wrong_grid={5} max_strong_pixels={6} serial_regressions={7}",
                pass,mode,auditFrames,pixels,auditExact,auditWrongCells,auditStrong,auditSerialRegressions);
            if(auditFrames<10) throw new IOException("Too few independently sampled scroll frames in "+pass+" / "+mode);
        }
        if(lat.Count<3 || source.Received.Take(count+1).Count(t=>t!=0)!=count) throw new IOException("Missing benchmark events in "+scene);
        if(scene==Scene.Scroll) {
            int wrong=observer.CountWrongDocumentCells(count);
            if(wrong!=0) throw new IOException("Final scrolled document contains "+wrong+" stale or incorrect color cells.");
        }
        double error=observer.DocumentPixelError(bounds);
        // Fixed quiet interval across releases. Exclude both quality checks from interaction timing.
        Thread.Sleep(1500);
        double settledError=observer.DocumentPixelError(bounds);
        if(!keys) {
            int displayed=-1;
            for(long t=origin+Ticks(250);t<issued[count];t+=Ticks(5)) {
                while(displayed+1<deliveries.Count && sampledAt[deliveries[displayed+1]]<=t) displayed++;
                ages.Add(Ms(t-(displayed<0 ? origin : issued[deliveries[displayed]])));
            }
        }
        foreach(double interval in intervals) Console.WriteLine("CADENCE SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",
            version,pass,mode,interval);
        foreach(double age in ages) Console.WriteLine("AGE SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",
            version,pass,mode,age);
        if(!keys && ages.Count==0) throw new IOException("Missing continuous activity samples.");
        for(int i=2;i<=count;i++) spacing.Add(Ms(issued[i]-issued[i-1]));
        var keyPaint=new List<double>(); var localPaint=new List<double>();
        var remotePaint=new List<double>(); var readback=new List<double>();
        if(verifyPaint) for(int i=1;i<=count;i++) {
            long sourceDrawn=Interlocked.Read(ref source.Drawn[i]);
            if(painted[i]<issued[i] || sampledAt[i]==0 || sourceDrawn<source.Received[i])
                throw new IOException("Missing independently verified paint at key "+i+" in "+scene);
            keyPaint.Add(Ms(painted[i]-issued[i]));
            localPaint.Add(Ms(sourceDrawn-source.Received[i]));
            remotePaint.Add(Ms(painted[i]-sourceDrawn));
            readback.Add(Ms(sampledAt[i]-painted[i]));
        }
        if(verifyPaint) {
            var stages=new[]{upstream,localPaint,remotePaint,readback};
            var names=new[]{"HANDLER","SOURCEPAINT","REMOTEVIEW","COMPOSITE"};
            for(int stage=0;stage<stages.Length;stage++) foreach(double elapsed in stages[stage])
                Console.WriteLine("{0} SAMPLE version={1} pass={2} mode={3} elapsed_ms={4:F3}",
                    names[stage],version,pass,mode,elapsed);
        }
        if(trackPaint) {
            long last=0;
            for(int i=1;i<=count;i++) if(painted[i]>=issued[i]) {
                Console.WriteLine("PAINT SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",version,pass,mode,Ms(painted[i]-issued[i]));
                if(last>0) Console.WriteLine("PAINTGAP SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",version,pass,mode,Ms(painted[i]-last));
                last=painted[i];
            }
        }
        foreach(double sample in lat) Console.WriteLine("PIXEL SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",
            version,pass,mode,sample);
        foreach(double sample in firstRead) Console.WriteLine("READPIXEL SAMPLE version={0} pass={1} mode={2} elapsed_ms={3:F3}",
            version,pass,mode,sample);
        bool directComposition=(bool)view.Invoke(new Func<bool>(delegate {
            var canvas=view.GetType().GetField("canvas",Instance).GetValue(view);
            var active=canvas.GetType().GetProperty("HasPresenter",Instance);
            return active!=null && (bool)active.GetValue(canvas,null);
        }));
        Console.WriteLine("DISPLAY LATENCY version={0} pass={1} mode={2} link_mbit=30 source={3}x{4} changes={5} observed={6} " +
            "presented_p50_ms={7:F1} presented_p95_ms={8:F1} final_ms={9:F1} source_handler_p50_ms={10:F1} source_handler_p95_ms={11:F1} " +
            "handler_to_pixels_p50_ms={12:F1} handler_to_pixels_p95_ms={13:F1} observer_interval_p95_ms={14:F1} " +
            "issue_interval_p50_ms={15:F1} issue_interval_p95_ms={16:F1} downstream_bytes={17} incoherent_reads={18} " +
            "sampled_age_p95_ms={19} final_grid_cells={20} elapsed_ms={21:F1} final_image_mean_rgb_error={22} "+
            "window_paint_samples={23} key_to_window_paint_p50_ms={24} key_to_window_paint_p95_ms={25} "+
            "source_redraw_p50_ms={26} source_draw_to_viewer_paint_p50_ms={27} viewer_paint_to_screen_read_p50_ms={28} observer={29} frame_gap_p95_ms={30} observer_dropped={31} settled_1500ms_mean_rgb_error={32} settled_native_rgb_error={33} direct_composition={34} target_hz={35}",
            version,pass,mode,bounds.Width,bounds.Height,count,lat.Count,P(lat,.5),P(lat,.95),lat.Last(),
            P(upstream,.5),P(upstream,.95),P(downstream,.5),P(downstream,.95),P(gaps,.95),P(spacing,.5),P(spacing,.95),
            scenarioBytes,mismatch,ages.Count==0 ? "NA" : P(ages,.95).ToString("F1"),
            scene==Scene.Scroll ? 2*((bounds.Height+DocumentRow-1-DocumentRow/2)/DocumentRow) : 0,Ms(lastSample-origin),error.ToString("F2"),
            keyPaint.Count,PercentileOrNA(keyPaint,.5),PercentileOrNA(keyPaint,.95),PercentileOrNA(localPaint,.5),
            PercentileOrNA(remotePaint,.5),PercentileOrNA(readback,.5),observer.Method,PercentileOrNA(intervals,.95),observer.Skipped-oldSkipped,settledError.ToString("F3"),observer.NativeRgbError(bounds,version,pass,rate==60 ? "Scroll60" : scene.ToString()),directComposition,keys ? "discrete" : rate.ToString());
        if(scene==Scene.Typing) Console.WriteLine("TYPING LATENCY version={0} pass={1} link_mbit=30 samples={2} key_to_pixels_p50_ms={3:F1} key_to_pixels_p95_ms={4:F1}",version,pass,count,P(lat,.5),P(lat,.95));
    }

    static string PercentileOrNA(List<double> values,double q)
    { return values.Count==0 ? "NA" : P(values,q).ToString("F1",CultureInfo.InvariantCulture); }

    static void CheckHint(Source source,Form view,Observer observer,Rectangle secondary)
    {
        Calibrate(source,observer,Scene.Scroll);
        Func<bool[]> state=()=> (bool[])view.Invoke(new Func<bool[]>(delegate {
            var hint=(Control)view.GetType().GetField("hintControl",Instance).GetValue(view);
            var canvas=view.GetType().GetField("canvas",Instance).GetValue(view);
            var property=canvas==null ? null : canvas.GetType().GetProperty("HasPresenter",Instance);
            return new[]{hint.Visible,property!=null && (bool)property.GetValue(canvas,null)};
        }));
        var initial=state();
        Console.WriteLine("HINT calibrated_visible={0} calibrated_presenter={1}",initial[0],initial[1]);
        var hintRect=(Rectangle)view.Invoke(new Func<Rectangle>(delegate {
            return ((Control)view.GetType().GetField("hintControl",Instance).GetValue(view)).Bounds;
        }));
        view.Invoke(new MethodInvoker(delegate {
            view.GetType().GetMethod("OnMouseMove",Instance).Invoke(view,new object[]{new MouseEventArgs(MouseButtons.None,0,view.ClientSize.Width/2,1,0)});
        }));
        long start=Now;
        while(true) {
            var s=state(); if(s[0] && s[1]) break;
            if(Now-start>Ticks(1500)) throw new IOException("Child hint and GPU presentation did not become active together.");
            Thread.Sleep(10);
        }
        Thread.Sleep(100);
        string folder=Environment.GetEnvironmentVariable("DUET_QA_SCREENSHOTS");
        Directory.CreateDirectory(folder);
        var shown=Observer.NativeRgb(secondary,Path.Combine(folder,"hint-shown.png"));
        while(state()[0]) {
            if(Now-start>Ticks(4800)) throw new IOException("Hover hint did not hide on its timer.");
            Thread.Sleep(15);
        }
        double duration=Ms(Now-start);
        Thread.Sleep(150);
        var hidden=Observer.NativeRgb(secondary,Path.Combine(folder,"hint-hidden.png"));
        int inside=0,outside=0;
        for(int y=0;y<secondary.Height;y++) for(int x=0;x<secondary.Width;x++) {
            int i=(y*secondary.Width+x)*3;
            if(shown[i]==hidden[i] && shown[i+1]==hidden[i+1] && shown[i+2]==hidden[i+2]) continue;
            if(hintRect.Contains(x,y)) inside++; else outside++;
        }
        var end=state();
        Console.WriteLine("HINT visible_to_hidden_ms={0:F1} diff_inside={1} diff_outside={2} hint={3} hidden_presenter={4}",
            duration,inside,outside,hintRect,end[1]);
        if(inside<hintRect.Width*hintRect.Height/2 || outside!=0 || !end[1])
            throw new IOException("Hint visibility or surrounding GPU desktop content was incorrect.");
    }

    static void Compare(string hostPath,string viewerPath,string pass,bool duplex,bool clicksOnly)
    {
        var screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ToArray();
        if(screens.Length!=2 || screens[0].Bounds.IntersectsWith(screens[1].Bounds)) throw new Exception("Need two extended displays.");
        var primary=screens[0].Bounds; var secondary=screens[1].Bounds;
        if(Environment.GetEnvironmentVariable("DUET_QA_HIGH_RESOLUTION")=="1") {
            RefreshDetails("source",primary); RefreshDetails("viewer",secondary);
        }
        bool mixed=!String.Equals(hostPath,viewerPath,StringComparison.OrdinalIgnoreCase);
        // LoadFile keeps the named assemblies separate when using different releases in
        // one process. Their optional native payloads resolve next to their own EXEs.
        var hostRelease=Assembly.LoadFile(Path.GetFullPath(hostPath));
        var a=mixed ? Assembly.LoadFile(Path.GetFullPath(viewerPath)) : hostRelease;
        var h=hostRelease.GetType("DuetDesk.HostEngine",true);
        var v=a.GetType("DuetDesk.ViewerSession",true);
        var w=hostRelease.GetType("DuetDesk.Wire",true);
        var makeCert=w.GetMethod("NewAudioHostCertificate",Static) ?? w.GetMethod("NewHostCertificate",Static) ?? w.GetMethod("NewCertificate",Static);
        AudioLoad audio=duplex ? new AudioLoad() : null;
        bool externalAudio=duplex && h.GetProperty("AudioFactory",Instance)==null;
        Action<string> log=s=>Console.WriteLine("SESSION "+s);
        Func<Rectangle[]> output=()=>new[]{secondary};
        var freePort=new TcpListener(IPAddress.Loopback,0);
        freePort.Start(); int hostPort=Port(freePort); freePort.Stop();
        using(var desktop=new SourceDesktop(primary))
        using(var host=(IDisposable)Activator.CreateInstance(h,Instance,null,new object[]{log},null))
        using(var viewer=(IDisposable)Activator.CreateInstance(v,Instance,null,new object[]{log,output},null))
        using(var cert=(X509Certificate2)makeCert.Invoke(null,null))
        using(var relay=new Relay(hostPort))
        using(var dispatch=new Control()) {
            IntPtr ui=dispatch.Handle;
            if(audio!=null && !externalAudio) { audio.Attach(host,false); audio.Attach(viewer,true); }
            var options=v.GetMethod("SetAudioOptions",Instance);
            if(options!=null) options.Invoke(viewer,new object[]{duplex,duplex});
            string pin=(string)w.GetMethod("Fingerprint",Static).Invoke(null,new object[]{cert});
            Func<string,bool> allow=peer=>peer=="127.0.0.1";
            h.GetMethod("Start",Instance).Invoke(host,new object[]{IPAddress.Loopback,hostPort,cert,"394821",allow});
            v.GetMethod("Start",Instance,null,new[]{typeof(string),typeof(int),typeof(string),typeof(string),typeof(int)},null)
                .Invoke(viewer,new object[]{"127.0.0.1",relay.ClientPort,"394821",pin,1});
            Exception failure=null;
            string workload=Environment.GetEnvironmentVariable("DUET_QA_SCENES");
            var observe=new Thread(delegate() {
                try {
                    Form view=null;
                    long start=Now;
                    while(view==null) {
                        view=(Form)dispatch.Invoke(new Func<Form>(()=>Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.GetType().Name=="MonitorWindow" && f.Visible)));
                        if(Now-start>Ticks(15000)) throw new TimeoutException("Viewer did not open.");
                        if(view==null) Thread.Sleep(10);
                    }
                    bool audit=workload=="integrity" || workload=="trace" || workload=="atomic";
                    if(workload=="atomic") desktop.Window.Invoke(new MethodInvoker(desktop.Window.StartFlipDocument));
                    using(var sidecar=externalAudio ? new Sidecar(relay,cert,pin,audio,log) : null)
                    using(var observer=new Observer(secondary,primary.Size,true,audit ? 4 : 0)) {
                        PaintedFrames probe=(PaintedFrames)view.Invoke(new Func<PaintedFrames>(()=>
                            a.GetName().Version>=new Version(1,2) ? new PaintedFrames(view,primary.Size) : null));
                        try {
                            bool v18=Environment.GetEnvironmentVariable("DUET_QA_SERIES")=="1.8";
                            var scenes=workload=="hint" ? new Scene[0] : audit ? new[]{Scene.Scroll,Scene.Scroll} :
                                workload=="quick" ? new[]{Scene.Scroll,Scene.Scroll,Scene.Redraw} :
                                workload=="scroll60" ? new[]{Scene.Scroll} :
                                workload=="motion" && v18 ? new[]{Scene.Scroll,Scene.Scroll,Scene.Stress,Scene.Redraw} :
                                workload=="motion" ? new[]{Scene.Scroll,Scene.Stress,Scene.Redraw} :
                                (workload=="input" || workload=="quickinput") ? new[]{Scene.Typing,Scene.Click} : clicksOnly ? new[]{Scene.Click} : mixed ? new[]{Scene.Editing,Scene.Scroll} : new[]{Scene.Typing,Scene.Editing,Scene.Scroll,Scene.Stress};
                            if(audio!=null) audio.Wait();
                            if(workload=="hint") CheckHint(desktop.Window,view,observer,secondary);
                            int scrollCount=0;
                            foreach(var scene in scenes) {
                                int rate=scene==Scene.Scroll && (++scrollCount==2 || workload=="scroll60") ? 60 : 30;
                                int stereo=audio!=null ? Volatile.Read(ref audio.Received[0]) : 0;
                                int mic=audio!=null ? Volatile.Read(ref audio.Received[1]) : 0;
                                long begun=Now;
                                Measure(desktop.Window,view,observer,probe,relay,scene,a.GetName().Version,pass,primary,rate);
                                if(audio!=null) {
                                    double elapsed=Ms(Now-begun)/1000d;
                                    stereo=Volatile.Read(ref audio.Received[0])-stereo;
                                    mic=Volatile.Read(ref audio.Received[1])-mic;
                                    Console.WriteLine("AUDIO LOAD mode={0} seconds={1:F2} stereo_10ms_blocks={2} mic_10ms_blocks={3}",scene,elapsed,stereo,mic);
                                    if(stereo<elapsed*70 || mic<elapsed*70) throw new IOException("Sustained duplex audio load fell below 70% of nominal.");
                                }
                            }
                        } finally { if(probe!=null) view.Invoke(new MethodInvoker(probe.Dispose)); }
                    }
                } catch(Exception e) { failure=e; }
                finally { dispatch.BeginInvoke(new MethodInvoker(delegate {
                    // Stop the normal window/capture sessions while the UI still pumps and the
                    // relay is live. Dispose must not race an unsolicited transport shutdown.
                    try {
                        v.GetMethod("Stop",Instance).Invoke(viewer,null);
                        h.GetMethod("Stop",Instance).Invoke(host,null);
                    } catch(Exception e) { if(failure==null) failure=e; }
                    finally { Application.ExitThread(); }
                })); }
            }) { IsBackground=true };
            observe.Start();
            Application.Run();
            observe.Join();
            if(failure!=null) throw new Exception("Visible-output measurement failed.",failure);
            if(mixed) Console.WriteLine("MIXED VERSION PASS host={0} viewer={1} checked=key,wheel,two_regions,document",
                hostRelease.GetName().Version,a.GetName().Version);
        }
    }

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint dx,uint dy,int data,UIntPtr extra);
    static void RefreshDetails(string role,Rectangle display)
    {
        int hz; uint numerator,denominator; long period;
        int hr=Observer.DisplayRefresh(display.Left,display.Top,out hz,out numerator,out denominator,out period);
        Console.WriteLine("DISPLAY REFRESH role={0} width={1} height={2} dm_frequency_hz={3} dwm_status={4:X8} dwm_global_rate={5}/{6} dwm_period_ms={7:F3}",
            role,display.Width,display.Height,hz,hr,numerator,denominator,Ms(period));
    }
    static string SourceBackend(Type frameType,object frame)
    {
        var fast=frameType.GetField("fast",Instance).GetValue(frame);
        if(fast==null) return "GDI";
        var graphics=fast.GetType().GetProperty("Graphics",Instance);
        return graphics!=null && (bool)graphics.GetValue(fast,null) ? "WGC" : "DXGI";
    }
    static void SourceIdle(string app)
    {
        var release=Assembly.LoadFile(Path.GetFullPath(app));
        var type=release.GetType("DuetDesk.HostEngine+MonitorFrame",true);
        var field=type.GetField("fast",Instance);
        var fallback=field.FieldType.GetMethod("TryOpen",Static,null,new[]{typeof(Rectangle),typeof(int),typeof(int),typeof(bool)},null);
        var capture=type.GetMethod("Capture",Instance,null,new[]{typeof(int)},null);
        var bounds=Screen.PrimaryScreen.Bounds;
        using(var desktop=new SourceDesktop(bounds))
        using(var observer=new Observer(bounds,bounds.Size,false))
        using(var timer=new Deadline()) {
            var source=desktop.Window;
            foreach(bool preferWgc in new[]{true,false,false,true})
            using(var frame=(IDisposable)Activator.CreateInstance(type,Instance,null,new object[]{bounds,preferWgc,bounds.Size},null)) {
                if(!preferWgc) field.SetValue(frame,fallback.Invoke(null,new object[]{bounds,bounds.Width,bounds.Height,false}));
                string backend=SourceBackend(type,frame);
                if(backend!=(preferWgc ? "WGC" : "DXGI")) throw new IOException("Idle trial did not open the requested backend: "+backend);
                diagnosticEpoch++;
                source.Invoke(new MethodInvoker(delegate {source.Reset(Scene.Click);}));
                var target=new Point(bounds.Left+bounds.Width/2,bounds.Top+ProbeY(bounds.Height));
                if(!SetCursorPos(target.X,target.Y) || WindowFromPoint(target)!=source.Handle) throw new IOException("Click escaped the fixture.");
                var stride=(int)type.GetField("stride",Instance).GetValue(frame);
                var pixels=(IntPtr)type.GetField("pixels",Instance).GetValue(frame);
                Func<int> read=delegate {
                    capture.Invoke(frame,new object[]{0}); bool ok;
                    int serial=observer.BgrFrame(pixels,stride,Scene.Click,out ok);
                    return ok ? serial : -1;
                };
                long start=Now;
                while(read()!=Calibration) {
                    if(Now-start>Ticks(4000)) throw new IOException("Missing initial source click marker.");
                    timer.Until(Now+Ticks(1));
                }
                var first=new List<double>(); var postDraw=new List<double>();
                for(int id=1;id<=32;id++) {
                    long due=Now+Ticks(150+(id*7)%29);
                    while(Now<due) {read(); timer.Until(Math.Min(due,Now+Ticks(2)));}
                    long sent=Now; mouse_event(0x0002,0,0,0,UIntPtr.Zero); mouse_event(0x0004,0,0,0,UIntPtr.Zero);
                    while(read()!=id) {
                        if(Now-sent>Ticks(3000)) throw new IOException("Missing isolated source click "+id+" in "+backend);
                        timer.Until(Now+Ticks(1));
                    }
                    long found=Now,drawn=Interlocked.Read(ref source.Drawn[id]);
                    first.Add(Ms(found-sent));
                    if(drawn!=0) postDraw.Add(Ms(found-drawn));
                    Console.WriteLine("IDLECLICK sample backend={0} serial={1} latency_ms={2:F3}",backend,id,Ms(found-sent));
                }
                Console.WriteLine("IDLECLICK summary version={0} backend_start={1} backend_end={2} captures={3} clicks_p50_ms={4:F2} clicks_p95_ms={5:F2} draw_to_capture_p50_ms={6} draw_to_capture_p95_ms={7}",
                    release.GetName().Version,backend,SourceBackend(type,frame),first.Count,P(first,.5),P(first,.95),PercentileOrNA(postDraw,.5),PercentileOrNA(postDraw,.95));
            }
        }
    }
    static void SourceCapacity(string app)
    {
        var release=Assembly.LoadFile(Path.GetFullPath(app));
        var type=release.GetType("DuetDesk.HostEngine+MonitorFrame",true);
        var capture=type.GetMethod("Capture",Instance,null,new[]{typeof(int)},null);
        var bounds=Screen.PrimaryScreen.Bounds;
        RefreshDetails("source",bounds);
        using(var desktop=new SourceDesktop(bounds)) {
            foreach(int rate in new[]{30,60}) {
                var methods=new[]{"compositor","production","GDI","WGC","WGC-full","DXGI-full"};
                foreach(string path in methods.Concat(methods.Reverse())) {
                    diagnosticEpoch++;
                    bool compositor=path!="production" && path!="GDI";
                    int backend=path=="compositor" ? 1 : path=="WGC" ? 2 : path=="WGC-full" ? 3 : path=="DXGI-full" ? 4 : 0;
                    Observer selected;
                    try { selected=new Observer(bounds,bounds.Size,compositor,backend); }
                    catch(NotSupportedException e) { Console.WriteLine("SOURCE CAPACITY unavailable={0} rate={1} reason={2}",path,rate,e.Message); continue; }
                    using(var frame=compositor ? null : (IDisposable)Activator.CreateInstance(type,Instance,null,
                            new object[]{bounds,path=="production",bounds.Size},null))
                    using(var observer=selected) {
                        string initialBackend=frame==null ? observer.Method : SourceBackend(type,frame);
                        var source=desktop.Window;
                        source.Invoke(new MethodInvoker(delegate {source.Reset(Scene.Scroll);}));
                        var target=new Point(bounds.Left+bounds.Width/4,bounds.Top+bounds.Height/2);
                        if(!SetCursorPos(target.X,target.Y) || WindowFromPoint(target)!=source.Handle) throw new IOException("Input outside the source fixture.");
                        int stride=frame==null ? 0 : (int)type.GetField("stride",Instance).GetValue(frame);
                        IntPtr pixels=frame==null ? IntPtr.Zero : (IntPtr)type.GetField("pixels",Instance).GetValue(frame);
                        long[] issued=new long[Changes+1];
                        var delays=new List<double>(); var postDraw=new List<double>(); var intervals=new List<double>();
                        var calls=new List<double>(); var sourceTimes=new List<double>(); var presentTimes=new List<double>(); int earlyPresent=0;
                        Func<int> read=delegate {
                            bool coherent;
                            int seq;
                            if(frame==null) seq=observer.Frame(Scene.Scroll,out coherent);
                            else { capture.Invoke(frame,new object[]{0}); seq=observer.BgrFrame(pixels,stride,Scene.Scroll,out coherent); }
                            return coherent ? seq : -1;
                        };
                        long calibrated=Now; while(read()!=Calibration) {
                            if(Now-calibrated>Ticks(5000)) throw new IOException("Source marker unavailable: "+path);
                            Thread.Sleep(2);
                        }
                        long start=Now+Ticks(120),last=0;
                        var sender=new Thread(delegate() {
                            using(var timer=new Deadline()) for(int i=1;i<=Changes;i++) {
                                timer.Until(start+(i-1)*Stopwatch.Frequency/rate);
                                Interlocked.Exchange(ref issued[i],Now);
                                mouse_event(0x0800,0,0,-120,UIntPtr.Zero);
                            }
                        }) { IsBackground=true };
                        sender.Start();
                        int seen=0;
                        using(var timer=new Deadline()) while(seen<Changes) {
                            long began=Now; int id=read(); long end=Now;
                            if(began>=start) calls.Add(Ms(end-began));
                            if(id>seen && id<=Changes && issued[id]>0) {
                                long timestamp=frame==null ? observer.Timestamp : end;
                                if(frame==null) {
                                    double present=Ms(timestamp-issued[id]);
                                    presentTimes.Add(present);
                                    if(present<0) earlyPresent++;
                                }
                                if(last>0) intervals.Add(Ms(timestamp-last));
                                last=timestamp; seen=id;
                                delays.Add(Ms(end-issued[id]));
                                long drawn=Interlocked.Read(ref source.Drawn[id]);
                                if(drawn!=0) postDraw.Add(Ms(end-drawn));
                            }
                            if(end-start>Ticks(10000)) throw new IOException("Source did not reach final state: "+path+" "+seen);
                            if(seen<Changes) timer.Until(Now+Ticks(1));
                        }
                        sender.Join();
                        for(int i=1;i<=Changes;i++) if(source.Received[i]>0) sourceTimes.Add(Ms(source.Received[i]-issued[i]));
                        Console.WriteLine("SOURCE CAPACITY method={0} rate={1} version={2} resolution={3}x{4} issued={5} handled={6} observed={7} input_to_capture_p50_ms={8:F2} input_to_capture_p95_ms={9:F2} draw_to_capture_p50_ms={10} frame_gap_p95_ms={11:F2} read_call_p50_ms={12:F2} read_call_p95_ms={13:F2} input_to_handler_p50_ms={14:F2} observer_missed={15} actual_issue_hz={16:F2} present_stamp_p50={17} present_stamp_p95={18} present_stamp_before_issue={19} backend_start={20} backend_end={21}",
                            path,rate,release.GetName().Version,bounds.Width,bounds.Height,Changes,sourceTimes.Count,delays.Count,
                            P(delays,.5),P(delays,.95),PercentileOrNA(postDraw,.5),P(intervals,.95),P(calls,.5),P(calls,.95),
                            P(sourceTimes,.5),observer.Skipped,(Changes-1)*1000.0/Ms(issued[Changes]-issued[1]),PercentileOrNA(presentTimes,.5),PercentileOrNA(presentTimes,.95),earlyPresent,
                            initialBackend,frame==null ? observer.Method : SourceBackend(type,frame));
                    }
                }
            }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        try {
            CultureInfo.DefaultThreadCurrentCulture=CultureInfo.InvariantCulture;
            if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
                Environment.GetEnvironmentVariable("RUNNER_OS")!="Windows" || !Environment.UserInteractive)
                throw new InvalidOperationException("Run the two-output test on the disposable Windows runner.");
            if(args.Length==2 && args[1]=="--source-capacity") { SourceCapacity(args[0]); return 0; }
            if(args.Length==2 && args[1]=="--idle-clicks") { SourceIdle(args[0]); return 0; }
            if(args.Length==2 && args[1]=="--prepare-fixture") {
                // In the disposable VM call the application's display provisioner directly so
                // CI can record errors that the end-user command otherwise shows in a modal dialog.
                var provision=Assembly.LoadFile(Path.GetFullPath(args[0])).GetType("DuetDesk.VirtualDisplay",true);
                string cache=(string)provision.GetProperty("Store",Static).GetValue(null,null);
                Directory.CreateDirectory(cache);
                for(int attempt=0;;attempt++) {
                    try {
                        provision.GetMethod("Prepare",Static).Invoke(null,new object[]{cache});
                        break;
                    } catch(TargetInvocationException ex) {
                        Console.Error.WriteLine("Display setup attempt "+(attempt+1)+": "+ex.InnerException);
                        if(attempt==1) throw;
                        Thread.Sleep(1500);
                    }
                }
                Console.WriteLine("DISPLAYS "+String.Join(", ",Screen.AllScreens.Select(x=>x.DeviceName+" "+x.Bounds)));
                return 0;
            }
            if(args.Length<2 || args.Length>3) throw new ArgumentException("Expected host EXE, pass identifier and optional distinct viewer EXE.");
            bool clicks=args.Length==3 && (args[2]=="--click" || args[2]=="--duplex-click");
            bool duplex=args.Length==3 && (args[2]=="--duplex" || args[2]=="--duplex-click");
            Compare(args[0],args.Length==3 && !duplex && !clicks ? args[2] : args[0],args[1],duplex,clicks);
            return 0;
        } catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
