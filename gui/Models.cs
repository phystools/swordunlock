using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using SwordUnlock.Core;
using Quaternion = System.Numerics.Quaternion;

namespace SwordUnlock.Gui;

/// <summary>Everything here is in the SteamVR device frame of the controller: metres, +Y up, -Z forward.</summary>
static class Frames
{
    public static readonly Vector3 GripAt = new(0, .003f, .097f);
    static Quaternion Euler(float x, float y, float z) => Turn(Vector3.UnitZ, z) * Turn(Vector3.UnitY, y) * Turn(Vector3.UnitX, x);
    static Quaternion Turn(Vector3 axis, float deg) => Quaternion.CreateFromAxisAngle(axis, deg * MathF.PI / 180);
    static Matrix4x4 Frame(Vector3 p, Quaternion q) { var m = Matrix4x4.CreateFromQuaternion(q); m.Translation = p; return m; }
    /// <summary>Handle centre, from the Sword's own render model description.</summary>
    public static readonly Matrix4x4 SwordGrip = Frame(GripAt, Euler(5.037f, 0, 0));
    /// <summary>SteamVR poses hands around an Index controller. Matching the two handles puts that hand on the Sword; 8 mm clears its thicker body.</summary>
    public static readonly Matrix4x4 IndexToSword = Matrix4x4.Invert(Frame(new(0, -.015f, .13f), Euler(15.392f, 2.071f, -.303f)), out var i) ? i * SwordGrip * Matrix4x4.CreateTranslation(.008f, 0, 0) : throw new InvalidOperationException();
    public static Matrix3D Wpf(Matrix4x4 m) => new(m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44);
}

