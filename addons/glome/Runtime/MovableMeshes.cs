#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Glome.Core;
using Godot;

namespace Glome;

// Each rigid mesh has a contiguous subtree after the static BVH. Instanced meshes
// keep their baked triangles and static local projective boxes, uploading only a
// compact per-frame 4x4 transform table instead of re-projecting triangles on CPU.
internal sealed class MovableMeshes(Predicate<MeshInstance3D> includes)
{
    private const int RingSlots = 4;
    private const int InstanceBytes = 11 * 16; // 2 vec4 bounds + 9 vec4 xform/info per instance

    internal sealed class Part(NodePath path, GlomeBaker.MeshSurface[] surfaces, bool visible)
    {
        internal readonly NodePath Path = path;
        internal readonly GlomeBaker.MeshSurface[] Surfaces = surfaces;
        internal readonly GeodesicTriangle[] Scratch = new GeodesicTriangle[surfaces.Sum(s => s.FaceCount)];
        internal readonly Material?[] LastMaterials = new Material?[surfaces.Length];
        internal int[] Order = [];
        internal int FirstFace, FirstNode, NodeCount;
        internal bool Visible = visible;
        internal MeshBufferUpdate? LastUpdate;

        // Canonical baked geometry & local projective chart metadata for GPU/CPU instancing.
        internal S3Frame BaseFrame, LiveFrame;
        internal Transform3D BasePose, LivePose;
        internal GeodesicTriangle[] BaseFaces = [];
        internal CapNode[] BaseNodes = [];
        internal int LocalChart = -1;
        internal D4[] LocalCorners = [];
        internal int FirstBox, EndBox;
        internal MovableTransform? Transform;
        internal Node? CachedRoot;
        internal MeshInstance3D? CachedMesh;

        internal int Project(double radius)
        {
            int count = 0;
            foreach (var surface in Surfaces)
                count += GlomeBaker.Project(surface, radius, 0, surface.FaceCount, Scratch, count);
            return count;
        }
    }

    private readonly List<Part> _parts = [];
    private double _radius = 1;
    private bool _canInstance;
    private int _fallbackNodeStart;
    private byte[][] _rings = [];
    private MeshBufferUpdate[] _ringUpdates = [];
    private int _ringIndex;
    private byte[] _instanceBuffer = PackEmpty(0);

    internal int StaticFaceCount { get; private set; }
    internal int StaticNodeCount { get; private set; }
    internal bool Instanced { get; private set; }
    internal bool HasMeshes => _parts.Count > 0;
    internal IReadOnlyList<Part> Parts => _parts;
    internal byte[] InstanceBuffer => _instanceBuffer;
    internal bool Includes(MeshInstance3D mesh) => includes(mesh);

    internal static byte[] PackEmpty(int fallbackStartNode)
    {
        var data = new byte[16];
        var header = new Vector4I(0, int.MaxValue, 0, fallbackStartNode);
        MemoryMarshal.Write(data, in header);
        return data;
    }

    internal void Add(NodePath path, GlomeBaker.MeshSurface[] surfaces, bool visible)
    {
        if (surfaces.Length != 0) _parts.Add(new(path, surfaces, visible));
    }

