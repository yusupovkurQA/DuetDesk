using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;

// Exercises the installed EXE over TLS. Viewer windows and all simulated input are confined
// to an unselected Windows desktop. Live host capture runs only on the disposable CI machine.
internal static class AdaptiveDisplayChecks
{
    const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    const int ViewportHint = 0x44530103;
    static readonly Color[] Marks = { Color.Red, Color.Lime, Color.Blue, Color.Yellow };

    static object Call(Type type, object target, string name, params object[] args)
    { return type.InvokeMember(name, Methods | BindingFlags.InvokeMethod, null, target, args); }
    static void Check(bool success, string message) { if (!success) throw new Exception(message); }
    static void Wait(Func<bool> ready, string message)
    {
        var clock=Stopwatch.StartNew();
        while(clock.ElapsedMilliseconds<8000) {
            Application.DoEvents();
            if(ready()) return;
            Thread.Sleep(8);
        }
        throw new TimeoutException(message);
    }

    // Independent integer aspect oracle, allowing either direction for half-pixel rounding.
    static Rectangle Fit(Size source, Size target)
    {
        int w=target.Width, h=target.Height;
        if((long)source.Width*h > (long)source.Height*w)
            h=Math.Max(1,(int)(((long)source.Height*w+source.Width/2)/source.Width));
        else
            w=Math.Max(1,(int)(((long)source.Width*h+source.Height/2)/source.Height));
        return new Rectangle((target.Width-w)/2,(target.Height-h)/2,w,h);
    }

    static byte[] Pattern(Size size)
    {
        using(var b=new Bitmap(size.Width,size.Height))
        using(var g=Graphics.FromImage(b))
        using(var data=new MemoryStream()) {
            g.Clear(Color.White);
            int w=size.Width/5, h=size.Height/5;
            for(int i=0;i<4;i++)using(var brush=new SolidBrush(Marks[i]))
                g.FillRectangle(brush,i%2==0?0:size.Width-w,i<2?0:size.Height-h,w,h);
            int d=Math.Min(size.Width,size.Height)/3;
            g.FillEllipse(Brushes.Black,(size.Width-d)/2,(size.Height-d)/2,d,d);
            b.Save(data,ImageFormat.Jpeg);
            return data.ToArray();
        }
    }

    static void Keyframe(BinaryWriter writer, int index, Size size, int sequence = 1)
    {
        byte[] jpeg=Pattern(size);
        writer.Write((byte)2); writer.Write((byte)index); writer.Write(sequence);
        writer.Write(size.Width); writer.Write(size.Height);
        writer.Write(0); writer.Write(0); writer.Write(size.Width); writer.Write(size.Height);
        writer.Write(jpeg.Length); writer.Write(jpeg); writer.Flush();
    }

    static bool Near(Color pixel, Color target)
    { return Math.Abs(pixel.R-target.R)+Math.Abs(pixel.G-target.G)+Math.Abs(pixel.B-target.B)<64; }

    [DllImport("user32.dll",ExactSpelling=true)]
    static extern IntPtr SendMessageW(IntPtr window,int message,IntPtr wp,IntPtr lp);
    static void CheckDpiChange(Form window,Rectangle monitor,int dpi)
    {
        var proposed=Marshal.AllocHGlobal(16);
        try {
            // Windows suggests new window bounds in WM_DPICHANGED. A full-screen viewer
            // should keep its physical output rectangle, including a monitor left of primary.
            Marshal.Copy(new[]{monitor.Left+16,monitor.Top+24,monitor.Right+115,monitor.Bottom+87},0,proposed,4);
            SendMessageW(window.Handle,0x02E0,new IntPtr(dpi|(dpi<<16)),proposed);
            Application.DoEvents();
            Check(window.Bounds==monitor && window.ClientSize==monitor.Size,"DPI transition changed physical monitor bounds");
        } finally { Marshal.FreeHGlobal(proposed); }
    }

