#nullable enable
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Glome.Core;
using Godot;

namespace Glome;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MaterialRecord
{
    public Vector4 BaseColor, EmissionRoughness;
    public float Metallic, AlphaCutoff;
    public uint AlbedoRef, Flags;

    public const uint Unshaded = 1, Nearest = 8, Clamp = 16, DisableMips = 32;
    public const uint NoTexture = uint.MaxValue;
    public static MaterialRecord White => new()
    {
        BaseColor = Vector4.One, EmissionRoughness = new(0, 0, 0, 1), AlbedoRef = NoTexture
    };
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct EnvironmentBlock
{
    public Vector4 Background, AmbientEnergy, FogDensity;
    public Vector4I ModeGroundMaterial;
    public Vector4 GroundUvTransform;

    // Reuse the reserved lanes so existing Set 0 layouts and the zero-valued
    // equator descriptor stay byte-compatible. Z bit 0 is the section cap flag.
    public readonly EnvironmentBlock WithGround(S3Ground ground)
    {
        var copy = this;
        copy.ModeGroundMaterial.Z = (ModeGroundMaterial.Z & 1) | ((int)ground.Kind << 1);
        double level = ground.IsTorus ? ground.Sin * ground.Sin : ground.Sin;
        copy.ModeGroundMaterial.W = BitConverter.SingleToInt32Bits((float)level);
        return copy;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct LightRecord
{
    public Vector4 Source, RadianceCutoff;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct CameraPush
{
    public Vector4 Right, Up, Back, Pos, Lens;
    public Vector4I Dims;
}

// std430 dvec4 columns. The legacy 96-byte push block stays valid for existing programs.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ProjectionBlock(D4 Right, D4 Up, D4 Back, D4 Pos, D4 Map, D4 Section, D4 Lens)
{
    internal static ProjectionBlock From(S3ViewportCamera camera)
    {
        var basis = camera.RayBasis;
        var (s, c) = Math.SinCos(camera.CutHeight / camera.Radius);
        double half = camera.SliceHalfThickness / camera.Radius;
        var (st, ct) = Math.SinCos(half);
        return new(basis.Right, basis.Up, basis.Back, basis.P,
            new(camera.Zoom, s, c, (camera.CutHeight-camera.MinAltitude)/camera.Radius),
            new(st, ct, 2*half, camera.SectionCenterHeight/camera.Radius),
            new(camera.TanHalfFov, camera.CutHeight/camera.Radius, camera.UnitPixels, EqualEarth.HalfHeight));
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct TriangleRecord
{
    public Vector4 Plane, Dual0, Dual1, Dual2, InvKMaterial, Uv01, Uv2, N0, N1, N2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct CapRecord
{
    public Vector4 Center, Bounds;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ProbeRecord
{
    public Vector4 Pos, Direction;
    public int Kind, Id;
    public float Angle, U, V, Pad0, Pad1, Pad2;
}

public sealed record TextureBank(int Width, int Height, int MipCount, byte[][] Layers, bool Srgb = false)
{
    // Opt in only when each pixel layer remains immutable across rebuilds.
    public bool Reusable { get; init; }
    // Derived reuse metadata must not participate in record equality. Connected
    // worlds use equal bank descriptors to share the original atlas slot.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[][], byte[]> BankDigests = new();
    internal byte[]? ContentDigest => BankDigests.TryGetValue(Layers, out var digest) ? digest : null;
    internal void PrepareDigest() => BankDigests.GetValue(Layers, DigestLayers);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], byte[]> Digests = new();

    private static byte[] DigestLayers(byte[][] layers)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var layer in layers)
            hash.AppendData(Digests.GetValue(layer, static bytes => System.Security.Cryptography.SHA256.HashData(bytes)));
        return hash.GetHashAndReset();
    }

    internal static TextureBank Empty { get; } = new(1, 1, 1, [[255, 255, 255, 255]]) { Reusable = true };
}

internal sealed record MeshBufferUpdate(uint FaceOffset, byte[] Faces, uint NodeOffset, byte[] Nodes, byte[]? Instances = null);

public sealed record GlomeBuffers(byte[] Triangles, byte[] Nodes, byte[] Materials, byte[] Lights,
                                  EnvironmentBlock Environment, TextureBank[] Banks)
{
    private const int FaceStride = 160, NodeStride = 32;
    internal GlomeBakeTimings? Timings { get; init; }
    // The owner promises not to mutate the packed face and node arrays after publication.
    internal bool ImmutableGeometry { get; init; }

    static GlomeBuffers()
    {
        if (Marshal.SizeOf<ProjectionBlock>() != 224) throw new InvalidOperationException("Projection buffer ABI mismatch.");
        Check<CameraPush>(96, 0,16,32,48,64,80);
        Check<TriangleRecord>(FaceStride, 0,16,32,48,64,80,96,112,128,144);
        Check<CapRecord>(NodeStride, 0,16);
        Check<ProbeRecord>(64, 0,16,32,36,40,44,48,52,56,60);
        Check<MaterialRecord>(48, 0,16,32,36,40,44);
        Check<LightRecord>(32, 0,16);
        Check<EnvironmentBlock>(80, 0,16,32,48,64);
    }

    private static void Check<T>(int stride, params int[] offsets) where T : unmanaged
    {
        var fields = typeof(T).GetFields().Where(f => !f.IsStatic).ToArray();
        if (Marshal.SizeOf<T>() != stride || fields.Length != offsets.Length ||
            fields.Where((field, i) => Marshal.OffsetOf<T>(field.Name).ToInt32() != offsets[i]).Any())
            throw new InvalidOperationException($"Set 0 ABI mismatch in {typeof(T).Name}.");
    }

    public static Vector4 Vec(D4 v) => new((float)v.X, (float)v.Y, (float)v.Z, (float)v.W);
    public static Vector4 Rgba(Color c) => new(c.R, c.G, c.B, c.A);
    public static Vector4 Rgb(Color c, float w) => new(c.R, c.G, c.B, w);
    internal static byte[] Bytes<T>(T value) where T : unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)).ToArray();

    public static byte[] PackLights(Vector4I counts, ReadOnlySpan<LightRecord> records)
    {
        if (counts.X < 0 || counts.Y < 0 || counts.Z < 0 || counts.W < 0 ||
            counts.X + counts.Y + counts.Z + counts.W != records.Length)
            throw new ArgumentException("Light counts must match the contiguous record groups.");
        var bytes = new byte[16 + records.Length * 32];
        MemoryMarshal.Write(bytes, in counts);
        MemoryMarshal.AsBytes(records).CopyTo(bytes.AsSpan(16));
        return bytes;
    }

    public static GlomeBuffers Pack(S3BakeSnapshot scene) => Pack(scene, GlomeLight.Pack(scene.Lights));

    internal static GlomeBuffers Pack(S3BakeSnapshot scene, byte[] lights)
    {
        var materials = scene.Materials ?? throw new ArgumentException("A custom material resolver must supply its own table.");
        return Pack(scene.Geometry, materials.Records, lights, scene.Environment, materials.Banks);
    }

    public static GlomeBuffers Pack(BakedGeometry geometry, MaterialRecord[] materials, byte[] lights,
                                    EnvironmentBlock environment, TextureBank[] banks) =>
        Pack(geometry, geometry.Triangles, materials, lights, environment, banks);

    internal static GlomeBuffers Pack(BakedGeometry geometry, GeodesicTriangle[] source, MaterialRecord[] materials, byte[] lights,
                                      EnvironmentBlock environment, TextureBank[] banks, (byte[] Faces, byte[] Nodes)? prepared = null)
    {
        if (materials.Length == 0 || banks.Length > 4) throw new ArgumentException("Invalid material table or bank count.");
        var (triangles, nodes) = prepared ?? PackGeometry(geometry, source);
        return new(triangles, nodes, MemoryMarshal.AsBytes(materials.AsSpan()).ToArray(), lights, environment.WithGround(geometry.Ground), banks);
    }

    private static (byte[] Faces, byte[] Nodes) PackGeometry(BakedGeometry geometry, GeodesicTriangle[] source)
    {
        var triangles = source.Length == 0 ? new byte[FaceStride] : GC.AllocateUninitializedArray<byte>(checked(source.Length * FaceStride));
        const int batch = 1024;
        if (source.Length <= batch) PackFaces(source, triangles);
        else Parallel.For(0, (source.Length + batch - 1) / batch,
            i => PackFaces(source.AsSpan(i * batch, Math.Min(batch, source.Length - i * batch)), triangles.AsSpan(i * batch * FaceStride)));
        var nodes = new byte[Math.Max(1, geometry.Nodes.Length) * NodeStride];
        PackNodes(geometry.Nodes, nodes);
        return (triangles, nodes);
    }

    internal static MeshBufferUpdate PackFacesUpdate(int firstFace, ReadOnlySpan<GeodesicTriangle> faces)
    {
        var triangles = new byte[faces.Length * FaceStride];
        PackFaces(faces, triangles);
        return new((uint)(firstFace * FaceStride), triangles, 0, []);
    }

    internal static MeshBufferUpdate PackUpdate(int firstFace, ReadOnlySpan<GeodesicTriangle> faces, int firstNode, ReadOnlySpan<CapNode> nodes)
    {
        var triangles = new byte[faces.Length * FaceStride];
        var tree = new byte[nodes.Length * NodeStride];
        PackFaces(faces, triangles);
        PackNodes(nodes, tree);
        return new((uint)(firstFace * FaceStride), triangles, (uint)(firstNode * NodeStride), tree);
    }

    private static void PackNodes(ReadOnlySpan<CapNode> source, Span<byte> bytes)
    {
        var caps = MemoryMarshal.Cast<byte, CapRecord>(bytes);
        for (int i = 0; i < source.Length; i++)
        {
            var n = source[i];
            caps[i] = new() { Center = Vec(n.Cap.Center), Bounds = new((float)n.Cap.CosAlpha, n.First, n.Count, n.Escape) };
        }
    }

    private static void PackFaces(ReadOnlySpan<GeodesicTriangle> source, Span<byte> bytes)
    {
        var faces = MemoryMarshal.Cast<byte, TriangleRecord>(bytes);
        for (int i = 0; i < source.Length; i++)
        {
            var t = source[i];
            faces[i] = new()
            {
                Plane = Vec(t.Plane), Dual0 = Vec(t.Dual0), Dual1 = Vec(t.Dual1), Dual2 = Vec(t.Dual2),
                InvKMaterial = new((float)(1/t.A.K), (float)(1/t.B.K), (float)(1/t.C.K), t.Material),
                Uv01 = new((float)t.A.Uv.X, (float)t.A.Uv.Y, (float)t.B.Uv.X, (float)t.B.Uv.Y),
                Uv2 = new((float)t.C.Uv.X, (float)t.C.Uv.Y, t.Surface, (t.Label << 4) | (int)t.Traversal),
                N0 = Vec(t.A.Normal), N1 = Vec(t.B.Normal), N2 = Vec(t.C.Normal)
            };
        }
    }
}