    // Worker phase. Only the captured arrays and chart poses are accessed here.
    internal void Append(double radius, ref GeodesicTriangle[] faces, ref CapNode[] nodes)
    {
        _radius = radius;
        StaticFaceCount = faces.Length;
        StaticNodeCount = nodes.Length;
        _fallbackNodeStart = StaticNodeCount;
        _instanceBuffer = PackEmpty(StaticNodeCount);
        if (_parts.Count == 0) return;

        var tailFaces = new List<GeodesicTriangle>();
        var tailNodes = new List<CapNode>();
        bool allFit = true;

        foreach (var part in _parts)
        {
            part.BaseFrame = part.LiveFrame = part.Surfaces[0].Frame;
            part.BasePose = part.LivePose = part.Surfaces[0].Pose;
            int count = part.Project(radius);
            var local = part.Scratch[..count];
            part.Order = Enumerable.Range(0, local.Length).ToArray();
            var tree = CapBvhBuilder.Build(local, part.Order);
            part.FirstFace = faces.Length + tailFaces.Count;
            part.FirstNode = nodes.Length + tailNodes.Count;
            part.NodeCount = tree.Length;
            part.BaseFaces = (GeodesicTriangle[])local.Clone();
            part.BaseNodes = new CapNode[tree.Length];
            for (int i = 0; i < tree.Length; i++)
                part.BaseNodes[i] = tree[i] with { First = tree[i].First + part.FirstFace, Escape = tree[i].Escape + part.FirstNode };

            if (local.Length > 0 && !TryBuildLocalChart(part, tree[0].Cap.Center))
                allFit = false;

            if (!part.Visible && local.Length > 0) Hide(local, ref tree[0]);
            tailFaces.AddRange(local);
            foreach (var node in tree)
                tailNodes.Add(node with { First = node.First + part.FirstFace, Escape = node.Escape + part.FirstNode });
        }

        _canInstance = allFit && StaticNodeCount > 0;
        int faceOffset = faces.Length, nodeOffset = nodes.Length;
        Array.Resize(ref faces, faceOffset + tailFaces.Count);
        Array.Resize(ref nodes, nodeOffset + tailNodes.Count);
        tailFaces.CopyTo(faces, faceOffset);
        tailNodes.CopyTo(nodes, nodeOffset);
    }

    private static bool TryBuildLocalChart(Part part, D4 centre)
    {
        int axis = 0;
        for (int a = 1; a < 4; a++)
            if (Math.Abs(centre[a]) > Math.Abs(centre[axis])) axis = a;
        int sign = centre[axis] >= 0 ? 1 : -1;
        var min = new System.Numerics.Vector3(float.PositiveInfinity);
        var max = new System.Numerics.Vector3(float.NegativeInfinity);
        foreach (var face in part.BaseFaces)
        {
            if (!Include(face.A.V) || !Include(face.B.V) || !Include(face.C.V)) return false;
        }
        bool Include(D4 p)
        {
            double w = sign * p[axis];
            if (w < 0.18) return false;
            var v = new System.Numerics.Vector3(
                (float)((axis == 0 ? p.W : p.X) / w),
                (float)((axis == 1 ? p.W : p.Y) / w),
                (float)((axis == 2 ? p.W : p.Z) / w));
            min = System.Numerics.Vector3.Min(min, v);
            max = System.Numerics.Vector3.Max(max, v);
            return true;
        }
        var pad = new System.Numerics.Vector3(0.000025f);
        min -= pad;
        max += pad;
        part.LocalChart = axis * 2 + (sign < 0 ? 1 : 0);
        var corners = new D4[8];
        for (int c = 0; c < 8; c++)
        {
            double x = (c & 1) == 0 ? min.X : max.X;
            double y = (c & 2) == 0 ? min.Y : max.Y;
            double z = (c & 4) == 0 ? min.Z : max.Z;
            double d0 = axis == 0 ? sign : x;
            double d1 = axis == 1 ? sign : y;
            double d2 = axis == 2 ? sign : z;
            double d3 = axis == 3 ? sign : axis == 0 ? x : axis == 1 ? y : z;
            corners[c] = new D4(d0, d1, d2, d3).Unit();
        }
        part.LocalCorners = corners;
        return true;
    }

    internal void ActivateInstancing(BakedGeometry geometry)
    {
        if (!_canInstance || Instanced || _parts.Count == 0) return;
        Instanced = true;
        geometry.StaticFaceCount = StaticFaceCount;
        geometry.StaticNodeCount = StaticNodeCount;
        var transforms = new MovableTransform[_parts.Count];
        for (int i = 0; i < _parts.Count; i++)
        {
            var part = _parts[i];
            if (part.BaseNodes.Length > 0)
                Array.Copy(part.BaseNodes, 0, geometry.Nodes, part.FirstNode, part.BaseNodes.Length);
            var tr = new MovableTransform(part.FirstFace, part.BaseFaces.Length, part.FirstNode, part.NodeCount)
            {
                Visible = part.Visible
            };
            part.Transform = tr;
            transforms[i] = tr;
            UpdatePartTransform(part, _radius);
        }
        geometry.DynamicTransforms = transforms;
        int capacity = 16 + Math.Max(1, _parts.Count) * InstanceBytes;
        _rings = new byte[RingSlots][];
        _ringUpdates = new MeshBufferUpdate[RingSlots];
        for (int s = 0; s < RingSlots; s++)
        {
            _rings[s] = new byte[capacity];
            _ringUpdates[s] = new(0, [], 0, [], _rings[s]);
        }
        _fallbackNodeStart = geometry.Nodes.Length;
        PackInstances();
    }