    static void Pixels(Form window, Rectangle image)
    {
        using(var b=new Bitmap(window.ClientSize.Width,window.ClientSize.Height)) {
            var client=new Rectangle(Point.Empty,window.ClientSize);
            window.DrawToBitmap(b,client);
            for(int i=0;i<4;i++) {
                var p=new Point(i%2==0?image.Left+2:image.Right-3,i<2?image.Top+2:image.Bottom-3);
                Check(Near(b.GetPixel(p.X,p.Y),Marks[i]),"Cropped, flipped or misplaced source corner "+i+" at "+p);
            }
            int cx=image.Left+image.Width/2, cy=image.Top+image.Height/2;
            int w=0,h=0;
            for(int x=image.Left;x<image.Right;x++)if(Near(b.GetPixel(x,cy),Color.Black))w++;
            for(int y=image.Top;y<image.Bottom;y++)if(Near(b.GetPixel(cx,y),Color.Black))h++;
            Check(w>8 && Math.Abs(w-h)<=3,"Center test circle became an ellipse: "+w+" by "+h);
            foreach(var p in new[]{new Point(image.Left-2,cy),new Point(image.Right+1,cy),
                                   new Point(cx,image.Top-2),new Point(cx,image.Bottom+1)})
                if(client.Contains(p))Check(Near(b.GetPixel(p.X,p.Y),Color.Black),"Picture spills outside fitted bounds at "+p);
        }
    }

    sealed class InputLog
    {
        readonly List<int[]> events=new List<int[]>();
        internal volatile Exception Error;
        internal void Add(BinaryReader reader)
        {
            var p=new[]{(int)reader.ReadByte(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32()};
            lock(events) events.Add(p);
        }
        internal bool Has(int k,int i,int x,int y,int d)
        {
            if(Error!=null)throw new IOException("Fixture peer failed",Error);
            lock(events)return events.Any(p=>p[0]==k && p[1]==i && p[2]==x && p[3]==y && p[4]==d);
        }
        internal int WheelCount() {lock(events)return events.Count(p=>p[0]==8);}
    }

    static void TestWindows(Rectangle[] local, Size[] native, InputLog log, bool hints)
    {
        for(int i=0;i<local.Length;i++) {
            var window=Application.OpenForms.Cast<Form>().Single(f=>f.GetType().Name=="MonitorWindow" && f.Bounds==local[i]);
            if(hints) {
                Wait(()=>log.Has(12,i,local[i].Width,local[i].Height,ViewportHint),"Missing physical viewport hint "+i+" "+local[i]);
                CheckDpiChange(window,local[i],i==0?144:192);
            }
            // Dismiss the transient switch hint so it does not cover the test image or its borders.
            Call(window.GetType(),window,"SetHint",false);
            var image=Fit(native[i],local[i].Size);
            Pixels(window,image);
            int before=log.WheelCount();
            Action<int,int> wheel=(x,y)=>Call(window.GetType(),window,"OnMouseWheel",new MouseEventArgs(MouseButtons.None,0,x,y,120));
            if(image.Left>1)wheel(image.Left-2,image.Top+image.Height/2);
            if(image.Top>1)wheel(image.Left+image.Width/2,image.Top-2);
            for(int c=0;c<4;c++)
                wheel(c%2==0?image.Left:image.Right-1,c<2?image.Top:image.Bottom-1);
            int centerX=image.Left+(image.Width-1)/2, centerY=image.Top+(image.Height-1)/2;
            wheel(centerX,centerY);
            int remoteX=(int)Math.Round((double)(centerX-image.Left)*(native[i].Width-1)/(image.Width-1));
            int remoteY=(int)Math.Round((double)(centerY-image.Top)*(native[i].Height-1)/(image.Height-1));
            Wait(()=>log.Has(8,i,remoteX,remoteY,120) && log.WheelCount()>=before+5,"Missing wheel event in the image center");
            Check(log.WheelCount()==before+5,"Wheel on letterbox incorrectly forwarded");
            for(int c=0;c<4;c++)
                Check(log.Has(8,i,c%2==0?0:native[i].Width-1,c<2?0:native[i].Height-1,120),"Incorrect native corner "+c);
            Console.WriteLine("ADAPTIVE VIEWER PASS source={0}x{1} local={2} image={3} four corners, circle, bars and wheel",native[i].Width,native[i].Height,local[i],image);
        }
    }

