#nullable enable
using System;

namespace Glome.Core;

public enum HitKind { Miss, Ground, Triangle }
public readonly record struct RayHit(HitKind Kind, int Triangle, double T, D2 Uv);

internal sealed class MovableTransform(int firstFace, int faceCount, int firstNode, int nodeCount)
{
    internal readonly int FirstFace = firstFace, FaceCount = faceCount, FirstNode = firstNode, NodeCount = nodeCount;
    internal bool Visible;
    internal bool IsIdentity = true;
    internal bool IsRigid = true;
    internal D4 RootCenter;
    internal double RootCosAlpha = 1;
    internal double RootSin2, RootChord2;
    // Columns of T_inv (world -> baked local), N = (T_inv)^T (covector -> world), and T (baked -> world).
    internal D4 C0 = D4.Right, C1 = D4.Up, C2 = D4.Back, C3 = D4.Pole;
    internal D4 N0 = D4.Right, N1 = D4.Up, N2 = D4.Back, N3 = D4.Pole;
    internal D4 W0 = D4.Right, W1 = D4.Up, W2 = D4.Back, W3 = D4.Pole;

    internal bool ContainsFace(int index) => (uint)(index - FirstFace) < (uint)FaceCount;
    internal D4 ToLocal(D4 v) => IsIdentity ? v : C0 * v.X + C1 * v.Y + C2 * v.Z + C3 * v.W;
    internal D4 ToWorld(D4 v) => IsIdentity ? v : W0 * v.X + W1 * v.Y + W2 * v.Z + W3 * v.W;
    internal D4 NormalToWorld(D4 n) => IsIdentity ? n : N0 * n.X + N1 * n.Y + N2 * n.Z + N3 * n.W;

    internal void SetColumns(D4 c0, D4 c1, D4 c2, D4 c3, D4 w0, D4 w1, D4 w2, D4 w3, bool isIdentity, bool isRigid)
    {
        C0 = c0; C1 = c1; C2 = c2; C3 = c3;
        W0 = w0; W1 = w1; W2 = w2; W3 = w3;
        N0 = new(c0.X, c1.X, c2.X, c3.X);
        N1 = new(c0.Y, c1.Y, c2.Y, c3.Y);
        N2 = new(c0.Z, c1.Z, c2.Z, c3.Z);
        N3 = new(c0.W, c1.W, c2.W, c3.W);
        IsIdentity = isIdentity;
        IsRigid = isRigid;
    }
}