    internal void BindChartBoxes(int partIndex, int firstBox, int endBox)
    {
        _parts[partIndex].FirstBox = firstBox;
        _parts[partIndex].EndBox = endBox;
    }

    internal void FinishChartBoxes(int totalNodeCount)
    {
        _fallbackNodeStart = totalNodeCount;
        PackInstances();
    }

    internal void DisableInstancing(BakedGeometry geometry)
    {
        if (!Instanced) return;
        Instanced = false;
        geometry.DynamicTransforms = null;
        geometry.StaticFaceCount = geometry.Triangles.Length;
        geometry.StaticNodeCount = geometry.Nodes.Length;
        _fallbackNodeStart = StaticNodeCount;
        foreach (var part in _parts)
        {
            part.Transform = null;
            if (!part.Visible)
            {
                if (part.Order.Length != 0)
                    Hide(geometry.Triangles.AsSpan(part.FirstFace, part.Order.Length), ref geometry.Nodes[part.FirstNode]);
                continue;
            }
            for (int i = 0; i < part.Surfaces.Length; i++)
                part.Surfaces[i] = part.Surfaces[i] with { Frame = part.LiveFrame, Pose = part.LivePose };
            part.LastUpdate = Refit(geometry, part);
        }
        _instanceBuffer = PackEmpty(StaticNodeCount);
    }

    internal GeodesicTriangle[] GpuTriangles(GeodesicTriangle[] cpuTriangles)
    {
        if (!Instanced) return cpuTriangles;
        bool anyHidden = false;
        foreach (var part in _parts)
            if (!part.Visible && part.BaseFaces.Length > 0) { anyHidden = true; break; }
        if (!anyHidden) return cpuTriangles;
        var gpu = (GeodesicTriangle[])cpuTriangles.Clone();
        foreach (var part in _parts)
            if (!part.Visible && part.BaseFaces.Length > 0)
                Array.Copy(part.BaseFaces, 0, gpu, part.FirstFace, part.BaseFaces.Length);
        return gpu;
    }

    internal void Refresh(Node root, BakedGeometry geometry, Func<Material?, SurfaceTag> resolve, Action<MeshBufferUpdate>? upload)
    {
        if (Instanced)
        {
            RefreshInstanced(root, geometry, resolve, upload);
            return;
        }
        foreach (var part in _parts)
        {
            var mesh = ResolveMesh(root, part);
            // The bake root is hidden even for visible gameplay geometry.
            // Match the baker's local mesh visibility policy.
            bool visible = mesh.Visible;
            if (!visible)
            {
                if (part.Visible && part.Order.Length != 0)
                {
                    var faces = geometry.Triangles.AsSpan(part.FirstFace, part.Order.Length);
                    Hide(faces, ref geometry.Nodes[part.FirstNode]);
                    part.LastUpdate = GlomeBuffers.PackUpdate(part.FirstFace, faces, part.FirstNode,
                        geometry.Nodes.AsSpan(part.FirstNode, 1));
                    upload?.Invoke(part.LastUpdate);
                }
                part.Visible = false;
                continue;
            }
            var (frame, pose) = GlomeChart.InheritedPose(mesh, geometry.Radius);
            bool changed = !part.Visible;
            part.Visible = true;
            part.LiveFrame = frame;
            part.LivePose = pose;
            for (int i = 0; i < part.Surfaces.Length; i++)
            {
                var s = part.Surfaces[i];
                var material = mesh.GetActiveMaterial(s.SurfaceIndex);
                var tag = resolve(material);
                if (mesh.IsInGroup(GlomeBaker.NonSolidGroup))
                    tag = tag with { Traversal = tag.Traversal | TraversalFlags.NonSolid };
                var standard = material as BaseMaterial3D;
                var scale = standard?.Uv1Scale ?? Godot.Vector3.One;
                var offset = standard?.Uv1Offset ?? Godot.Vector3.Zero;
                if (s.Pose == pose && s.Frame == frame && s.Tag == tag && s.UvScale == scale && s.UvOffset == offset) continue;
                part.Surfaces[i] = s with { Pose = pose, Frame = frame, Tag = tag, UvScale = scale, UvOffset = offset };
                changed = true;
            }
            if (!changed) continue;
            part.LastUpdate = Refit(geometry, part);
            upload?.Invoke(part.LastUpdate);
        }
    }

