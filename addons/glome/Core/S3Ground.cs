#nullable enable
using System;

namespace Glome.Core;

public enum GroundKind { Equator, SmallSphere, ProductTorus }

// A level set on the unit S³. For a sphere the split is Y | XZW, for a
// product of circles it is XY | ZW. Positive height always increases Angle.
public readonly record struct S3Ground
{
    public GroundKind Kind { get; }
    public double Angle { get; }
    public double Sin { get; }
    private readonly double _cos;
    public double Cos => Kind == GroundKind.Equator ? 1 : _cos;
    public static S3Ground Equator => default;
    public bool IsTorus => Kind == GroundKind.ProductTorus;
    public double MinHeightAngle => (IsTorus ? 0 : -Math.PI / 2) - Angle;
    public double MaxHeightAngle => Math.PI / 2 - Angle;

    private S3Ground(GroundKind kind, double angle)
    {
        Kind = kind;
        Angle = angle;
        (Sin, _cos) = Math.SinCos(angle);
    }

    public static S3Ground SmallSphere(double latitude)
    {
        if (!(Math.Abs(latitude) < Math.PI / 2)) throw new ArgumentOutOfRangeException(nameof(latitude));
        return latitude == 0 ? Equator : new(GroundKind.SmallSphere, latitude);
    }

    // Ratio of physical circle radii R sin(angle) / R cos(angle). One is Clifford.
    public static S3Ground ProductTorus(double radiusRatio = 1)
    {
        if (!(radiusRatio > 0 && Math.Atan(radiusRatio) < Math.PI / 2))
            throw new ArgumentOutOfRangeException(nameof(radiusRatio));
        return new(GroundKind.ProductTorus, Math.Atan(radiusRatio));
    }

    internal static D4 XY(D4 p) => new(p.X, p.Y, 0, 0);
    private static D4 UnitOr(D4 v, D4 alternate) => v.Length > 1e-12 ? v.Unit() : alternate;

    public double HeightAngle(D4 p) => IsTorus
        ? Math.Atan2(double.Hypot(p.X, p.Y), double.Hypot(p.Z, p.W)) - Angle
        : Math.Asin(Math.Clamp(p.Y, -1, 1)) - Angle;

    // At a focal circle or pole the nearest point is ambiguous. Choose the
    // origin meridian deterministically, including for a newly created camera.
    public D4 Project(D4 p)
    {
        var a = IsTorus ? XY(p) : D4.Up * p.Y;
        return (IsTorus ? UnitOr(a, D4.Up) : D4.Up) * Sin + UnitOr(p - a, D4.Pole) * Cos;
    }

    public D4 Normal(D4 p)
    {
        if (!IsTorus) return UnitOr(D4.Up.Reject(p), p.Y < 0 ? D4.Pole : -D4.Pole);
        var a = XY(p);
        var b = p - a;
        return UnitOr(a, D4.Up) * b.Length - UnitOr(b, D4.Pole) * a.Length;
    }

    public S3Frame FootFrame(S3Frame pose)
    {
        var p = Project(pose.P);
        var up = Normal(p);
        var back = pose.Back.Reject(p).Reject(up);
        if (back.Length < 1e-10) back = -D4.Hodge(pose.Right, up, p);
        if (back.Length < 1e-10) back = pose.Up.Reject(p).Reject(up);
        back = back.Unit();
        return new(-D4.Hodge(up, back, p), up, back, p);
    }

    // Intrinsic geodesic and parallel transport on the current height level.
    // An ambient great circle would leave either of the non-equatorial levels.
    public S3Frame Advance(S3Frame frame, D4 direction, double arc)
    {
        if (Kind == GroundKind.Equator && frame.P.Y == 0) return frame.Travel(direction, arc);
        if (IsTorus)
        {
            var a = XY(frame.P);
            var b = frame.P - a;
            var (su, cu) = Math.SinCos(arc * direction.Dot(new(a.Y, -a.X, 0, 0)) / Math.Max(1e-24, a.Dot(a)));
            var (sv, cv) = Math.SinCos(arc * direction.Dot(new(0, 0, b.W, -b.Z)) / Math.Max(1e-24, b.Dot(b)));
            D4 Rotate(D4 v) => new(v.X*cu + v.Y*su, v.Y*cu - v.X*su, v.Z*cv + v.W*sv, v.W*cv - v.Z*sv);
            return new(Rotate(frame.Right), Rotate(frame.Up), Rotate(frame.Back), Rotate(frame.P));
        }
        var horizontal = frame.P.Reject(D4.Up);
        var radius = horizontal.Length;
        if (radius < 1e-12) return frame;
        var path = new ArcRay(horizontal / radius, direction);
        double angle = arc / radius;
        var p = path.At(angle) * radius + D4.Up * frame.P.Y;
        var delta = path.Tangent(angle) - direction;
        return new(frame.Right + delta * frame.Right.Dot(direction), Normal(p),
            frame.Back + delta * frame.Back.Dot(direction), p);
    }

    // Canonical +pi at the branch cut, including negative zero. Match the
    // float shader within the rounding error of a full-turn endpoint.
    private static double Longitude(double s, double c) =>
        c < 0 && Math.Abs(s) <= 3e-7 ? Math.PI : Math.Atan2(s, c);

    public D2 Coordinates(D4 p) => IsTorus
        ? new(Longitude(p.X, p.Y) * Sin, Longitude(p.Z, p.W) * Cos)
        : new(p.X, p.Z);

    // At most four distinct crossings in one circuit. The same solver handles
    // a sphere centre's two parallel contact levels at +/- body radius.
    internal int Crossings(ArcRay ray, double lo, double hi, Span<double> roots, double offset = 0)
    {
        if (hi < lo || offset < MinHeightAngle || offset > MaxHeightAngle) return 0;
        if (Kind == GroundKind.Equator && offset == 0)
        {
            double t = ArcRay.FirstRoot(ray.P.Y, ray.D.Y, lo);
            if (!double.IsFinite(t) || t > hi) return 0;
            roots[0] = t;
            if (t + Math.PI > hi) return 1;
            roots[1] = t + Math.PI;
            return 2;
        }

        // A cos(k t) + B sin(k t) = C. Squaring the XY radius gives k = 2.
        double a = ray.P.Y, b = ray.D.Y, c = offset == 0 ? Sin : Math.Sin(Angle + offset);
        int k = IsTorus ? 2 : 1;
        if (IsTorus)
        {
            var p = XY(ray.P);
            var d = XY(ray.D);
            a = .5 * (p.Dot(p) - d.Dot(d));
            b = p.Dot(d);
            c = c*c - .5 * (p.Dot(p) + d.Dot(d));
        }
        double amplitude = double.Hypot(a, b);
        const double eps = 4e-15;
        if (amplitude < eps || Math.Abs(c) > amplitude + eps) return 0;
        double phase = Math.Atan2(b, a);
        bool tangent = amplitude - Math.Abs(c) <= eps;
        double delta = tangent ? (c < 0 ? Math.PI : 0) : Math.Acos(c / amplitude);
        double period = Math.Tau / k;
        double Next(double t) => t + Math.Ceiling((lo - t - eps) / period) * period;
        double first = Next((phase - delta) / k), second = Next((phase + delta) / k);
        if (first > second) (first, second) = (second, first);
        int count = 0;
        for (int i = 0; i < k && first <= hi + eps; i++, first += period, second += period)
        {
            roots[count++] = Math.Clamp(first, lo, hi);
            if (!tangent && second <= hi + eps) roots[count++] = Math.Clamp(second, lo, hi);
        }
        return count;
    }
}