/// <summary>SteamVR's glove, skinned to the same bones the driver sends and drawn as a translucent shell.</summary>
sealed class GloveVisual : ModelVisual3D
{
    static readonly Vector3[] Rest, BonePos; static readonly byte[] Bones; static readonly float[] Weights; static readonly ushort[] Index; static readonly Matrix4x4[] Bind;
    static readonly Brush Shell = MakeShell(1), Edge = MakeShell(.38), Mask = Frozen(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));
    readonly bool _left; readonly MeshGeometry3D _mesh = new(); readonly GeometryModel3D _mask, _shell; readonly Model3DGroup _g = new();
    readonly Vector3[] _p = new Vector3[Rest.Length], _n = new Vector3[Rest.Length]; readonly Quaternion[] _q = new Quaternion[HandSkeleton.Count]; readonly Matrix4x4[] _world = new Matrix4x4[HandSkeleton.Count], _skin = new Matrix4x4[HandSkeleton.Count];

    static GloveVisual()
    {
        using var s = typeof(GloveVisual).Assembly.GetManifestResourceStream("hand.bin")!; using var r = new BinaryReader(s);
        Vector3 V() => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        int nv = r.ReadInt32(), ni = r.ReadInt32();
        Rest = new Vector3[nv]; for (int i = 0; i < nv; i++) Rest[i] = V();
        Bones = r.ReadBytes(nv * 4); Weights = new float[nv * 4]; for (int i = 0; i < Weights.Length; i++) Weights[i] = r.ReadSingle();
        Index = new ushort[ni]; for (int i = 0; i < ni; i++) Index[i] = r.ReadUInt16();
        BonePos = new Vector3[HandSkeleton.Count]; for (int i = 0; i < BonePos.Length; i++) BonePos[i] = V();
        BonePos[1] = HandSkeleton.Wrist;
        Bind = new Matrix4x4[HandSkeleton.Count]; var f = new float[16];
        for (int i = 0; i < Bind.Length; i++) { for (int k = 0; k < 16; k++) f[k] = r.ReadSingle(); Bind[i] = new(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]); }
    }

    public GloveVisual(bool left)
    {
        _left = left;
        var ix = new Int32Collection(Index.Length); for (int i = 0; i < Index.Length; i += 3) { ix.Add(Index[i]); ix.Add(Index[i + (left ? 2 : 1)]); ix.Add(Index[i + (left ? 1 : 2)]); }
        ix.Freeze(); _mesh.TriangleIndices = ix;
        // The mask lays down depth first, so the shell shows its nearest surface only and fingers never blend through each other.
        _mask = new(_mesh, new DiffuseMaterial(Mask)); _shell = new(_mesh, new MaterialGroup { Children = { new DiffuseMaterial(Shell), new EmissiveMaterial(Edge) } });
        _g.Children.Add(_mask); _g.Children.Add(_shell);
    }

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
    /// <summary>Across: facing the viewer to edge-on. Down: finger open to closed.</summary>
    static ImageBrush MakeShell(double strength)
    {
        const int W = 64, H = 32; var px = new byte[W * H * 4];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
        {
            double rim = Math.Pow(x / (W - 1.0), 2.2), heat = y / (H - 1.0), a = Math.Min(1, .30 + .62 * rim + .22 * heat);
            byte Mix(double cool, double warm) => (byte)(cool + (warm - cool) * heat * .9);
            int o = (y * W + x) * 4; px[o] = Mix(236, 59); px[o + 1] = Mix(222, 169); px[o + 2] = Mix(206, 242); px[o + 3] = (byte)(a * strength * 255);
        }
        return Frozen(new ImageBrush(BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgra32, null, px, W * 4)) { ViewportUnits = BrushMappingMode.Absolute, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox });
    }

    public void Hide() => Content = null;

    /// <param name="eye">camera position in the device frame</param>
    public void Update(ReadOnlySpan<float> curl, double tx, double ty, Vector3 eye)
    {
        HandSkeleton.Compute(curl, tx, ty, _q);
        for (int i = 0; i < HandSkeleton.Count; i++)
        {
            var m = Matrix4x4.CreateFromQuaternion(_q[i]); m.Translation = BonePos[i]; int p = HandSkeleton.Parent[i];
            _world[i] = p < 0 ? m * Frames.IndexToSword : m * _world[p]; _skin[i] = Bind[i] * _world[i];
        }
        Array.Clear(_n);
        for (int i = 0; i < _p.Length; i++)
        {
            var v = Vector3.Zero; for (int k = 0; k < 4; k++) { float w = Weights[i * 4 + k]; if (w > 0) v += w * Vector3.Transform(Rest[i], _skin[Bones[i * 4 + k]]); }
            _p[i] = v;
        }
        for (int i = 0; i < Index.Length; i += 3) { int a = Index[i], b = Index[i + 1], c = Index[i + 2]; var n = Vector3.Cross(_p[b] - _p[a], _p[c] - _p[a]); _n[a] += n; _n[b] += n; _n[c] += n; }
        var ps = new Point3DCollection(_p.Length); var ns = new Vector3DCollection(_p.Length); var ts = new PointCollection(_p.Length); float sx = _left ? -1 : 1; eye.X *= sx;
        for (int i = 0; i < _p.Length; i++)
        {
            var n = Vector3.Normalize(_n[i]); float rim = 1 - Math.Abs(Vector3.Dot(n, Vector3.Normalize(eye - _p[i]))), heat = 0;
            for (int k = 0; k < 4; k++) { int b = Bones[i * 4 + k]; if (b >= 3 && (b < 6 || (b - 6) % 5 != 0)) heat += Weights[i * 4 + k] * curl[b < 6 ? 0 : 1 + (b - 6) / 5]; }
            ps.Add(new(_p[i].X * sx, _p[i].Y, _p[i].Z)); ns.Add(new(n.X * sx, n.Y, n.Z)); ts.Add(new(Math.Clamp(rim, .01, .99), Math.Clamp(heat, .02, .98)));
        }
        ps.Freeze(); ns.Freeze(); ts.Freeze(); _mesh.Positions = ps; _mesh.Normals = ns; _mesh.TextureCoordinates = ts; Content = _g;
    }
}

/// <summary>
/// Pimax's own Sword render model. It is not redistributable, so it is never packed into this program: it is read from a Pimax install,
/// or from a "models" folder beside the program or in its data folder.
/// </summary>
sealed class SwordModel
{
    public enum Part { Body, Trigger, Grip, System, Menu, Pad }
    // Right hand; the left is mirrored.
    static readonly (Part, Vector3)[] Centers = [(Part.Trigger, new(-.001f, -.015f, .025f)), (Part.Grip, new(-.014f, .010f, .067f)), (Part.System, new(-.0025f, .0314f, .0493f)), (Part.Menu, new(-.0265f, .0246f, .0305f)), (Part.Pad, new(.003f, .0216f, .0252f))];
    public required IReadOnlyDictionary<Part, MeshGeometry3D> Meshes { get; init; } public required Brush Skin { get; init; }

    static string Name(bool left) => "sword_handler_1_0_" + (left ? "left" : "right");
    public static string UserFolder => Path.Combine(Paths.Data, "models");
    static IEnumerable<string> Roots()
    {
        if (Path.GetDirectoryName(Environment.ProcessPath) is { } exe) yield return Path.Combine(exe, "models");
        yield return UserFolder;
        foreach (string d in SteamVr.ExternalDrivers()) yield return Path.Combine(d, "resources", "rendermodels");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Pimax", "SteamVRSupport", "drivers", "aapvr", "resources", "rendermodels");
    }
    static bool Has(string root, bool left) => File.Exists(Path.Combine(root, Name(left), Name(left) + ".obj"));

