#nullable enable
using System;

namespace Glome.Core;

// A geodesic segment dilated by a metric ball. Poses refer to the upper
// sphere centre (normally the physical eye), regardless of player look.
public readonly record struct S3Capsule(double Radius, double AxisLength)
{
    public S3Frame Sole(S3Frame eye, double worldRadius) =>
        eye.Travel(-eye.Up, (AxisLength + Radius) / worldRadius);

    public S3Frame Eye(S3Frame sole, double worldRadius) =>
        sole.Travel(sole.Up, (AxisLength + Radius) / worldRadius);
}

public readonly record struct CapsuleHit(double Fraction, D4 Point, D4 Normal,
    D4 WalkableNormal, int SurfaceId, int Region, double Penetration, bool SmoothShaft = false)
{
    public bool Walkable => WalkableNormal != default;
}

public readonly record struct CollisionFace(GeodesicTriangle Triangle, bool Walkable, bool SmoothShaft = false,
    bool GroundBoundary = false)
{
    internal D4 EdgeA { get; } = -Triangle.Dual0.Unit();
    internal D4 EdgeB { get; } = -Triangle.Dual1.Unit();
    internal D4 EdgeC { get; } = -Triangle.Dual2.Unit();
}

internal readonly record struct AxisSegment(D4 Head, D4 Base)
{
    internal static AxisSegment At(S3Frame pose, double axisAngle) =>
        new(pose.P, new ArcRay(pose.P, -pose.Up).At(axisAngle));

    // Normalized chords stay in the short geodesic segment and in every
    // supporting hemisphere containing both endpoints.
    internal AxisSegment Toward(AxisSegment end, double t) =>
        new((Head + (end.Head - Head) * t).Unit(), (Base + (end.Base - Base) * t).Unit());
}

// Closest interior-axis witness on a finite spherical polygon boundary.
internal struct AxisEdgeSearch(AxisSegment axis)
{
    private readonly D4 _head = axis.Head, _along = axis.Base.Reject(axis.Head).Unit();
    private double _best;
    internal D4 Point { get; private set; }

    private void Corner(D4 q, double end)
    {
        double a = _head.Dot(q), b = _along.Dot(q);
        if (a <= 0 || b <= 0 || b >= end * a) return;
        double score = a*a + b*b;
        if (score > _best) (_best, Point) = (score, (_head*a + _along*b).Unit());
    }

    internal void Test(D4 a, D4 b, D4 along, D4 reverse)
    {
        double end = _along.Dot(axis.Base) / _head.Dot(axis.Base);
        if (end <= 0) return;
        Corner(a, end);
        Corner(b, end);
        // Maximize the squared projection onto the edge's great circle.
        // The stationary direction is the principal eigenvector of this
        // two-dimensional quadratic form in the axis basis.
        double x = _head.Dot(a), y = _head.Dot(along);
        double u = _along.Dot(a), v = _along.Dot(along);
        double cross = x*u + y*v;
        if (cross <= 0) return;
        double diff = x*x + y*y - u*u - v*v;
        double root = Math.Sqrt(diff*diff + 4*cross*cross);
        double t = diff >= 0 ? 2*cross/(root+diff) : (root-diff)/(2*cross);
        if (t >= end) return;
        var p = (_head + _along*t).Unit();
        if (p.Dot(along) <= 0 || p.Dot(reverse) <= 0) return;
        double ea = p.Dot(a), eb = p.Dot(along);
        double score = ea*ea + eb*eb;
        if (score > _best) (_best, Point) = (score, p);
    }
}

public static class FrameTransport
{
    public static S3Frame At(this S3Frame frame, D4 point)
    {
        // Closed form of parallel transport along the short geodesic.
        double denominator = 1 + frame.P.Dot(point);
        if (denominator < 1e-12) throw new ArgumentException("Ambiguous antipodal transport.", nameof(point));
        var correction = (frame.P + point) / denominator;
        return new(frame.Right - correction * frame.Right.Dot(point),
                   frame.Up - correction * frame.Up.Dot(point),
                   frame.Back - correction * frame.Back.Dot(point), point);
    }

    // Rotate in the local three-dimensional tangent space, retaining twist.
    public static S3Frame AlignUp(this S3Frame frame, D4 target, double limit = Math.PI)
    {
        target = target.Reject(frame.P).Unit();
        double cos = Math.Clamp(frame.Up.Dot(target), -1, 1);
        var across = target - frame.Up * cos;
        double sin = across.Length;
        if (sin < 1e-12 && cos > 0) return frame;
        across = sin < 1e-12 ? -frame.Right : across / sin;
        var (s, c) = Math.SinCos(Math.Min(limit, Math.Atan2(sin, cos)));
        var up = frame.Up * c + across * s;
        var delta = across * (c - 1) - frame.Up * s;
        return new(frame.Right + delta * frame.Right.Dot(across), up,
                   frame.Back + delta * frame.Back.Dot(across), frame.P);
    }
}
