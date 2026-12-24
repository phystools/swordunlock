using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using SwordUnlock.Core;
using NQ = System.Numerics.Quaternion;
using NV = System.Numerics.Vector3;

namespace SwordUnlock.Gui;

/// <summary>Both hands and controllers in 3D, drawn natively by WPF. Drag to orbit, wheel to zoom, double-click to reset.</summary>
public sealed class Viewer : Grid
{
    readonly Viewport3D _v = new() { ClipToBounds = true }; readonly PerspectiveCamera _cam = new() { FieldOfView = 36, NearPlaneDistance = .02, FarPlaneDistance = 10 };
    readonly HandVisual _l = new(true), _r = new(false);
    readonly StackPanel _missing = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 0, 14) };
    readonly TextBlock _empty = new() { Text = "Connect an unlocked controller by USB to see your hand here.", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 15 };
    bool _both; double _yaw, _pitch, _dist; Point _last;

    public Viewer()
    {
        Background = Brushes.Transparent;
        _v.Camera = _cam;
        var g = new Model3DGroup();
        g.Children.Add(new AmbientLight(Color.FromRgb(84, 88, 94))); g.Children.Add(new DirectionalLight(Color.FromRgb(200, 196, 188), new(-.5, -1, -.6))); g.Children.Add(new DirectionalLight(Color.FromRgb(70, 84, 104), new(.8, .3, -.4)));
        _v.Children.Add(new ModelVisual3D { Content = g }); 
        // WPF does not sort translucent models, so both controllers go in before either hand.
        _v.Children.Add(_l.Body); _v.Children.Add(_r.Body); _v.Children.Add(_l.Glove); _v.Children.Add(_r.Glove);
        Children.Add(_v); Children.Add(_empty);
        var note = new TextBlock { Text = "Showing a simplified controller. Pimax's own Sword model comes with Pimax Play.", TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
        var pick = new Button { Content = "Choose model folder", HorizontalAlignment = HorizontalAlignment.Center, Padding = new(10, 4, 10, 4) }; pick.Click += (_, _) => Pick(note);
        _missing.Children.Add(note); _missing.Children.Add(pick); _missing.Visibility = _l.Official && _r.Official ? Visibility.Collapsed : Visibility.Visible; Children.Add(_missing);
        Loaded += (_, _) => note.Foreground = (Brush)FindResource("Muted");
        Reset();
    }
    void Pick(TextBlock note)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose Pimax's rendermodels folder, or the Pimax Play folder" };
        if (d.ShowDialog() != true) return;
        try
        {
            if (!SwordModel.Import(d.FolderName)) { note.Text = "No Sword model in that folder. Look for sword_handler_1_0_left and sword_handler_1_0_right."; return; }
            _l.LoadBody(); _r.LoadBody(); _missing.Visibility = _l.Official && _r.Official ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { note.Text = "Could not read that model: " + e.Message; }
    }
    public void Look(double yaw, double pitch) { _yaw = yaw; _pitch = pitch; Cam(); }
    void Reset() { _yaw = 0; _pitch = 52; _dist = .5; Cam(); }
    void Cam()
    {
        double y = _yaw * Math.PI / 180, p = _pitch * Math.PI / 180; var d = new Vector3D(Math.Sin(y) * Math.Cos(p), Math.Sin(p), Math.Cos(y) * Math.Cos(p));
        _cam.Position = new Point3D(0, 0, -.02) + d * _dist * (_both ? 1.36 : 1); _cam.LookDirection = -d; _cam.UpDirection = new(0, 1, 0);
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { if (e.ClickCount == 2) Reset(); _last = e.GetPosition(this); CaptureMouse(); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        var p = e.GetPosition(this); _yaw -= (p.X - _last.X) * .4; _pitch = Math.Clamp(_pitch + (p.Y - _last.Y) * .4, -85, 85); _last = p; Cam();
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e) { _dist = Math.Clamp(_dist * (e.Delta > 0 ? .9 : 1.1), .3, 2); Cam(); }

    public void Recenter(in SwordShm s) { _l.Recenter(s.Left); _r.Recenter(s.Right); }
    public void Update(in SwordShm s)
    {
        bool l = s.Left.Connected == 1, r = s.Right.Connected == 1;
        if ((l && r) != _both) { _both = l && r; Cam(); }
        double x = _both ? .1 : 0;
        _l.Update(s.Left, l, -x, _cam.Position); _r.Update(s.Right, r, x, _cam.Position);
        _empty.Visibility = l || r ? Visibility.Collapsed : Visibility.Visible;
    }
}

sealed class HandVisual
{
    static readonly Color Glow = Color.FromRgb(242, 169, 59);
    static readonly MeshGeometry3D Ball = Meshes.Sphere(14, 10), Tube = Meshes.Cylinder(16);
    readonly bool _left; readonly MatrixTransform3D _pose = new(); Model3DGroup _g = new(); NQ _center = NQ.Identity;
    readonly SolidColorBrush _pad = new(), _menu = new(), _sys = new(), _trg = new(), _grip = new();
    public ModelVisual3D Body { get; } = new(); public GloveVisual Glove { get; } public bool Official { get; private set; }

    public HandVisual(bool left) { _left = left; Glove = new(left) { Transform = _pose }; Body.Transform = _pose; LoadBody(); }

    public void LoadBody()
    {
        _g = new(); var m = SwordModel.Find(_left); Official = m is not null;
        if (m is null) { Simple(); return; }
        foreach (var (part, mesh) in m.Meshes)
            _g.Children.Add(new GeometryModel3D(mesh, Lit(m.Skin, part switch { SwordModel.Part.Pad => _pad, SwordModel.Part.Menu => _menu, SwordModel.Part.System => _sys, SwordModel.Part.Trigger => _trg, SwordModel.Part.Grip => _grip, _ => null })));
    }

    static Material Lit(Brush diffuse, SolidColorBrush? glow)
    {
        var g = new MaterialGroup(); g.Children.Add(new DiffuseMaterial(diffuse)); g.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(70, 74, 80)), 22));
        if (glow is not null) g.Children.Add(new EmissiveMaterial(glow));
        return g;
    }

    // Stand-in when Pimax's model is not on this PC. Built around the handle: along Z, thumb end at -Z, back of the right hand on +X.
    void Simple()
    {
        var body = Lit(new SolidColorBrush(Color.FromRgb(104, 112, 122)), null); double s = _left ? -1 : 1; var grip = Frames.Wpf(Frames.SwordGrip);
        void Add(MeshGeometry3D m, Material mat, Matrix3D t) => _g.Children.Add(new GeometryModel3D(m, mat) { Transform = new MatrixTransform3D(t * grip), BackMaterial = mat });
        Add(Tube, body, Segment(new(0, 0, .055f), new(0, .004f, -.055f), .0145)); Add(Ball, body, At(new(0, 0, .055f), .0145));
        Add(Tube, body, Segment(new(0, .004f, -.050f), new(0, .013f, -.066f), .020)); Add(Ball, body, Scale(new(0, .012f, -.068f), .023, .014, .024));
        Add(Tube, Lit(new SolidColorBrush(Color.FromRgb(140, 148, 158)), _pad), Segment(new(0, .020f, -.068f), new(0, .0275f, -.070f), .0165));
        Add(Ball, Lit(new SolidColorBrush(Color.FromRgb(176, 184, 194)), _menu), Scale(new((float)(-s * .009), .021f, -.047f), .0045, .003, .0045));
        Add(Ball, Lit(new SolidColorBrush(Color.FromRgb(176, 184, 194)), _sys), Scale(new((float)(s * .009), .021f, -.047f), .0045, .003, .0045));
        Add(Ball, Lit(new SolidColorBrush(Color.FromRgb(140, 148, 158)), _trg), Scale(new(0, -.012f, -.066f), .009, .017, .012));
        Add(Ball, Lit(new SolidColorBrush(Color.FromRgb(140, 148, 158)), _grip), Scale(new((float)(-s * .011), -.004f, -.030f), .006, .008, .016));
        var ring = Matrix3D.Identity; ring.Rotate(new Quaternion(new(1, 0, 0), 62)); ring.Translate(new(s * .021, .006, -.060)); Add(Meshes.Torus(.071, .0068, 48, 12), body, ring);
    }

    public unsafe void Recenter(in SwordHandState h)
    {
        var q = new NQ(h.Quat[1], h.Quat[2], h.Quat[3], h.Quat[0]); var f = NV.Transform(-NV.UnitZ, q);
        _center = NQ.CreateFromAxisAngle(NV.UnitY, MathF.Atan2(f.X, -f.Z));
    }

    public unsafe void Update(in SwordHandState h, bool on, double x, Point3D eye)
    {
        Body.Content = on ? _g : null;
        if (!on) { Glove.Hide(); return; }
        Span<float> c = stackalloc float[5]; for (int i = 0; i < 5; i++) c[i] = h.Curl[i];
        bool btn = (h.Reserved[0] & SwordHandState.ButtonsLive) != 0;
        double tx = HandSkeleton.Unpack(h.Reserved[2]), ty = HandSkeleton.Unpack(h.Reserved[3]);
        _pad.Color = Lerp(btn && (h.BtnMask & ButtonState.PadClick) != 0 ? 1 : tx > -1.15 && ty > -1.05 ? c[0] * .7 : 0); _menu.Color = Lerp(btn && (h.BtnMask & ButtonState.Menu) != 0 ? 1 : h.CapMenu * .7);
        _sys.Color = Lerp(btn && (h.BtnMask & ButtonState.System) != 0 ? 1 : h.CapSys * .7); _trg.Color = Lerp(btn && (h.BtnMask & ButtonState.Trigger) != 0 ? 1 : c[1] * .7); _grip.Color = Lerp(btn && (h.BtnMask & ButtonState.Grip) != 0 ? 1 : c[2] * .7);

        // Without motion data the hand rests in a readable pose instead of freezing at an arbitrary angle.
        var q = (h.Reserved[0] & SwordHandState.ImuLive) != 0 ? _center * new NQ(h.Quat[1], h.Quat[2], h.Quat[3], h.Quat[0]) : NQ.CreateFromYawPitchRoll(0, .5f, 0);
        var at = new NV((float)x, 0, 0); var m = System.Numerics.Matrix4x4.CreateFromQuaternion(q); m.Translation = at - NV.Transform(Frames.GripAt, q); _pose.Matrix = Frames.Wpf(m);
        Glove.Update(c, tx, ty, NV.Transform(new NV((float)eye.X, (float)eye.Y, (float)eye.Z) - at, NQ.Conjugate(q)) + Frames.GripAt);
    }
    static Color Lerp(double t) { t = Math.Clamp(t, 0, 1); return Color.FromRgb((byte)(Glow.R * t), (byte)(Glow.G * t), (byte)(Glow.B * t)); }
    static Matrix3D At(NV p, double r) => Scale(p, r, r, r);
    static Matrix3D Scale(NV p, double x, double y, double z) => new(x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0, p.X, p.Y, p.Z, 1);
    static Matrix3D Segment(NV a, NV b, double r)
    {
        var d = new Vector3D(b.X - a.X, b.Y - a.Y, b.Z - a.Z); double len = d.Length; if (len < 1e-6) return At(a, r);
        var n = d / len; var u = Vector3D.CrossProduct(n, Math.Abs(n.Y) < .9 ? new(0, 1, 0) : new Vector3D(1, 0, 0)); u.Normalize(); var w = Vector3D.CrossProduct(n, u);
        return new(u.X * r, u.Y * r, u.Z * r, 0, d.X, d.Y, d.Z, 0, w.X * -r, w.Y * -r, w.Z * -r, 0, a.X, a.Y, a.Z, 1);
    }
}