    static void Viewer(Assembly app,bool marked)
    {
        Type wire=app.GetType("DuetDesk.Wire",true), type=app.GetType("DuetDesk.ViewerSession",true);
        bool hints=app.GetName().Version>=new Version(1,5);
        // The sizes fit a single 1024x768 VM. Physical layouts and rotations come through
        // the same per-monitor enumeration seam as the interactive dual-display smoke test.
        var local=new[]{new Rectangle(4,4,511,309),new Rectangle(520,5,297,511)};
        var native=new[]{new Size(3840,2160),new Size(1080,1920)};
        var video=new[]{new Size(1920,1080),new Size(540,960)};
        Func<Rectangle[]> bounds=()=>local;
        var log=new InputLog();
        string info="";
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using(var cert=(X509Certificate2)Call(wire,null,marked?"NewHostCertificate":"NewCertificate"))
        using(var session=(IDisposable)Activator.CreateInstance(type,Methods,null,new object[]{new Action<string>(s=>info=s),bounds},null)) {
            int port=((IPEndPoint)listener.LocalEndpoint).Port;
            var peer=new Thread(delegate() {
                try {
                    using(var tcp=listener.AcceptTcpClient())
                    using(var tls=(SslStream)Call(wire,null,"ServerAuthenticate",tcp,cert)) {
                        tcp.NoDelay=true;
                        foreach(string expected in new[]{marked?"DUET4":"DUET3","632911","2"})
                            Check((string)Call(wire,null,"ReadText",tls,32)==expected,"Unexpected handshake");
                        if(marked) {
                            var request=new BinaryReader(tls);
                            foreach(var monitor in local)
                                Check(request.ReadInt32()==monitor.Width && request.ReadInt32()==monitor.Height,"Initial DUET4 viewport wrong or out of order");
                        }
                        Call(wire,null,"WriteText",tls,"OK");
                        var writer=new BinaryWriter(tls);
                        writer.Write(2);
                        foreach(var size in native){writer.Write(size.Width);writer.Write(size.Height);}
                        for(int i=0;i<2;i++)Keyframe(writer,i,video[i]);
                        var reader=new BinaryReader(tls);
                        while(true)log.Add(reader);
                    }
                } catch(EndOfStreamException) { }
                catch(Exception e) { log.Error=e; }
            }){IsBackground=true};
            peer.Start();
            try {
                Call(type,session,"Start","127.0.0.1",port,"632911",(string)Call(wire,null,"Fingerprint",cert),2);
                Wait(()=>log.Has(13,0,0,0,1)&&log.Has(13,1,0,0,1),"Missing displayed frame. "+info);
                TestWindows(local,native,log,hints);
                local=new[]{new Rectangle(12,10,767,251),new Rectangle(-210,20,209,409)};
                Call(type,session,"OnDisplaySettingsChanged",null,EventArgs.Empty);
                Wait(()=>local.All(r=>Application.OpenForms.Cast<Form>().Any(f=>f.GetType().Name=="MonitorWindow" && f.Bounds==r)),"Viewer did not follow rotated and resized destinations");
                TestWindows(local,native,log,hints);
            } finally { Call(type,session,"Stop");listener.Stop();peer.Join(3000); }
        }
    }

