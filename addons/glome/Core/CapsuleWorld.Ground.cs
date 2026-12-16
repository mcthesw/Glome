#nullable enable
using System;

namespace Glome.Core;

public sealed partial class CapsuleWorld
{
    // On either coordinate circle a proxy plane has the form
    // a cos(t) + b sin(t) + c. Test the shortest exit along each circle,
    // keeping both end caps clear and preserving the sole's height.
    private bool TorusExit(S3Frame sole, S3Capsule shape, ProxyBoundary solid, out S3Frame clear)
    {
        clear = sole;
        var xy = S3Ground.XY(sole.P);
        var zw = sole.P - xy;
        if (xy.Length < 1e-12 || zw.Length < 1e-12) return false;
        var u = xy.Unit();
        var v = zw.Unit();
        var spine = AxisSegment.At(shape.Eye(sole, Radius), shape.AxisLength / Radius);
        double limit = Math.Sin((shape.Radius + Skin) / Radius);
        double best = double.PositiveInfinity;
        D4 direction = default;
        void Along(D4 plane, D4 circle, D4 fixedAxis, D4 tangent)
        {
            double a = plane.Dot(circle), b = plane.Dot(tangent), c = plane.Dot(fixedAxis);
            double Required(D4 p) => (limit - c * fixedAxis.Dot(p)) / circle.Dot(p);
            if (circle.Dot(spine.Head) <= 0 || circle.Dot(spine.Base) <= 0) return;
            double needed = Math.Max(Required(spine.Head), Required(spine.Base));
            double amplitude = double.Hypot(a, b);
            if (needed <= a || needed > amplitude || amplitude < 1e-14) return;
            double angle = Math.Atan2(Math.Abs(b), a) - Math.Acos(Math.Clamp(needed / amplitude, -1, 1));
            double arc = angle * circle.Dot(sole.P);
            if (arc <= 0 || arc >= best) return;
            best = arc;
            direction = b < 0 ? -tangent : tangent;
        }
        foreach (var plane in solid.Faces)
        {
            Along(plane, u, v, new(u.Y, -u.X, 0, 0));
            Along(plane, v, u, new(0, 0, v.W, -v.Z));
        }
        if (direction == default) return false;
        clear = Ground.Advance(sole, direction, best);
        return true;
    }

    // Unlike a great plane, a small sphere or torus can enter and leave a
    // sweep with both endpoints on the clear side. Solve both offsets.
    private bool SweepGround(AxisSegment a, AxisSegment b, double rho, double speedBound,
        D4 up, bool floorOnly, bool nextEntry, out CapsuleHit result)
    {
        CapsuleHit best = default;
        bool found = false;
        void Contact(double t, D4 axis, double side, double penetration)
        {
            if (found && t >= best.Fraction) return;
            var point = Ground.Project(axis);
            if (_coversGround != null && !_coversGround(point)) return;
            var walk = Ground.Normal(point);
            var normal = Ground.Normal(axis) * side;
            if (floorOnly && (walk.Dot(up) < .55 || normal.Dot(up) < .05)) return;
            best = new(t, point, normal, walk, -1, 0, Math.Max(0, penetration * Radius));
            found = true;
        }

        void EndCap(D4 from, D4 to)
        {
            double arc = from.AngleTo(to);
            if (arc < 1e-14) return;
            var ray = new ArcRay(from, to.Reject(from).Unit());
            Span<double> roots = stackalloc double[4];
            for (int side = -1; side <= 1; side += 2)
            {
                int n = Ground.Crossings(ray, 0, arc, roots, side * rho);
                foreach (var t in roots[..n])
                {
                    var axis = ray.At(t);
                    if (side * Ground.Normal(axis).Dot(ray.Tangent(t)) >= -1e-12) continue;
                    // Capsule queries interpolate normalized chords, not angles.
                    double u = Math.Sin(t) / (Math.Sin(t) + Math.Sin(arc - t));
                    Contact(u, axis, side, 0);
                }
            }
        }

        EndCap(a.Head, b.Head);
        if (a.Head != a.Base) EndCap(a.Base, b.Base);
        if (!nextEntry)
        {
            // A tilted spine can touch between the caps. Signed normal
            // distance is 1-Lipschitz, so only advance through certified gaps.
            double t = 0, tolerance = Skin / Radius;
            for (int i = 0; i < 48 && t <= (found ? best.Fraction : 1); i++)
            {
                var spine = t == 0 ? a : a.Toward(b, t);
                var (axis, height) = NearestGround(spine);
                double gap = Math.Abs(height) - rho;
                if (gap <= tolerance)
                {
                    double side = Math.CopySign(1, height);
                    // A resting cap can be a few ulps inside its offset. Its
                    // entry root is then just behind the start of a down probe.
                    var travel = axis == spine.Head ? b.Head - a.Head : b.Base - a.Base;
                    bool inward = side * Ground.Normal(axis).Dot(travel) < -1e-13;
                    if (gap < -tolerance || t == 0 && inward || t > 0 && axis != spine.Head && axis != spine.Base)
                        Contact(t, axis, side, -gap);
                    break;
                }
                if (a.Head == a.Base || speedBound < 1e-14) break;
                t += gap / speedBound;
            }
        }
        result = best;
        return found;
    }

    private (D4 Axis, double Height) NearestGround(AxisSegment spine)
    {
        var (p, q) = spine;
        double hp = Ground.HeightAngle(p);
        if (p == q) return (p, hp);
        double hq = Ground.HeightAngle(q);
        double arc = p.AngleTo(q);
        if (arc < 1e-13) return (p, hp);
        var d = q.Reject(p).Unit();
        var ray = new ArcRay(p, d);
        Span<double> roots = stackalloc double[4];
        if (Ground.Crossings(ray, 0, arc, roots) > 0)
            return (ray.At(roots[0]), Math.CopySign(0, hp + hq));
        var nearest = Math.Abs(hp) < Math.Abs(hq) ? (p, hp) : (q, hq);
        // Stationary heights solve the derivative of the same harmonic as
        // the ray intersection, including both extrema on a torus.
        var x = S3Ground.XY(p);
        var y = S3Ground.XY(d);
        double first = Ground.IsTorus
            ? .5 * ArcRay.FirstRoot(2 * x.Dot(y), y.Dot(y) - x.Dot(x), 0)
            : ArcRay.FirstRoot(d.Y, -p.Y, 0);
        for (double t = first; t < arc; t += Ground.IsTorus ? Math.PI / 2 : Math.PI)
        {
            var at = ray.At(t);
            double h = Ground.HeightAngle(at);
            if (Math.Abs(h) < Math.Abs(nearest.Item2)) nearest = (at, h);
        }
        return nearest;
    }
}