static class Meshes
{
    static MeshGeometry3D Grid(int nu, int nv, Func<double, double, (Point3D, Vector3D)> f)
    {
        var m = new MeshGeometry3D();
        for (int j = 0; j <= nv; j++) for (int i = 0; i <= nu; i++) { var (p, n) = f((double)i / nu, (double)j / nv); m.Positions.Add(p); m.Normals.Add(n); }
        for (int j = 0; j < nv; j++) for (int i = 0; i < nu; i++) { int a = j * (nu + 1) + i, b = a + nu + 1; foreach (int k in new[] { a, b, a + 1, a + 1, b, b + 1 }) m.TriangleIndices.Add(k); }
        m.Freeze(); return m;
    }
    public static MeshGeometry3D Sphere(int nu, int nv) => Grid(nu, nv, (u, v) => { double a = -u * 2 * Math.PI, b = v * Math.PI; var n = new Vector3D(Math.Sin(b) * Math.Cos(a), Math.Cos(b), Math.Sin(b) * Math.Sin(a)); return ((Point3D)n, n); });
    /// <summary>Unit radius, from y = 0 to y = 1, with caps.</summary>
    public static MeshGeometry3D Cylinder(int nu) => Grid(nu, 5, (u, v) =>
    {
        double a = -u * 2 * Math.PI, c = Math.Cos(a), s = Math.Sin(a); int k = (int)Math.Round(v * 5);
        return k switch { 0 => (new(0, 1, 0), new(0, 1, 0)), 1 => (new(c, 1, s), new(0, 1, 0)), 2 => (new(c, 1, s), new(c, 0, s)), 3 => (new(c, 0, s), new(c, 0, s)), 4 => (new(c, 0, s), new(0, -1, 0)), _ => (new(0, 0, 0), new Vector3D(0, -1, 0)) };
    });
    public static MeshGeometry3D Torus(double R, double r, int nu, int nv) => Grid(nu, nv, (u, v) =>
    {
        double a = u * 2 * Math.PI, b = v * 2 * Math.PI; var n = new Vector3D(Math.Cos(b) * Math.Cos(a), Math.Cos(b) * Math.Sin(a), Math.Sin(b));
        return (new(Math.Cos(a) * R + n.X * r, Math.Sin(a) * R + n.Y * r, n.Z * r), n);
    });
}