    static int Main(string[] args)
    {
        try {
            var app=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            InstalledViewerChecks.PrivateDesktop(()=>Viewer(app,false));
            if(app.GetName().Version>=new Version(1,5))InstalledViewerChecks.PrivateDesktop(()=>Viewer(app,true));
            if(app.GetName().Version>=new Version(1,9))InstalledViewerChecks.PrivateDesktop(()=>ShareWindow(app));
            if(app.GetName().Version>=new Version(1,9) && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted")
                InstalledViewerChecks.PrivateDesktop(()=>ClipboardRoundTrip(app));
            if(args.Length>1) {
                if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
                   Environment.GetEnvironmentVariable("RUNNER_OS")!="Windows") throw new Exception("Host capture needs a disposable Windows runner");
                int screens=Int32.Parse(args[1]);
                Host(app,screens);
                if(screens==2)VirtualMode(app);
            }
            return 0;
        } catch(Exception e) { Console.Error.WriteLine(e);return 1; }
    }

    static void ClipboardRoundTrip(Assembly app)
    {
        var type = app.GetType("DuetDesk.ClipboardImages",true);
        using(var original=new Bitmap(85,57))
        using(var paint=Graphics.FromImage(original)) {
            paint.Clear(Color.DarkMagenta);
            paint.FillRectangle(Brushes.Cyan,35,5,40,40);
            Clipboard.SetImage(original);
            byte[] png=(byte[])Call(type,null,"ReadLocal");
            Check(png!=null && png.Length>33,"Windows bitmap was not read as PNG");
            Clipboard.Clear();
            string status=(string)Call(type,null,"WriteLocal",png);
            using(var pasted=Clipboard.GetImage() as Bitmap)
                Check(pasted!=null && pasted.Size==original.Size && pasted.GetPixel(2,2)==Color.FromArgb(Color.DarkMagenta.ToArgb()) &&
                    pasted.GetPixel(40,20)==Color.FromArgb(Color.Cyan.ToArgb()),"The Windows clipboard did not retain the pasted bitmap. "+status);
            Clipboard.Clear();
            Console.WriteLine("CLIPBOARD PASS: Windows bitmap copied, encoded, persisted and pasted with both colors intact");
        }
    }

    static void ShareWindow(Assembly app)
    {
        Type wire=app.GetType("DuetDesk.Wire",true), type=app.GetType("DuetDesk.ViewerSession",true);
        var local = new[] { Screen.PrimaryScreen.Bounds, new Rectangle(7680,0,3840,2160) };
        var log = new InputLog();
        string info = "";
        var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using(var sendNext = new ManualResetEvent(false))
        using(var cert=(X509Certificate2)Call(wire,null,"NewHostCertificate"))
        using(var session=(IDisposable)Activator.CreateInstance(type,Methods,null,
            new object[]{new Action<string>(s=>info=s),new Func<Rectangle[]>(()=>local)},null)) {
            type.GetProperty("ShareWindow",Methods).SetValue(session,true,null);
            type.GetProperty("ResolutionLimit",Methods).SetValue(session,new Size(640,480),null);
            int port=((IPEndPoint)listener.LocalEndpoint).Port;
            var peer=new Thread(delegate() {
                try {
                    using(var tcp=listener.AcceptTcpClient())
                    using(var tls=(SslStream)Call(wire,null,"ServerAuthenticate",tcp,cert)) {
                        foreach(string expected in new[]{"DUET4","632911","1"})
                            Check((string)Call(wire,null,"ReadText",tls,32)==expected,"Unexpected share handshake");
                        var reader=new BinaryReader(tls);
                        int w=reader.ReadInt32(),h=reader.ReadInt32();
                        Check(w<=640 && h<=480,"Sharing preset was ignored");
                        Call(wire,null,"WriteText",tls,"OK");
                        var writer=new BinaryWriter(tls);
                        writer.Write(1); writer.Write(w); writer.Write(h);
                        Keyframe(writer,0,new Size(w,h));
                        Check(sendNext.WaitOne(8000),"Missing PC switch");
                        Keyframe(writer,0,new Size(w,h),2);
                        while(true) log.Add(reader);
                    }
                } catch(EndOfStreamException) { }
                catch(Exception e) { log.Error=e; }
            }){IsBackground=true};
            peer.Start();
            try {
                Call(type,session,"Start","127.0.0.1",port,"632911",(string)Call(wire,null,"Fingerprint",cert),2);
                Wait(()=>Application.OpenForms.Cast<Form>().Any(f=>f.GetType().Name=="MonitorWindow"),"Share window did not appear. "+info);
                var window=Application.OpenForms.Cast<Form>().Single(f=>f.GetType().Name=="MonitorWindow");
                var handle=window.Handle;
                Check(window.ShowInTaskbar && window.FormBorderStyle==FormBorderStyle.Sizable,"Share window is not a normal window");
                Call(type,session,"Toggle");
                sendNext.Set();
                Wait(()=>log.Has(13,0,0,0,2),"The second frame did not reach the share window while PC input was active. "+info);
                Check(window.Visible && window.Handle==handle && !log.Has(14,0,0,0,0),"Switching to the PC interrupted the shared window");
                Console.WriteLine("SHARE WINDOW PASS: one bounded desktop, same visible window and fresh video after switching input to the PC");
            } finally { sendNext.Set();Call(type,session,"Stop");listener.Stop();peer.Join(3000); }
        }
    }