    private void RefreshInstanced(Node root, BakedGeometry geometry, Func<Material?, SurfaceTag> resolve, Action<MeshBufferUpdate>? upload)
    {
        bool instancesDirty = false;
        foreach (var part in _parts)
        {
            var mesh = ResolveMesh(root, part);
            bool visible = mesh.Visible;
            var tr = part.Transform!;
            if (!visible)
            {
                if (part.Visible)
                {
                    part.Visible = false;
                    tr.Visible = false;
                    if (part.BaseFaces.Length > 0)
                        geometry.Triangles.AsSpan(part.FirstFace, part.BaseFaces.Length).Fill(GeodesicTriangle.Hidden);
                    instancesDirty = true;
                }
                continue;
            }

            var (frame, pose) = GlomeChart.InheritedPose(mesh, geometry.Radius);
            bool wasVisible = part.Visible;
            bool poseChanged = !wasVisible || part.LiveFrame != frame || part.LivePose != pose;
            part.Visible = true;
            tr.Visible = true;
            part.LiveFrame = frame;
            part.LivePose = pose;

            bool materialChanged = false;
            for (int i = 0; i < part.Surfaces.Length; i++)
            {
                var s = part.Surfaces[i];
                var material = mesh.GetActiveMaterial(s.SurfaceIndex);
                if (ReferenceEquals(material, part.LastMaterials[i]) && wasVisible) continue;
                part.LastMaterials[i] = material;
                var tag = resolve(material);
                if (mesh.IsInGroup(GlomeBaker.NonSolidGroup))
                    tag = tag with { Traversal = tag.Traversal | TraversalFlags.NonSolid };
                var standard = material as BaseMaterial3D;
                var scale = standard?.Uv1Scale ?? Godot.Vector3.One;
                var offset = standard?.Uv1Offset ?? Godot.Vector3.Zero;
                if (s.Tag == tag && s.UvScale == scale && s.UvOffset == offset) continue;
                part.Surfaces[i] = s with { Tag = tag, UvScale = scale, UvOffset = offset };
                materialChanged = true;
            }

            if (materialChanged)
            {
                if (part.Project(geometry.Radius) != part.Order.Length)
                    throw new InvalidOperationException($"Rigid mesh {part.Path} changed topology.");
                for (int i = 0; i < part.BaseFaces.Length; i++)
                    part.BaseFaces[i] = part.Scratch[part.Order[i]];
                Array.Copy(part.BaseFaces, 0, geometry.Triangles, part.FirstFace, part.BaseFaces.Length);
                part.LastUpdate = GlomeBuffers.PackFacesUpdate(part.FirstFace, part.BaseFaces);
                upload?.Invoke(part.LastUpdate);
            }
            else if (!wasVisible && part.BaseFaces.Length > 0)
            {
                Array.Copy(part.BaseFaces, 0, geometry.Triangles, part.FirstFace, part.BaseFaces.Length);
            }

            if (poseChanged)
            {
                UpdatePartTransform(part, geometry.Radius);
                instancesDirty = true;
            }
        }

        if (instancesDirty)
        {
            var update = PackInstances();
            upload?.Invoke(update);
        }
    }

    private static MeshInstance3D ResolveMesh(Node root, Part part)
    {
        if (ReferenceEquals(part.CachedRoot, root) && part.CachedMesh != null && GodotObject.IsInstanceValid(part.CachedMesh))
            return part.CachedMesh;
        part.CachedRoot = root;
        return part.CachedMesh = root.GetNode<MeshInstance3D>(part.Path);
    }

