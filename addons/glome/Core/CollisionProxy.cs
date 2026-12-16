#nullable enable
using System;

namespace Glome.Core;

public enum ProxyShape { Box, Cylinder }

// XYZ are the linear coefficients of each inverse affine row, W is its translation.
// The final two fields retain the affine authoring metadata.
public readonly record struct ProxyTransform(D4 InverseX, D4 InverseY, D4 InverseZ,
                                             D4 AxisLengths, double OriginDistance);

public sealed class CollisionProxy
{
    private readonly D4 _pole, _x, _y, _z, _half;
    private readonly bool _round;
    private readonly double _radius;

    private readonly ProxyBoundary _solid;

    internal bool WalkableTop { get; }

    public CollisionProxy(S3Frame chart, double radius, ProxyTransform transform,
                          D4 halfExtents, ProxyShape shape, bool walkableTop = false)
        : this(chart, radius, transform, halfExtents, shape, walkableTop, D4.Pole) { }

    // Homogeneous denominator in chart coordinates; changing gnomonic chart
    // changes all four inverse rows, even for a locally affine authored box.
    internal CollisionProxy(S3Frame chart, double radius, ProxyTransform transform,
        D4 halfExtents, ProxyShape shape, bool walkableTop, D4 denominator)
    {
        _radius = radius;
        WalkableTop = walkableTop;
        D4 Axis(D4 row) => chart.Local(row.X, row.Y, row.Z) * radius + chart.P * row.W;
        _pole = Axis(denominator);
        _x = Axis(transform.InverseX);
        _y = Axis(transform.InverseY);
        _z = Axis(transform.InverseZ);
        _half = halfExtents;
        _round = shape == ProxyShape.Cylinder;
        _solid = new(_pole, _x, _y, _z, _half, _round);
    }

    internal ProxyBoundary Solid => _solid;

    // Intersect the vertical great circle q cos(h/R) + U sin(h/R) with the
    // homogeneous top plane, then clip the strike against the finite chart box.
    internal bool TopHeight(D4 ground, D4 up, out double metres)
    {
        D4 plane = _y - _pole * _half.Y;
        metres = 0;
        double vertical = plane.Dot(up);
        if (vertical <= 0 || _pole.Dot(ground) <= 0) return false;
        double angle = Math.Atan2(-plane.Dot(ground), vertical);
        metres = angle * _radius;
        D4 strike = ground * Math.Cos(angle) + up * Math.Sin(angle);
        double w = _pole.Dot(strike);
        if (_round) return w > 0 && double.Hypot(_x.Dot(strike)/_half.X, _z.Dot(strike)/_half.Z) <= w + 1e-12;
        return w > 0 && Math.Abs(_x.Dot(strike)) <= (_half.X + 1e-6) * w
            && Math.Abs(_z.Dot(strike)) <= (_half.Z + 1e-6) * w;
    }
}

// Finite solid delimited by outward unit hemisphere normals. The first pair
// bounds elevation and the remaining planes clip the footprint.
public sealed class ConvexDeck(D4[] boundaries)
{
    private readonly D4[] planes = (D4[])boundaries.Clone();

    internal System.Collections.Generic.IEnumerable<CollisionFace> Faces()
    {
        // Three supporting great planes meet at each vertex. The opposing
        // planes select the correct hemisphere of their intersection.
        bool TryCorner(int y, int x, int z, out D4 corner)
        {
            var raw = D4.Hodge(planes[y], planes[x], planes[z]);
            double length = raw.Length;
            if (!double.IsFinite(length) || length <= 1e-12) { corner = default; return false; }
            var p = raw / length;
            double opposing = planes[y ^ 1].Dot(p) + planes[x ^ 1].Dot(p) + planes[z ^ 1].Dot(p);
            corner = opposing <= 0 ? p : -p;
            return true;
        }
        for (int face = 0; face < 6; face++)
        {
            var n = planes[face];
            bool TryVertex(int a, int b, out ChartVertex vertex)
            {
                D4 c;
                bool ok = face switch
                {
                    < 2 => TryCorner(face, 2 + a, 4 + b, out c),
                    < 4 => TryCorner(a, face, 4 + b, out c),
                    _ => TryCorner(a, 2 + b, face, out c)
                };
                vertex = ok ? new(c, 1, default, n) : default;
                return ok;
            }
            if (!TryVertex(0, 0, out var p) || !TryVertex(1, 0, out var q) ||
                !TryVertex(1, 1, out var s) || !TryVertex(0, 1, out var t))
                continue;
            if (GeodesicTriangle.TryCreate(p, q, s, 0, 0, TraversalFlags.TwoSided) is { } first)
                yield return new(first, face == 0);
            if (GeodesicTriangle.TryCreate(p, s, t, 0, 0, TraversalFlags.TwoSided) is { } second)
                yield return new(second, face == 0);
        }
    }

    public ReadOnlySpan<D4> Planes => planes;

    public bool Support(D4 ground, double radius, out double metres) => Support(ground, D4.Up, radius, out metres);

    public bool Support(D4 ground, D4 up, double radius, out double metres)
    {
        var top = planes[0];
        double vertical = top.Dot(up);
        if (Math.Abs(vertical) <= 1e-12 && Math.Abs(top.Dot(ground)) <= 1e-12) { metres = 0; return false; }
        double angle = Math.Atan2(-top.Dot(ground), vertical);
        metres = radius * angle;
        var strike = ground * Math.Cos(angle) + up * Math.Sin(angle);
        foreach (var plane in planes)
            if (plane.Dot(strike) > 1e-10) return false;
        return true;
    }
}