/// <summary>One controller's numbers: status, battery, 16 sensor channels, 8x8 thumb pad.</summary>
public sealed class HandPanel : StackPanel
{
    readonly TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.SemiBold }, _info = new() { Margin = new(0, 2, 0, 14), MinHeight = 56 }, _touch = new() { FontSize = 12, Margin = new(0, 6, 0, 0) };
    readonly Bars _bars = new() { Height = 236 }; readonly Heat _heat = new() { Height = 168, Width = 168, HorizontalAlignment = HorizontalAlignment.Left };
    readonly StackPanel _more = new();
    public bool Details { set => _more.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
    public HandPanel()
    {
        Children.Add(_title); Children.Add(_info); Children.Add(_more); _more.Children.Add(Head("Finger sensors")); _more.Children.Add(_bars); _more.Children.Add(Head("Thumb pad")); _more.Children.Add(_heat); Children.Add(_touch);
        Loaded += (_, _) => { _info.Foreground = _touch.Foreground = (Brush)FindResource("Muted"); };
    }
    static TextBlock Head(string s) => new() { Text = s, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 6) };

    public unsafe void Update(string name, in SwordHandState h, string? status, double hz)
    {
        bool on = h.Connected == 1; Opacity = on ? 1 : .45;
        _title.Text = name;
        _info.Text = on ? $"{h.BattPct}% battery, {h.BattMv / 1000.0:0.00} V\n{hz:0.0} finger scans per second\nGuard {(h.GuardFloating == 1 ? "on" : "off")}" : status ?? "Not connected";
        for (int i = 0; i < 16; i++) _bars.Raw[i] = on ? h.Delta[i] : 0;
        bool touch = on && (h.Reserved[0] & SwordHandState.ButtonsLive) != 0 && (h.BtnMask & (ButtonState.PadTouch | ButtonState.PadClick)) != 0;
        _heat.Live = touch ? new(h.PadX, h.PadY) : null;
        double fx = HandSkeleton.Unpack(h.Reserved[2]) * (h.Role == 1 ? -1 : 1), fy = HandSkeleton.Unpack(h.Reserved[3]);
        bool floating = on && !touch && h.ThumbHoverOn == 1 && h.ThumbHoverZ > ThumbTracker.NearPad && h.CapMenu < ThumbTracker.Contact && h.CapSys < ThumbTracker.Contact && fx is >= -1.15 and <= 1.15 && fy is >= -1.15 and <= 1.15;
        _heat.Float = floating ? new(Math.Clamp(fx, -1, 1), Math.Clamp(fy, -1, 1)) : null;
        fixed (short* g = h.Cirque)
            if (touch) PadView.Live(new(g, 64), h.PadX, h.PadY, _heat.V); else for (int i = 0; i < 64; i++) _heat.V[i] = on ? g[i] : 0;
        _touch.Text = on ? $"Thumb {h.Curl[0] * 100:0}%, {h.ThumbHoverOn switch { 0 => "hover off", 2 => "pad hover paused because the controller restarted", _ => floating ? $"floating ({h.ThumbHoverZ:0})" : $"hover signal {h.ThumbHoverZ:0}" }}{Near("Menu", h.CapMenu)}{Near("System", h.CapSys)}" : "";
        _bars.InvalidateVisual(); _heat.InvalidateVisual();
    }

    static string Near(string name, float v) => v >= ThumbTracker.Contact ? $", on {name}" : v > ThumbTracker.Hint ? $", near {name}" : "";

    sealed class Bars : FrameworkElement
    {
        public readonly double[] Raw = new double[16]; readonly double[] _show = new double[16];
        static readonly string[] Names = ["0", "1 index", "2", "3", "4 menu", "5 pinky", "6 middle", "7 system", "8 pinky", "9 ring", "10 ring", "11 ring", "12 ring", "13 ring", "14 pinky", "15"];
        static readonly double[] Full = [400, 322, 400, 400, 42, 70, 535, 32, 70, 67, 67, 67, 67, 67, 70, 400];
        protected override void OnRender(DrawingContext d)
        {
            var muted = (Brush)FindResource("Muted"); var track = (Brush)FindResource("Raised"); var acc = (Brush)FindResource("Accent"); double row = ActualHeight / 16, x0 = 62, w = ActualWidth - x0 - 38, dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            for (int i = 0; i < 16; i++)
            {
                _show[i] += (Raw[i] - _show[i]) * .4; double y = i * row;
                FormattedText T(string s) => new(s, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, muted, dpi);
                d.DrawText(T(Names[i]), new(0, y)); d.DrawRoundedRectangle(track, null, new(x0, y + 5, w, 6), 3, 3);
                double f = Math.Clamp(_show[i] / Full[i], 0, 1); if (f > .02) d.DrawRoundedRectangle(acc, null, new(x0, y + 5, Math.Max(6, w * f), 6), 3, 3);
                d.DrawText(T(_show[i].ToString("0")), new(x0 + w + 6, y));
            }
        }
    }
    sealed class Heat : FrameworkElement
    {
        public readonly double[] V = new double[64]; readonly double[] _show = new double[64]; public Point? Live, Float;
        static readonly Brush[] Ramp = [.. Enumerable.Range(0, 33).Select(i => { double t = i / 32.0; var b = new SolidColorBrush(Color.FromRgb((byte)(39 + (242 - 39) * t), (byte)(44 + (169 - 44) * t), (byte)(49 + (59 - 49) * t))); b.Freeze(); return (Brush)b; })];
        protected override void OnRender(DrawingContext d)
        {
            // Hover pictures arrive a few times a second and are eased in; a touch is drawn where it is right now.
            double c = ActualWidth / 8, k = Live is null ? .25 : 1;
            for (int i = 0; i < 64; i++) { _show[i] += (V[i] - _show[i]) * k; d.DrawRoundedRectangle(Ramp[(int)Math.Clamp(_show[i] / 260 * 32, 0, 32)], null, new(i % 8 * c, i / 8 * c, c - 2, c - 2), 3, 3); }
            if (Live is { } p) d.DrawEllipse(null, new Pen((Brush)FindResource("Text"), 2), new(c * (4 + p.X * 3.5) - 1, c * (4 - p.Y * 3.5) - 1), 9, 9);
            else if (Float is { } fp) d.DrawEllipse(null, new Pen((Brush)FindResource("Accent"), 1.5) { DashStyle = DashStyles.Dash }, new(c * (4 + fp.X * 3.5) - 1, c * (4 - fp.Y * 3.5) - 1), 10, 10);
        }
    }
}