    private static D4 ApplyDelta(S3Frame dst, in Transform3D d, S3Frame src, double r, D4 v)
    {
        double qx = v.Dot(src.Right), qy = v.Dot(src.Up), qz = v.Dot(src.Back), qw = v.Dot(src.P);
        var bx = d.Basis.X;
        var by = d.Basis.Y;
        var bz = d.Basis.Z;
        var o = d.Origin;
        double invR = 1.0 / r;
        double ux = bx.X * qx + by.X * qy + bz.X * qz + o.X * invR * qw;
        double uy = bx.Y * qx + by.Y * qy + bz.Y * qz + o.Y * invR * qw;
        double uz = bx.Z * qx + by.Z * qy + bz.Z * qz + o.Z * invR * qw;
        return dst.Right * ux + dst.Up * uy + dst.Back * uz + dst.P * qw;
    }

    private static void UpdatePartTransform(Part part, double radius)
    {
        var tr = part.Transform!;
        bool isRigid = part.LivePose == part.BasePose;
        bool isIdentity = isRigid && part.LiveFrame == part.BaseFrame;

        Transform3D delta = isRigid ? Transform3D.Identity : part.LivePose * part.BasePose.AffineInverse();
        Transform3D deltaInv = isRigid ? Transform3D.Identity : part.BasePose * part.LivePose.AffineInverse();

        if (isIdentity)
        {
            tr.SetColumns(D4.Right, D4.Up, D4.Back, D4.Pole, D4.Right, D4.Up, D4.Back, D4.Pole, isIdentity: true, isRigid: true);
        }
        else
        {
            tr.SetColumns(
                ApplyDelta(part.BaseFrame, in deltaInv, part.LiveFrame, radius, D4.Right),
                ApplyDelta(part.BaseFrame, in deltaInv, part.LiveFrame, radius, D4.Up),
                ApplyDelta(part.BaseFrame, in deltaInv, part.LiveFrame, radius, D4.Back),
                ApplyDelta(part.BaseFrame, in deltaInv, part.LiveFrame, radius, D4.Pole),
                ApplyDelta(part.LiveFrame, in delta, part.BaseFrame, radius, D4.Right),
                ApplyDelta(part.LiveFrame, in delta, part.BaseFrame, radius, D4.Up),
                ApplyDelta(part.LiveFrame, in delta, part.BaseFrame, radius, D4.Back),
                ApplyDelta(part.LiveFrame, in delta, part.BaseFrame, radius, D4.Pole),
                isIdentity: false,
                isRigid: isRigid);
        }

        if (part.LocalCorners.Length != 8)
        {
            tr.RootCenter = D4.Pole;
            tr.RootCosAlpha = -1;
            tr.RootSin2 = 1.01;
            tr.RootChord2 = 4.01;
            return;
        }

        Span<D4> worldCorners = stackalloc D4[8];
        D4 sum = default;
        for (int i = 0; i < 8; i++)
        {
            D4 c = isIdentity ? part.LocalCorners[i] : ApplyDelta(part.LiveFrame, in delta, part.BaseFrame, radius, part.LocalCorners[i]).Unit();
            worldCorners[i] = c;
            sum += c;
        }
        D4 center = sum.Length > 1e-12 ? sum.Unit() : worldCorners[0];
        double minDot = 1.0;
        for (int i = 0; i < 8; i++) minDot = Math.Min(minDot, center.Dot(worldCorners[i]));
        double alpha = Math.Acos(Math.Clamp(minDot, -1.0, 1.0)) + 1e-4;
        tr.RootCenter = center;
        if (alpha >= Math.PI * 0.49)
        {
            tr.RootCosAlpha = -1.0;
            tr.RootSin2 = 1.01;
            tr.RootChord2 = 4.01;
        }
        else
        {
            tr.RootCosAlpha = Math.Cos(alpha);
            double s = Math.Sin(alpha);
            double sh = Math.Sin(alpha * 0.5);
            tr.RootSin2 = s * s;
            tr.RootChord2 = 4.0 * sh * sh;
        }
    }