    static void Host(Assembly app,int screens)
    {
        // A real host is measured in the disposable session. It receives no mouse or keyboard commands.
        var wire=app.GetType("DuetDesk.Wire",true);
        var type=app.GetType("DuetDesk.HostEngine",true);
        var portProbe=new TcpListener(IPAddress.Loopback,0);
        portProbe.Start();
        int port=((IPEndPoint)portProbe.LocalEndpoint).Port;portProbe.Stop();
        using(var server=(IDisposable)Activator.CreateInstance(type,Methods,null,new object[]{new Action<string>(Console.WriteLine)},null))
        using(var cert=(X509Certificate2)Call(wire,null,"NewCertificate"))
        using(var tcp=new TcpClient(AddressFamily.InterNetwork)) {
            Call(type,server,"Start",IPAddress.Loopback,port,cert,"632911",new Func<string,bool>(s=>s=="127.0.0.1"));
            tcp.Connect(IPAddress.Loopback,port);tcp.NoDelay=true;tcp.ReceiveTimeout=8000;
            using(var tls=(SslStream)Call(wire,null,"ClientAuthenticate",tcp,"127.0.0.1",(string)Call(wire,null,"Fingerprint",cert))) {
                foreach(string value in new[]{"DUET3","632911",screens.ToString()})Call(wire,null,"WriteText",tls,value);
                Check((string)Call(wire,null,"ReadText",tls,32)=="OK","Host refused the fixture");
                var reader=new BinaryReader(tls);
                var writer=new BinaryWriter(tls);
                Check(reader.ReadInt32()==screens,"Unexpected number of offered screens");
                var source=Enumerable.Range(0,screens).Select(i=>new Size(reader.ReadInt32(),reader.ReadInt32())).ToArray();
                var lastSeq=new int[screens];
                for(int pass=0;pass<3;pass++) {
                    Size[] targets=pass==0?source.Select(s=>new Size(1920,1200)).ToArray():
                        pass==1?new[]{new Size(301,211),new Size(211,379)}:new[]{new Size(381,220),new Size(409,283)};
                    var expected=new Size[screens];
                    for(int i=0;i<screens;i++) {
                        Size capped=new Size(Math.Min(source[i].Width,targets[i].Width),Math.Min(source[i].Height,targets[i].Height));
                        expected[i]=Fit(source[i],capped).Size;
                        if(pass>0)Packet(writer,12,i,targets[i].Width,targets[i].Height,ViewportHint);
                        if(lastSeq[i]!=0)Packet(writer,13,i,0,0,lastSeq[i]);
                    }
                    var seen=new bool[screens];
                    while(!seen.All(value=>value)) {
                        int kind=reader.ReadByte(),i=reader.ReadByte(),seq=reader.ReadInt32();
                        int w=reader.ReadInt32(),h=reader.ReadInt32();
                        Check(kind==2 && i<screens && seq>lastSeq[i],"Unexpected frame from DUET3 host");
                        int x=reader.ReadInt32(),y=reader.ReadInt32(),pw=reader.ReadInt32(),ph=reader.ReadInt32(),bytes=reader.ReadInt32();
                        var payload=reader.ReadBytes(bytes);
                        using(var data=new MemoryStream(payload))using(var jpeg=Image.FromStream(data))
                            Check(jpeg.RawFormat.Guid==ImageFormat.Jpeg.Guid && jpeg.Width==pw && jpeg.Height==ph,"Frame JPEG size disagrees with wire");
                        lastSeq[i]=seq;
                        if(Math.Abs(w-expected[i].Width)<=1 && Math.Abs(h-expected[i].Height)<=1) {
                            Check(x==0 && y==0 && pw==w && ph==h,"Resize did not send a complete picture");
                            seen[i]=true;
                            Console.WriteLine("ADAPTIVE HOST PASS pass={0} monitor={1} native={2} requested={3} canvas={4}x{5}",pass,i,source[i],targets[i],w,h);
                        }
                        else Packet(writer,13,i,0,0,seq);
                    }
                }
            }
        }
    }

