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
            Bounds = new Rectangle(display.Left + (display.Width - 340) / 2,
                                   display.Top + (display.Height - 210) / 2, 340, 210);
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
            Controls.AddRange(new Control[] { Indicator, Edit, Drag });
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
        private readonly Point[] samples;
        private readonly Rectangle[] displays;
        private readonly int[] seen = new int[2];
        private readonly string[] last = { "none", "none" };
        private readonly object gate = new object();
        private Exception failure;
        internal Capture(SslStream tls, Surface[] forms)
        {
            reader = new BinaryReader(tls);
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
                    if (reader.ReadByte() != 1) throw new IOException("Unexpected frame.");
                    int i = reader.ReadByte(), length = reader.ReadInt32();
                    if (i >= displays.Length || length <= 0 || length > 32000000) throw new IOException("Invalid frame.");
                    using (var buffer = new MemoryStream(reader.ReadBytes(length)))
                    using (var image = new Bitmap(buffer))
                    {
                        Rectangle d = displays[i];
                        Color pixel = image.GetPixel((samples[i].X - d.Left) * image.Width / d.Width,
                                                     (samples[i].Y - d.Top) * image.Height / d.Height);
                        lock (gate) {
                            last[i] = pixel.ToString();
                            if (Near(pixel, Initial[i])) seen[i] |= 1;
                            if (Near(pixel, Changed[i])) seen[i] |= 2;
                        }
                    }
                }
            }
            catch (Exception ex) { lock (gate) failure = ex; }
        }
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
        writer.Write(kind); writer.Write(index);
        writer.Write(absolute.X - target.Display.Left); writer.Write(absolute.Y - target.Display.Top);
        writer.Write(vk); writer.Flush();
    }
    private static int TemporaryPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }
    private static void RunInstalled(string path, Surface[] forms, int requested, bool legacy)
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
                Call(wire, null, "WriteText", tls, legacy ? "DUET1" : "DUET2");
                Call(wire, null, "WriteText", tls, code);
                if (!legacy) Call(wire, null, "WriteText", tls, requested.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if ((string)Call(wire, null, "ReadText", tls, 32) != "OK") throw new Exception("Connection refused.");
                var capture = new Capture(tls, forms);
                var consumer = new Thread(capture.Read) { IsBackground = true };
                consumer.Start();
                try
                {
                    var writer = new BinaryWriter(tls);
                    Until(delegate { return Enumerable.Range(0, forms.Length).All(i => capture.Saw(i, 1)); }, "Initial JPEG colors for all negotiated monitors.");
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
            bool legacy=FileVersionInfo.GetVersionInfo(path).FileMajorPart == 1 && FileVersionInfo.GetVersionInfo(path).FileMinorPart == 0;
            using (var watchdog = new System.Threading.Timer(delegate { Console.Error.WriteLine("UI test deadline exceeded."); Environment.Exit(3); }, null, 55000, Timeout.Infinite))
            {
                Screen[] screens = Screen.AllScreens.OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToArray();
                if (screens.Length != physical || (physical == 2 && screens[0].Bounds.IntersectsWith(screens[1].Bounds)))
                    throw new Exception("OS display topology does not match expected independent display count " + physical);
                if (!legacy)
                {
                    if (physical == 1) InstalledViewerChecks.CheckSingleHostButton(path);
                    InstalledViewerChecks.CheckSessions(path, screens);
                }
                foreach (int requested in legacy ? new[]{2} : new[]{1,2}) {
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
                        RunInstalled(path,offered,requested,legacy);
                        Console.WriteLine("HOST MODE PASS: OS="+physical+" requested="+requested+" negotiated="+count+" JPEG, click, typing and drag");
                    }
                }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