    private MeshBufferUpdate PackInstances()
    {
        int slot = _ringIndex++ & (RingSlots - 1);
        var buffer = _rings[slot];
        int active = 0;
        foreach (var part in _parts)
            if (part.Visible && part.EndBox > part.FirstBox) active++;

        int xformBaseVec4 = 2 * active;
        var header = new Vector4I(active, StaticFaceCount, xformBaseVec4, _fallbackNodeStart);
        MemoryMarshal.Write(buffer, in header);
        var vecs = MemoryMarshal.Cast<byte, Godot.Vector4>(buffer.AsSpan(16));
        int m = 0;
        foreach (var part in _parts)
        {
            if (!part.Visible || part.EndBox <= part.FirstBox) continue;
            var tr = part.Transform!;
            vecs[2 * m] = GlomeBuffers.Vec(tr.RootCenter);
            vecs[2 * m + 1] = new((float)tr.RootSin2, (float)tr.RootChord2,
                BitConverter.Int32BitsToSingle(part.FirstBox), BitConverter.Int32BitsToSingle(part.EndBox));
            int b = xformBaseVec4 + 9 * m;
            vecs[b + 0] = GlomeBuffers.Vec(tr.C0);
            vecs[b + 1] = GlomeBuffers.Vec(tr.C1);
            vecs[b + 2] = GlomeBuffers.Vec(tr.C2);
            vecs[b + 3] = GlomeBuffers.Vec(tr.C3);
            vecs[b + 4] = GlomeBuffers.Vec(tr.N0);
            vecs[b + 5] = GlomeBuffers.Vec(tr.N1);
            vecs[b + 6] = GlomeBuffers.Vec(tr.N2);
            vecs[b + 7] = GlomeBuffers.Vec(tr.N3);
            vecs[b + 8] = new(
                BitConverter.Int32BitsToSingle(part.LocalChart),
                BitConverter.Int32BitsToSingle(part.FirstFace),
                BitConverter.Int32BitsToSingle(part.FirstFace + part.BaseFaces.Length),
                0);
            m++;
        }
        _instanceBuffer = buffer;
        return _ringUpdates[slot];
    }

    private static void Hide(Span<GeodesicTriangle> faces, ref CapNode root)
    {
        faces.Fill(GeodesicTriangle.Hidden);
        root = root with { Cap = new(default, 1) };
    }

    internal static MeshBufferUpdate Refit(BakedGeometry geometry, Part part)
    {
        if (part.Project(geometry.Radius) != part.Order.Length)
            throw new InvalidOperationException($"Rigid mesh {part.Path} changed topology.");
        var faces = geometry.Triangles.AsSpan(part.FirstFace, part.Order.Length);
        for (int i = 0; i < faces.Length; i++) faces[i] = part.Scratch[part.Order[i]];
        var nodes = geometry.Nodes.AsSpan(part.FirstNode, part.NodeCount);
        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            var n = nodes[i];
            SphericalCap cap;
            if (n.Count == 0)
            {
                var left = nodes[i + 1];
                cap = SphericalCap.Merge(left.Cap, nodes[left.Escape - part.FirstNode].Cap);
            }
            else
            {
                var leaf = faces.Slice(n.First - part.FirstFace, n.Count);
                var centre = leaf[0].Cap.Center;
                double cosine = 1;
                foreach (var t in leaf)
                    cosine = Math.Min(cosine, Math.Min(centre.Dot(t.A.V), Math.Min(centre.Dot(t.B.V), centre.Dot(t.C.V))));
                cap = cosine > 0 ? new(centre, cosine - 2e-14) : SphericalCap.Full;
            }
            nodes[i] = n with { Cap = cap };
        }
        return GlomeBuffers.PackUpdate(part.FirstFace, faces, part.FirstNode, nodes);
    }

    // A prepared world's cached upload predates turns made on previous visits.
    internal void Restore(Action<MeshBufferUpdate> upload)
    {
        foreach (var part in _parts)
            if (part.LastUpdate is { } update) upload(update);
        if (Instanced)
            upload(new(0, [], 0, [], _instanceBuffer));
    }
}