public sealed class BakedGeometry(double radius, GeodesicTriangle[] triangles, CapNode[] nodes,
                                  bool equatorialGroundEnabled = true, Func<int, D2, bool>? covers = null,
                                  D2? groundUvScale = null, D2 groundUvOffset = default, int cutoutGround = -1,
                                  Predicate<D4>? groundMask = null, S3Ground ground = default)
{
    private readonly Func<D4, D2, bool>? _coversGround = GroundCoverage(groundMask, cutoutGround, covers);
    private readonly double _traceLimit = equatorialGroundEnabled && ground.Kind == GroundKind.Equator &&
        groundMask is null && cutoutGround < 0 ? Math.PI : Math.Tau;

    private static Func<D4, D2, bool>? GroundCoverage(Predicate<D4>? mask, int material, Func<int, D2, bool>? coverage)
    {
        if (material < 0 || coverage is null) return mask is null ? null : (point, _) => mask(point);
        return (point, uv) => (mask is null || mask(point)) && coverage(material, uv);
    }

    public const double RayStart = 0.00001;
    public double Radius { get; } = radius;
    public GeodesicTriangle[] Triangles { get; } = triangles;
    public CapNode[] Nodes { get; } = nodes;
    public bool EquatorialGroundEnabled { get; } = equatorialGroundEnabled;
    public S3Ground Ground { get; } = ground;
    public bool GroundEnabled => EquatorialGroundEnabled;
    internal int StaticFaceCount { get; set; } = triangles.Length;
    internal int StaticNodeCount { get; set; } = nodes.Length;
    internal MovableTransform[]? DynamicTransforms { get; set; }

    internal MovableTransform? FindTransform(int triangle)
    {
        var transforms = DynamicTransforms;
        if (transforms is null || triangle < StaticFaceCount) return null;
        foreach (var tr in transforms)
            if (tr.ContainsFace(triangle)) return tr;
        return null;
    }

    internal bool WorldVertices(int triangle, out D4 a, out D4 b, out D4 c, out MovableTransform? transform)
    {
        var tri = Triangles[triangle];
        transform = FindTransform(triangle);
        if (transform is null)
        {
            a = tri.A.V; b = tri.B.V; c = tri.C.V;
            return true;
        }
        if (!transform.Visible)
        {
            a = b = c = default;
            return false;
        }
        if (transform.IsIdentity)
        {
            a = tri.A.V; b = tri.B.V; c = tri.C.V;
            return true;
        }
        a = transform.ToWorld(tri.A.V).Unit();
        b = transform.ToWorld(tri.B.V).Unit();
        c = transform.ToWorld(tri.C.V).Unit();
        return true;
    }

    internal D4 NormalOf(int triangle)
    {
        var plane = Triangles[triangle].Plane;
        var tr = FindTransform(triangle);
        return tr is null || tr.IsIdentity ? plane : tr.NormalToWorld(plane).Unit();
    }

    internal ArcRay? Reflect(int triangle, ArcRay ray, double t)
    {
        var tri = Triangles[triangle];
        var tr = FindTransform(triangle);
        if (tr is null || tr.IsIdentity) return tri.Reflect(ray, t);
        var strike = ray.At(t);
        var xLoc = tr.ToLocal(strike);
        D4 n = tr.NormalToWorld(tri.A.Normal).Unit() * (tri.Dual0.Dot(xLoc) / tri.A.K)
             + tr.NormalToWorld(tri.B.Normal).Unit() * (tri.Dual1.Dot(xLoc) / tri.B.K)
             + tr.NormalToWorld(tri.C.Normal).Unit() * (tri.Dual2.Dot(xLoc) / tri.C.K);
        n = n.Reject(strike);
        double length = n.Length;
        if (length <= 1e-15) return null;
        n /= length;
        D4 incoming = ray.Tangent(t);
        D4 plane = tr.NormalToWorld(tri.Plane).Unit();
        D4 front = plane.Dot(n) < 0 ? -plane : plane;
        double incidence = n.Dot(incoming);
        return front.Dot(incoming) < 0 && incidence < 0
            ? new(strike, (incoming - n * (2 * incidence)).Unit()) : null;
    }

    public RayHit Trace(ArcRay ray, bool bruteForce = false, double lo = RayStart, double? hi = null,
                        int ignoredTriangle = -1, Predicate<GeodesicTriangle>? filter = null, bool includeEquator = true) =>
        Trace(ray, null, bruteForce, lo, hi, ignoredTriangle, filter, includeEquator);

    internal RayHit Trace(ArcRay ray, Predicate<int>? excludeHit, bool bruteForce = false, double lo = RayStart,
                          double? hi = null, int ignoredTriangle = -1, Predicate<GeodesicTriangle>? filter = null,
                          bool includeEquator = true)
    {
        double end = hi ?? (includeEquator ? _traceLimit : Math.Tau);
        var hit = new RayHit(HitKind.Miss, -1, end, default);
        if (GroundEnabled && includeEquator)
        {
            Span<double> roots = stackalloc double[4];
            int count = Ground.Crossings(ray, lo, end, roots);
            var scale = groundUvScale ?? new D2(0.25, 0.25);
            foreach (var t in roots[..count])
            {
                D4 x = ray.At(t);
                var coord = Ground.Coordinates(x);
                var uv = new D2(coord.X * Radius * scale.X, coord.Y * Radius * scale.Y) + groundUvOffset;
                if (_coversGround != null && !_coversGround(x, uv)) continue;
                hit = new(HitKind.Ground, -1, t, uv);
                break;
            }
        }
        void Visit(int index, D4 lp, D4 ld)
        {
            if (index == ignoredTriangle || (filter != null && !filter(Triangles[index]))) return;
            var tri = Triangles[index];
            if (tri.IntersectLocal(lp, ld, lo, hit.T, out double t, out var uv) &&
                (excludeHit == null || !excludeHit(index)) &&
                ((tri.Traversal & TraversalFlags.Cutout) == 0 || covers == null || covers(tri.Material, uv)) &&
                (t < hit.T || hit.Kind != HitKind.Triangle || index < hit.Triangle))
                hit = new(HitKind.Triangle, index, t, uv);
        }
        var transforms = DynamicTransforms;
        if (transforms is null)
        {
            if (bruteForce)
            {
                for (int i = 0; i < Triangles.Length; i++) Visit(i, ray.P, ray.D);
            }
            else
            {
                for (int i = 0; i < Nodes.Length;)
                {
                    var node = Nodes[i];
                    if (!node.Cap.Intersects(ray, lo, hit.T)) { i = node.Escape; continue; }
                    for (int j = 0; j < node.Count; j++) Visit(node.First + j, ray.P, ray.D);
                    i++;
                }
            }
            return hit;
        }
        if (bruteForce)
        {
            for (int i = 0; i < StaticFaceCount; i++) Visit(i, ray.P, ray.D);
            foreach (var tr in transforms)
            {
                if (!tr.Visible) continue;
                D4 lp = tr.ToLocal(ray.P), ld = tr.ToLocal(ray.D);
                int stop = tr.FirstFace + tr.FaceCount;
                for (int i = tr.FirstFace; i < stop; i++) Visit(i, lp, ld);
            }
            return hit;
        }
        for (int i = 0; i < StaticNodeCount;)
        {
            var node = Nodes[i];
            if (!node.Cap.Intersects(ray, lo, hit.T)) { i = node.Escape; continue; }
            for (int j = 0; j < node.Count; j++) Visit(node.First + j, ray.P, ray.D);
            i++;
        }
        foreach (var tr in transforms)
        {
            if (!tr.Visible || !new SphericalCap(tr.RootCenter, tr.RootCosAlpha).Intersects(ray, lo, hit.T)) continue;
            D4 lp = tr.ToLocal(ray.P), ld = tr.ToLocal(ray.D);
            int stopNode = tr.FirstNode + tr.NodeCount;
            if (tr.IsRigid)
            {
                var localRay = new ArcRay(lp, ld);
                for (int i = tr.FirstNode; i < stopNode;)
                {
                    var node = Nodes[i];
                    if (!node.Cap.Intersects(localRay, lo, hit.T)) { i = node.Escape; continue; }
                    for (int j = 0; j < node.Count; j++) Visit(node.First + j, lp, ld);
                    i++;
                }
            }
            else
            {
                // Orthonormalize span(lp, ld) for a conservative full-circle cap filter.
                D4 u = lp.Unit();
                D4 vRem = ld - u * ld.Dot(u);
                double vLen = vRem.Length;
                D4 v = vLen > 1e-12 ? vRem / vLen : default;
                for (int i = tr.FirstNode; i < stopNode;)
                {
                    var node = Nodes[i];
                    double k = node.Cap.CosAlpha;
                    if (k > 0 && vLen > 1e-12)
                    {
                        double pu = node.Cap.Center.Dot(u), pv = node.Cap.Center.Dot(v);
                        if (pu * pu + pv * pv < k * k - 1e-11) { i = node.Escape; continue; }
                    }
                    for (int j = 0; j < node.Count; j++) Visit(node.First + j, lp, ld);
                    i++;
                }
            }
        }
        return hit;
    }
}