    static void Packet(BinaryWriter writer,byte kind,int index,int x,int y,int detail)
    { writer.Write(kind);writer.Write(index);writer.Write(x);writer.Write(y);writer.Write(detail);writer.Flush(); }

    // EnumDisplaySettingsW accepts the fixed 220-byte Unicode display DEVMODE.
    // Observe independently through Windows; never use the application's mode-setting helpers.
    [StructLayout(LayoutKind.Explicit,Size=220)]
    struct Mode {
        [FieldOffset(68)]public ushort Bytes;
        [FieldOffset(76)]public int X;
        [FieldOffset(80)]public int Y;
        [FieldOffset(84)]public int Orientation;
        [FieldOffset(168)]public int Bits;
        [FieldOffset(172)]public int Width;
        [FieldOffset(176)]public int Height;
        [FieldOffset(184)]public int Frequency;
        public Size Size { get {return new Size(Width,Height);} }
        public bool Same(Mode other) {return Size==other.Size && X==other.X && Y==other.Y && Orientation==other.Orientation && Bits==other.Bits && Frequency==other.Frequency;}
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool EnumDisplaySettingsW(string device,int index,ref Mode mode);
    static Mode CurrentMode(string name)
    {
        var m=new Mode{Bytes=220};
        Check(EnumDisplaySettingsW(name,-1,ref m),"Cannot query current display mode "+name);
        return m;
    }

