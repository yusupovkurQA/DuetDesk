using System;
using System.Diagnostics;
using System.Drawing;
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

// CI acceptance against the installed EXE. No test hooks in the production process.
internal static class InstalledInputChecks
{
    private const BindingFlags Internal = BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly int Pid = Process.GetCurrentProcess().Id;
    private static readonly Color[] Initial = { Color.Firebrick, Color.RoyalBlue };
    private static readonly Color[] Changed = { Color.LimeGreen, Color.Gold };
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);

    private sealed class Surface : Form
    {
        internal readonly TextBox Edit = new TextBox();
        internal readonly Panel Indicator = new Panel();
        internal readonly Panel Drag = new Panel();
        internal Rectangle Display { get; private set; }
        internal Point Sample;
        internal bool Clicked, Dragging;
        internal Point DragEnded { get; private set; }

        internal Surface(int index, Rectangle display)
        {
            Display = display;
            Text = "DuetDesk CI input " + index;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            // Cover the negotiated screen for a deterministic dirty rectangle even when the
            // taskbar clock or a runner notification changes behind this disposable fixture.
            Bounds = display;
            var panel = new Panel();
            panel.SetBounds((display.Width-340)/2,(display.Height-210)/2,340,210);
            Controls.Add(panel);
            BackColor = Color.White;
            Indicator.SetBounds(18, 18, 95, 74);
            Indicator.BackColor = Initial[index];
            Edit.SetBounds(18, 116, 295, 30);
            Edit.MouseUp += delegate { Clicked = true; Indicator.BackColor = Changed[index]; };
            Drag.SetBounds(160, 18, 120, 74);
            Drag.BackColor = Color.SlateGray;
            Drag.MouseDown += delegate { Dragging = true; Drag.Capture = true; };
            Drag.MouseUp += delegate(object sender, MouseEventArgs e) {
                DragEnded = Drag.PointToScreen(e.Location);
                Dragging = false;
                Drag.Capture = false;
            };
            panel.Controls.AddRange(new Control[] { Indicator, Edit, Drag });
        }
        internal static Point Center(Control control)
        {
            return control.PointToScreen(new Point(control.ClientSize.Width / 2, control.ClientSize.Height / 2));
        }
        internal void InitializeWindow()
        {
            Show();
            Refresh();
            Sample = Center(Indicator);
        }
    }

    private sealed class Capture
    {
        private readonly BinaryReader reader;
        private readonly BinaryWriter writer;
        private readonly bool fast;
        private readonly Point[] samples;
        private readonly Rectangle[] displays;
        private readonly int[] seen = new int[2];
        private readonly int[] frames = new int[2], fullFrames = new int[2], sequences = new int[2];
        private readonly Size[] canvases = new Size[2];
        private readonly string[] last = { "none", "none" };
        private readonly object gate = new object();
        private bool hold;
        private Exception failure;

        internal Capture(SslStream tls, BinaryWriter outbound, Surface[] forms, bool fast)
        {
            reader = new BinaryReader(tls);
            writer = outbound;
            this.fast = fast;
            hold = fast;
            samples = forms.Select(f => f.Sample).ToArray();
            displays = forms.Select(f => f.Display).ToArray();
            int count = reader.ReadInt32();
            if (count != forms.Length) throw new Exception("Expected " + forms.Length + " offered display(s), got " + count);
            foreach (Rectangle r in displays)
                if (reader.ReadInt32() != r.Width || reader.ReadInt32() != r.Height)
                    throw new Exception("Capture geometry differs from current display setup.");
        }
        internal void Read()
        {
            try
            {
                while (true)
                {
                    if (reader.ReadByte() != (fast ? 2 : 1)) throw new IOException("Unexpected video message.");
                    int i = reader.ReadByte();
                    if (i >= displays.Length) throw new IOException("Unknown monitor.");
                    int sequence = 0, width = 0, height = 0;
                    var rect = Rectangle.Empty;
                    if (fast)
                    {
                        sequence = reader.ReadInt32();
                        width = reader.ReadInt32(); height = reader.ReadInt32();
                        rect = new Rectangle(reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32());
                        if (sequence <= sequences[i] || width < 1 || height < 1 || rect.X < 0 || rect.Y < 0 ||
                            rect.Width < 1 || rect.Height < 1 || (long)rect.X + rect.Width > width || (long)rect.Y + rect.Height > height)
                            throw new IOException("Invalid video sequence or rectangle.");
                    }
                    int length = reader.ReadInt32();
                    if (length <= 0 || length > 32*1024*1024) throw new IOException("Invalid JPEG length.");
                    byte[] data = reader.ReadBytes(length);
                    if (data.Length != length) throw new EndOfStreamException();
                    using (var buffer = new MemoryStream(data))
                    using (var image = new Bitmap(buffer))
                    {
                        if (!fast)
                        {
                            width = image.Width; height = image.Height;
                            rect = new Rectangle(0,0,width,height);
                        }
                        if (image.Size != rect.Size) throw new IOException("JPEG size differs from the patch header.");
                        bool full = rect == new Rectangle(0,0,width,height);
                        Rectangle d = displays[i];
                        Point p = new Point((samples[i].X - d.Left)*width/d.Width, (samples[i].Y - d.Top)*height/d.Height);
                        lock (gate) {
                            if (!full && (frames[i] == 0 || canvases[i] != new Size(width,height)))
                                throw new IOException("Patch without a matching base.");
                            canvases[i] = new Size(width,height);
                            frames[i]++;
                            if (full) fullFrames[i]++;
                            sequences[i] = sequence;
                            if (rect.Contains(p))
                            {
                                Color pixel = image.GetPixel(p.X-rect.Left,p.Y-rect.Top);
                                last[i] = pixel.ToString();
                                if (Near(pixel, Initial[i])) seen[i] |= 1;
                                if (Near(pixel, Changed[i])) seen[i] |= 2;
                                if (Near(pixel, Color.Cyan)) seen[i] |= 4;
                                if (Near(pixel, Color.OrangeRed)) seen[i] |= 8;
                            }
                            if (fast && !hold) Control(writer,13,i,sequence);
                        }
                    }
                }
            }
            catch (Exception ex) { lock (gate) failure = ex; }
        }
        internal void AllowOne(int monitor)
        {
            lock(gate) Control(writer,13,monitor,sequences[monitor]);
        }
        internal void AllowFrames()
        {
            lock (gate) {
                for (int i=0;i<displays.Length;i++) Control(writer,13,i,sequences[i]);
                hold=false;
            }
        }
        internal int Count(int i, bool full) { lock (gate) return full ? fullFrames[i] : frames[i]; }
        private static bool Near(Color observed, Color expected)
        {
            return Math.Abs(observed.R - expected.R) < 40 && Math.Abs(observed.G - expected.G) < 40 &&
                   Math.Abs(observed.B - expected.B) < 40;
        }
        internal bool Saw(int i, int mask)
        {
            lock (gate) {
                if (failure != null) throw new IOException("Frame reader stopped.", failure);
                return (seen[i] & mask) == mask;
            }
        }
        internal string LastSamples() { lock (gate) return String.Join(" / ", last); }
    }

    private static object Call(Type type, object target, string name, params object[] args)
    {
        return type.GetMethod(name, Internal | (target == null ? BindingFlags.Static : BindingFlags.Instance)).Invoke(target, args);
    }
    private static bool Ours(IntPtr window)
    {
        int owner;
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out owner) != 0 && owner == Pid;
    }
    private static void Until(Func<bool> condition, string expectation)
    {
        var clock = Stopwatch.StartNew();
        do {
            Application.DoEvents();
            if (condition()) return;
            Thread.Sleep(15);
        } while (clock.ElapsedMilliseconds < 6000);
        throw new TimeoutException(expectation);
    }
    private static void Packet(BinaryWriter writer, byte kind, int index, Point absolute, Surface target, int vk)
    {
        if (!Ours(GetForegroundWindow()) || !Ours(WindowFromPoint(absolute)))
            throw new InvalidOperationException("Input refused outside the test's own windows.");
        if (vk != 0 && (!target.Edit.Focused || GetForegroundWindow() != target.Handle))
            throw new InvalidOperationException("Input refused outside the test's text box.");
        lock (writer) {
            writer.Write(kind); writer.Write(index);
            writer.Write(absolute.X - target.Display.Left); writer.Write(absolute.Y - target.Display.Top);
            writer.Write(vk); writer.Flush();
        }
    }
    private static void Control(BinaryWriter writer, byte kind, int index, int detail)
    {
        lock (writer) {
            writer.Write(kind); writer.Write(index); writer.Write(0); writer.Write(0); writer.Write(detail); writer.Flush();
        }
    }
    private static void Pump(int milliseconds)
    {
        var clock=Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(10); } while(clock.ElapsedMilliseconds<milliseconds);
    }
    private static void CheckFlow(Capture capture, BinaryWriter writer, Surface[] forms)
    {
        foreach (var form in forms) { form.Indicator.BackColor = Color.Cyan; form.Refresh(); }
        Pump(420);
        for (int i=0;i<forms.Length;i++)
            if (capture.Count(i,false)!=1 || capture.Count(i,true)!=1 || capture.Saw(i,4))
                throw new IOException("Host exceeded one unacknowledged frame per display.");
        if(forms.Length==2){
            capture.AllowOne(1);
            Until(()=>capture.Saw(1,4),"Slow primary viewer prevented the second display from updating.");
            if(capture.Count(0,false)!=1)throw new IOException("Returning secondary credit released the primary display.");
        }
        capture.AllowFrames();
        Until(()=>Enumerable.Range(0,forms.Length).All(i=>capture.Saw(i,4)), "No fresh data after returning credit.");
        for(int i=0;i<forms.Length;i++)
            if(capture.Count(i,false)==capture.Count(i,true)) throw new IOException("Small screen change never produced a JPEG rectangle.");
        Control(writer,14,0,0);
        Pump(350); // Allow a packet already in transit when the peer received pause.
        int[] counts = Enumerable.Range(0,forms.Length).Select(i=>capture.Count(i,false)).ToArray();
        int[] full = Enumerable.Range(0,forms.Length).Select(i=>capture.Count(i,true)).ToArray();
        foreach(var form in forms){ form.Indicator.BackColor = Color.OrangeRed; form.Refresh(); }
        Pump(450);
        for(int i=0;i<forms.Length;i++)
            if(capture.Count(i,false)!=counts[i] || capture.Saw(i,8)) throw new IOException("Host sent changes while paused.");
        Control(writer,15,0,0);
        Until(()=>Enumerable.Range(0,forms.Length).All(i=>capture.Saw(i,8) && capture.Count(i,true)>full[i]),
            "Resume did not refresh the base on every monitor.");
        // Drive the test control faster than capture. A 16 ms period permits at most
        // 63 packets/second plus an update crossing either measurement boundary.
        for(int i=0;i<forms.Length;i++)counts[i]=capture.Count(i,false);
        var burst=Stopwatch.StartNew();
        long nextChange=0;
        int change=0;
        do {
            if(burst.ElapsedMilliseconds>=nextChange){
                int shade=(change*73)%256;
                var color=Color.FromArgb(shade,shade,shade);
                foreach(var form in forms){form.Indicator.BackColor=color;form.Indicator.Refresh();}
                change++;
                nextChange=burst.ElapsedMilliseconds+3;
            }
            Application.DoEvents(); Thread.Yield();
        }while(burst.ElapsedMilliseconds<800);
        for(int i=0;i<forms.Length;i++){
            int updates=capture.Count(i,false)-counts[i];
            if(updates<2 || updates>burst.ElapsedMilliseconds/16+2)
                throw new IOException("Out-of-range live display update count: "+updates+" in "+burst.ElapsedMilliseconds+" ms.");
        }
        Console.WriteLine("FLOW PASS: independent per-display credit, JPEG patches, pause, full refresh and bounded active capture rate");
    }
    private static int TemporaryPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }
    private static void RunInstalled(string path, Surface[] forms, int requested, bool legacy, bool fast)
    {
        var assembly = Assembly.LoadFrom(path);
        var wire = assembly.GetType("DuetDesk.Wire", true);
        var hostType = assembly.GetType("DuetDesk.HostEngine", true);
        Action<string> log = delegate(string s) { Console.WriteLine("HOST " + s); };
        using (var host = (IDisposable)Activator.CreateInstance(hostType, Internal | BindingFlags.Instance, null,
                                                                  new object[] { log }, null))
        using (var cert = (X509Certificate2)Call(wire, null, "NewCertificate"))
        using (var tcp = new TcpClient(AddressFamily.InterNetwork))
        {
            int port = TemporaryPort();
            string code = (string)Call(wire, null, "NewCode");
            string pin = (string)Call(wire, null, "Fingerprint", cert);
            Func<string, bool> approve = delegate(string peer) { return peer == "127.0.0.1"; };
            Call(hostType, host, "Start", IPAddress.Loopback, port, cert, code, approve);
            tcp.Connect(IPAddress.Loopback, port);
            tcp.ReceiveTimeout = 8000;
            tcp.SendTimeout = 4000;
            tcp.NoDelay = true;
            using (var tls = (SslStream)Call(wire, null, "ClientAuthenticate", tcp, "127.0.0.1", pin))
            {
                Call(wire, null, "WriteText", tls, legacy ? "DUET1" : fast ? "DUET3" : "DUET2");
                Call(wire, null, "WriteText", tls, code);
                if (!legacy) Call(wire, null, "WriteText", tls, requested.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if ((string)Call(wire, null, "ReadText", tls, 32) != "OK") throw new Exception("Connection refused.");
                var writer = new BinaryWriter(tls);
                var capture = new Capture(tls, writer, forms, fast);
                var consumer = new Thread(capture.Read) { IsBackground = true };
                consumer.Start();
                try
                {

                    Until(delegate { return Enumerable.Range(0, forms.Length).All(i => capture.Saw(i, 1)); }, "Initial JPEG colors for all negotiated monitors.");
                    if (fast) CheckFlow(capture, writer, forms);
                    for (int i = 0; i < forms.Length; i++)
                    {
                        var form = forms[i];
                        var target = Surface.Center(form.Edit);
                        Packet(writer, 2, i, target, form, 0);
                        Packet(writer, 3, i, target, form, 0);
                        Until(delegate { return form.Clicked && form.Edit.Focused; }, "Mouse click on control on monitor " + i);
                        Packet(writer, 9, i, target, form, 0x58);
                        Packet(writer, 10, i, target, form, 0x58);
                        Until(delegate { return String.Equals(form.Edit.Text, "x", StringComparison.OrdinalIgnoreCase); },
                              "Real keyboard text in textbox on monitor " + i);
                        Until(delegate { return capture.Saw(i, 2); }, "Painted result returned via TLS for monitor " + i);
                        Console.WriteLine("INPUT PASS: click, keyboard text, updated JPEG on monitor " + i);
                    }
                    int last = forms.Length-1;
                    var start = Surface.Center(forms[0].Drag);
                    // A standalone screen should support dragging inside the same window.
                    var end = last == 0 ? new Point(start.X + 32, start.Y + 12) : Surface.Center(forms[last].Drag);
                    Packet(writer, 2, 0, start, forms[0], 0);
                    Until(delegate { return forms[0].Dragging; }, "Capture drag at first monitor.");
                    Packet(writer, 1, last, end, forms[last], 0);
                    Until(delegate { return Math.Abs(Cursor.Position.X - end.X) <= 2 && Math.Abs(Cursor.Position.Y - end.Y) <= 2; },
                          "Move held pointer to its destination.");
                    Packet(writer, 3, last, end, forms[last], 0);
                    Until(delegate { return !forms[0].Dragging && Math.Abs(forms[0].DragEnded.X - end.X) <= 2 &&
                                            Math.Abs(forms[0].DragEnded.Y - end.Y) <= 2; },
                          "Deliver cross-monitor release to the captured test control.");
                    Console.WriteLine(last == 0 ? "INPUT PASS: captured mouse drag within one screen" : "INPUT PASS: captured mouse drag crossed the real display boundary");
                }
                catch { Console.Error.WriteLine("Last monitor colors: " + capture.LastSamples()); throw; }
                finally { tcp.Close(); consumer.Join(2000); }
            }
        }
    }
    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Length==2 && args[0]=="--viewer-only"){
            try{
                string file=Path.GetFullPath(args[1]);
                bool modern=new Version(FileVersionInfo.GetVersionInfo(file).FileVersion)>=new Version(1,2);
                InstalledViewerChecks.PrivateDesktop(delegate{
                    var displays=Screen.AllScreens.OrderByDescending(s=>s.Primary).ThenBy(s=>s.Bounds.Left).ThenBy(s=>s.Bounds.Top).ToArray();
                    InstalledViewerChecks.CheckSessions(file,displays,modern);
                    if(displays.Length>1)InstalledViewerChecks.CheckSessions(file,displays.Take(1).ToArray(),modern,true);
                });
                return 0;
            }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Process.GetCurrentProcess().SessionId == 0 || !Environment.UserInteractive)
        {
            Console.Error.WriteLine("Refusing input test outside a disposable interactive GitHub-hosted Windows runner.");
            return 2;
        }
        try
        {
            int physical;
            if (args.Length != 2 || !File.Exists(args[0]) || !int.TryParse(args[1],out physical) || physical < 1 || physical > 2)
                throw new ArgumentException("Expected path to installed DuetDesk.exe and expected OS screen count (1 or 2).");
            string path=Path.GetFullPath(args[0]);
            var version = new Version(FileVersionInfo.GetVersionInfo(path).FileVersion);
            bool legacy = version < new Version(1,1), fast = version >= new Version(1,2);
            using (var watchdog = new System.Threading.Timer(delegate { Console.Error.WriteLine("UI test deadline exceeded."); Environment.Exit(3); }, null, 90000, Timeout.Infinite))
            {
                Screen[] screens = Screen.AllScreens.OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToArray();
                if (screens.Length != physical || (physical == 2 && screens[0].Bounds.IntersectsWith(screens[1].Bounds)))
                    throw new Exception("OS display topology does not match expected independent display count " + physical);
                if (!legacy)
                {
                    if (physical == 1) InstalledViewerChecks.CheckSingleHostButton(path);
                    InstalledViewerChecks.CheckSessions(path, screens, fast);
                }
                // A 1.1 viewer can still use the installed 1.2 host.
                foreach(bool useFast in fast ? new[]{true,false} : new[]{false})
                foreach(int requested in legacy ? new[]{2} : fast && !useFast ? new[]{1} : new[]{1,2}) {
                    if (legacy && physical != 2) throw new Exception("Legacy input test expects two monitors.");
                    int count=Math.Min(requested,physical);
                    using (var first = new Surface(0,screens[0].Bounds))
                    using (var second = count == 2 ? new Surface(1,screens[1].Bounds) : null)
                    {
                        var offered = second == null ? new[]{first} : new[]{first,second};
                        foreach (var form in offered) form.InitializeWindow();
                        first.Activate();
                        SetForegroundWindow(first.Handle);
                        Until(delegate { return Ours(GetForegroundWindow()); }, "Own test form never acquired foreground.");
                        RunInstalled(path,offered,requested,legacy,useFast);
                        Console.WriteLine("HOST MODE PASS: OS="+physical+" requested="+requested+" negotiated="+count+" protocol="+(legacy?"DUET1":useFast?"DUET3":"DUET2")+" JPEG, click, typing and drag");
                    }
                }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