    public static SwordModel? Find(bool left)
    {
        foreach (string r in Roots()) try { if (Has(r, left)) return Load(Path.Combine(r, Name(left)), left); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// <summary>Copies the two Sword folders from anywhere under a chosen folder. Returns false if they are not there.</summary>
    public static bool Import(string folder)
    {
        string? root = new[] { folder, Path.GetDirectoryName(folder) ?? folder, Path.Combine(folder, "resources", "rendermodels"), Path.Combine(folder, "SteamVRSupport", "drivers", "aapvr", "resources", "rendermodels") }.FirstOrDefault(r => Has(r, true) && Has(r, false));
        if (root is null) return false;
        foreach (bool left in new[] { true, false })
        {
            Load(Path.Combine(root, Name(left)), left);
            string to = Path.Combine(UserFolder, Name(left)); Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(Path.Combine(root, Name(left)))) if (Path.GetExtension(f).ToLowerInvariant() is ".obj" or ".png" or ".mtl" or ".json") File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        }
        return true;
    }

    static SwordModel Load(string dir, bool left)
    {
        var v = new List<Vector3>(); var t = new List<Point>(); var n = new List<Vector3>(); var tri = new List<(int V, int T, int N)>();
        foreach (string line in File.ReadLines(Path.Combine(dir, Name(left) + ".obj")))
        {
            var a = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (a.Length < 3) continue;
            float F(int i) => float.Parse(a[i], CultureInfo.InvariantCulture);
            switch (a[0])
            {
                case "v": v.Add(new(F(1), F(2), F(3))); break;
                case "vn": n.Add(new(F(1), F(2), F(3))); break;
                case "vt": t.Add(new(F(1), 1 - F(2))); break;
                case "f":
                    (int, int, int) C(int i) { var c = a[i].Split('/'); return (int.Parse(c[0]) - 1, c.Length > 1 && c[1] != "" ? int.Parse(c[1]) - 1 : -1, c.Length > 2 ? int.Parse(c[2]) - 1 : -1); }
                    for (int i = 2; i + 1 < a.Length; i++) { tri.Add(C(1)); tri.Add(C(i)); tri.Add(C(i + 1)); }
                    break;
            }
        }
        if (tri.Count == 0) throw new FormatException("Empty model");
        // Buttons are separate shells inside one mesh.
        var root = Enumerable.Range(0, v.Count).ToArray(); int Top(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
        for (int i = 0; i < tri.Count; i += 3) { root[Top(tri[i].V)] = Top(tri[i + 1].V); root[Top(tri[i + 1].V)] = Top(tri[i + 2].V); }
        var kind = new Dictionary<int, Part>();
        foreach (var g in Enumerable.Range(0, tri.Count / 3).GroupBy(i => Top(tri[i * 3].V)))
        {
            Vector3 lo = new(9), hi = new(-9); foreach (int i in g) for (int k = 0; k < 3; k++) { lo = Vector3.Min(lo, v[tri[i * 3 + k].V]); hi = Vector3.Max(hi, v[tri[i * 3 + k].V]); }
            var c = (lo + hi) / 2; if (left) c.X = -c.X;
            var (part, at) = Centers.MinBy(x => Vector3.Distance(x.Item2, c)); kind[g.Key] = g.Count() is > 200 and < 1000 && Vector3.Distance(at, c) < .008f ? part : Part.Body;
        }
        var made = new Dictionary<Part, (MeshGeometry3D M, Dictionary<(int, int, int), int> Seen)>();
        for (int i = 0; i < tri.Count; i++)
        {
            var part = kind[Top(tri[i].V)]; if (!made.TryGetValue(part, out var m)) made[part] = m = (new(), []);
            if (!m.Seen.TryGetValue(tri[i], out int at))
            {
                at = m.Seen[tri[i]] = m.Seen.Count; var (pi, ti, ni) = tri[i]; m.M.Positions.Add(new(v[pi].X, v[pi].Y, v[pi].Z)); m.M.TextureCoordinates.Add(ti < 0 ? new(.5, .5) : t[ti]); if (ni >= 0) m.M.Normals.Add(new(n[ni].X, n[ni].Y, n[ni].Z));
            }
            m.M.TriangleIndices.Add(at);
        }
        foreach (var m in made.Values) m.M.Freeze();
        var img = new BitmapImage(); img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad; img.UriSource = new Uri(Path.Combine(dir, "sword_handler_1_0_body.png")); img.EndInit(); img.Freeze();
        var skin = new ImageBrush(img) { ViewportUnits = BrushMappingMode.Absolute, TileMode = TileMode.Tile }; skin.Freeze();
        return new() { Meshes = made.ToDictionary(k => k.Key, k => k.Value.M), Skin = skin };
    }
}