    static void VirtualMode(Assembly app)
    {
        // InstallSmoke verified exactly one untouched physical screen and then created precisely one owned virtual screen.
        var screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ToArray();
        Check(screens.Length==2,"Virtual-mode test needs the two-screen fixture");
        string physical=screens[0].DeviceName, remote=screens[1].DeviceName;
        Mode physicalMode=CurrentMode(physical), previous=CurrentMode(remote);
        var options=new List<Size>();
        for(int i=0;;i++) {
            var mode=new Mode{Bytes=220};
            if(!EnumDisplaySettingsW(remote,i,ref mode))break;
            if(mode.Width>=800 && mode.Height>=600 && mode.Width>mode.Height && (long)mode.Width*mode.Height<=8847360 &&
                mode.Size!=previous.Size &&
                mode.Orientation==previous.Orientation && mode.Bits==previous.Bits && mode.Frequency==previous.Frequency)
                options.Add(mode.Size);
        }
        Check(options.Count>0,"Virtual display offers no alternative mode for testing");
        Size desired=options.OrderBy(s=>Math.Abs(s.Width-2560)+Math.Abs(s.Height-1440)).First();
        var type=app.GetType("DuetDesk.HostEngine",true);
        var wire=app.GetType("DuetDesk.Wire",true);
        var portProbe=new TcpListener(IPAddress.Loopback,0);
        portProbe.Start();
        int port=((IPEndPoint)portProbe.LocalEndpoint).Port;portProbe.Stop();
        using(var server=(IDisposable)Activator.CreateInstance(type,Methods,null,new object[]{new Action<string>(Console.WriteLine)},null))
        using(var cert=(X509Certificate2)Call(wire,null,"NewHostCertificate")) {
            Call(type,server,"Start",IPAddress.Loopback,port,cert,"632911",new Func<string,bool>(s=>s=="127.0.0.1"));
            using(var tcp=new TcpClient(AddressFamily.InterNetwork)) {
                tcp.Connect(IPAddress.Loopback,port);tcp.NoDelay=true;tcp.ReceiveTimeout=10000;
                using(var tls=(SslStream)Call(wire,null,"ClientAuthenticate",tcp,"127.0.0.1",(string)Call(wire,null,"Fingerprint",cert))) {
                    foreach(string value in new[]{"DUET4","632911","2"})Call(wire,null,"WriteText",tls,value);
                    var writer=new BinaryWriter(tls);
                    // This format is intentionally written without Wire.WriteViewports to test actual wire compatibility.
                    writer.Write(431);writer.Write(301);
                    writer.Write(desired.Width);writer.Write(desired.Height);writer.Flush();
                    Check((string)Call(wire,null,"ReadText",tls,32)=="OK","DUET4 mode negotiation denied");
                    var reader=new BinaryReader(tls);
                    Check(reader.ReadInt32()==2,"Expected both native desktops");
                    var header1=new Size(reader.ReadInt32(),reader.ReadInt32());
                    var header2=new Size(reader.ReadInt32(),reader.ReadInt32());
                    Check(header1==physicalMode.Size && CurrentMode(physical).Same(physicalMode),"Physical display was resized");
                    Check(header2==desired && CurrentMode(remote).Size==desired,
                        "Virtual display did not switch: wanted "+desired+", header "+header2+", Windows "+CurrentMode(remote).Size+", previous "+previous.Size);
                    var seen=new bool[2];
                    for(int n=0;n<2;n++) {
                        int kind=reader.ReadByte(),index=reader.ReadByte(),seq=reader.ReadInt32();
                        int w=reader.ReadInt32(),h=reader.ReadInt32();
                        int x=reader.ReadInt32(),y=reader.ReadInt32(),pw=reader.ReadInt32(),ph=reader.ReadInt32();
                        int length=reader.ReadInt32();
                        Check(kind==2 && index<2 && !seen[index] && seq>0 && x==0 && y==0 && pw==w && ph==h && length>0,
                            "Missing complete DUET4 initial frame");
                        using(var data=new MemoryStream(reader.ReadBytes(length)))using(var image=Image.FromStream(data))
                            Check(image.RawFormat.Guid==ImageFormat.Jpeg.Guid && image.Width==w && image.Height==h,"JPEG dimensions disagree with DUET4 keyframe");
                        seen[index]=true;
                        if(index==1)Check(new Size(w,h)==desired,"Virtual display first canvas must use the full supported display mode");
                        Console.WriteLine("ADAPTIVE INITIAL FRAME PASS id={0} w={1} h={2}",index,w,h);
                    }
                }
            }
            Wait(()=>CurrentMode(remote).Same(previous),"Virtual desktop geometry not restored on peer disconnect");
            Check(CurrentMode(physical).Same(physicalMode),"Physical display changed on restore");
        }
        Console.WriteLine("ADAPTIVE OS MODE PASS physical={0} unchanged; owned virtual {1} -> {2} -> {1}; restored automatically on disconnect",physicalMode.Size,previous.Size,desired);
    }
}
