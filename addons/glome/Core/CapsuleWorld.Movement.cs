#nullable enable
using System;

namespace Glome.Core;

public sealed partial class CapsuleWorld
{
    // A projectile asks for the next entry, even when released from within a
    // fixture. Return geodesic angle; the capsule solver interpolates chords.
    public bool SweepSphere(ArcRay ray, double arc, double bodyRadius, out double first, out D4 normal)
    {
        var basis = ray.P.W < -.5 ? S3Frame.Identity.Travel(D4.Right, Math.PI) : S3Frame.Identity;
        var start = basis.At(ray.P);
        int count = Math.Max(1, (int)Math.Ceiling(arc / .35));
        for (int i = 0; i < count; i++)
        {
            double offset = arc * i / count;
            double span = arc / count;
            var end = start.Travel(ray.Tangent(offset), span);
            if (Query(new(bodyRadius, 0), start, end, false, out var hit, nextEntry: true))
            {
                var centre = (start.P * (1 - hit.Fraction) + end.P * hit.Fraction).Unit();
                first = offset + start.P.AngleTo(centre);
                normal = hit.Normal;
                return true;
            }
            start = end;
        }
        first = arc;
        normal = default;
        return false;
    }

    // Intersect a vertical meridian with finite walkable geometry. Exact point
    // support is also used by spawn placement and authored route diagnostics.
    public double SupportHeight(D4 ground, double ceiling)
    {
        double highest = GroundEnabled && ceiling >= 0 && (_coversGround?.Invoke(ground) ?? true)
            ? 0 : double.NegativeInfinity;
        if (!HasElevation) return highest;
        var ray = new ArcRay(ground, Ground.Kind == GroundKind.Equator ? D4.Up : Ground.Normal(ground));
        double lo = double.IsFinite(highest) ? highest / Radius : Ground.MinHeightAngle;
        double hi = Math.Min(ceiling / Radius, Ground.MaxHeightAngle);
        if (hi < lo) return highest;
        double half = (hi - lo) / 2;
        if (_walkableProxies > 0)
        {
            foreach (int id in Nearby(ray.At(lo + half), half))
            {
                var p = _proxies[id];
                if (p.WalkableTop && p.TopHeight(ground, ray.D, out double h) &&
                    h >= lo * Radius && h <= hi * Radius && h > highest) highest = h;
            }
        }
        void TestFaces(StaticContactBake mesh)
        {
            for (int i = 0; i < mesh.Nodes.Length;)
            {
                var node = mesh.Nodes[i];
                if (!node.Cap.Intersects(ray, lo, hi))
                {
                    i = node.Escape;
                    continue;
                }
                for (int j = node.First; j < node.First + node.Count; j++)
                {
                    var face = mesh.Faces[j];
                    if (!face.Walkable || !face.Triangle.Intersect(ray, lo, hi, out double t, out _)) continue;
                    if (face.Triangle.A.Normal.Dot(ray.Tangent(t)) > 0 &&
                        (!face.GroundBoundary || (_coversGround?.Invoke(ray.At(t)) ?? true)))
                        highest = Math.Max(highest, t * Radius);
                }
                i++;
            }
        }
        if (_walkableFaces) TestFaces(ContactMesh);
        if (_dynamicMesh is { } decks) TestFaces(decks);
        return highest;
    }

    private bool SweepBody(S3Frame start, S3Frame end, ArcRay ray, double arc, double radius,
        double height, out double first, out D4 normal, out CapsuleHit hit)
    {
        hit = default;
        if (height == 0) return SweepSphere(ray, arc, radius, out first, out normal);
        var shape = new S3Capsule(radius, Math.Max(0, height - 2 * radius));
        var from = shape.Eye(start, Radius);
        var to = shape.Eye(end, Radius);
        // Solid furniture and walls constrain the entire body. Over a tread
        // the feet can rise by one step while the head keeps its clearance.
        bool blocked = Query(shape, from, to, false, out hit, step: StepGeometry.Barriers);
        var clearance = shape with { AxisLength = Math.Max(0, shape.AxisLength - EquatorialCharacter.StepUp) };
        if (Query(clearance, from, to, false, out var tread, step: StepGeometry.Treads) &&
            (!blocked || tread.Fraction < hit.Fraction))
        {
            hit = tread;
            blocked = true;
        }
        if (blocked)
        {
            var centre = (start.P * (1 - hit.Fraction) + end.P * hit.Fraction).Unit();
            first = Ground.Kind == GroundKind.Equator ? start.P.AngleTo(centre) : arc * hit.Fraction;
            normal = hit.Normal;
            return true;
        }
        first = arc;
        normal = default;
        return false;
    }

    public S3Frame ClearPlacement(S3Frame pose, double bodyRadius, double height)
    {
        if (height == 0)
        {
            ResolveOverlap(new(bodyRadius, 0), pose, out var clear);
            return clear;
        }
        var shape = new S3Capsule(bodyRadius, Math.Max(0, height - 2 * bodyRadius));
        for (int pass = 0; pass < 12; pass++)
        {
            var eye = shape.Eye(pose, Radius);
            if (!Query(shape, eye, eye, false, out var hit) || hit.Penetration <= Skin) break;
            if ((uint)hit.SurfaceId < _proxies.Length && !hit.Walkable &&
                HorizontalExit(pose, shape, _proxies[hit.SurfaceId].Solid, out var clear))
            {
                pose = clear;
                continue;
            }
            ResolveOverlap(shape, eye, out var resolved);
            return shape.Sole(resolved, Radius);
        }
        return pose;
    }

    // A placed walker inside a solid must emerge on the same level. Solve
    // the clearance of both end spheres against each finite solid's planes.
    private bool HorizontalExit(S3Frame sole, S3Capsule shape, ProxyBoundary solid, out S3Frame clear)
    {
        if (Ground.IsTorus) return TorusExit(sole, shape, solid, out clear);
        double latitude = Math.Asin(Math.Clamp(sole.P.Y, -1, 1));
        var foot = sole.At(sole.P.Reject(D4.Up).Unit());
        double lo = latitude + shape.Radius / Radius, hi = lo + shape.AxisLength / Radius;
        double limit = Math.Sin((shape.Radius + Skin) / Radius);
        double best = double.PositiveInfinity;
        D4 direction = default;
        foreach (var plane in solid.Faces)
        {
            var tangent = plane.Reject(D4.Up).Reject(foot.P);
            double b = tangent.Length;
            double a = plane.Dot(foot.P);
            if (b < 1e-12)
            {
                if (a >= 0) continue;
                tangent = foot.Right;
            }
            else tangent /= b;
            double needed = Math.Max((limit - plane.Y * Math.Sin(lo)) / Math.Cos(lo),
                (limit - plane.Y * Math.Sin(hi)) / Math.Cos(hi));
            double magnitude = double.Hypot(a, b);
            if (needed > magnitude || magnitude < 1e-14) continue;
            double angle = Math.Atan2(b, a) - Math.Acos(Math.Clamp(needed / magnitude, -1, 1));
            if (angle <= 0 || angle >= best) continue;
            best = angle;
            direction = tangent;
        }
        clear = sole;
        if (direction == default) return false;
        var moved = foot.Travel(direction, best);
        clear = moved.Travel(D4.Up, latitude);
        return true;
    }

    public S3Frame Move(S3Frame frame, D4 direction, double metres, double bodyRadius, double standingHeight,
        Action<D4>? onPosition = null)
    {
        if (!GroundEnabled) standingHeight = 0;
        bool surfaceStride = standingHeight > 0 && Ground.Kind != GroundKind.Equator;
        double distance = metres / Radius;
        if (distance <= 1e-12) return frame;
        // Split long movements into arcs shorter than a hemisphere, never into point samples.
        double arcLimit = .18;
        if (surfaceStride)
        {
            var a = Ground.IsTorus ? S3Ground.XY(frame.P) : D4.Up * frame.P.Y;
            double scale = (frame.P - a).Length;
            if (Ground.IsTorus) scale = Math.Min(scale, a.Length);
            // Limit the sweep in each circle's own angular coordinate too.
            arcLimit *= Math.Max(scale, Math.Min(1, bodyRadius / Radius));
        }
        int steps = Math.Max(1, (int)Math.Ceiling(distance / arcLimit));
        double x = direction.Dot(frame.Right), y = direction.Dot(frame.Up), z = direction.Dot(frame.Back);
        for (int i = 0; i < steps; i++)
        {
            D4 d = frame.Local(x, y, z).Unit();
            double remaining = distance / steps;
            for (int contact = 0; contact < 4 && remaining > 1e-9; contact++)
            {
                var ray = new ArcRay(frame.P, d);
                var end = surfaceStride ? Ground.Advance(frame, d, remaining) : frame.Travel(d, remaining);
                bool blocked = SweepBody(frame, end, ray, remaining, bodyRadius, standingHeight, out double first, out var wall, out var hit);
                if (!blocked)
                {
                    frame = end;
                    onPosition?.Invoke(frame.P);
                    break;
                }
                if (standingHeight > 0 && hit.Fraction == 0 && hit.Penetration > Skin &&
                    (uint)hit.SurfaceId < _proxies.Length && !_proxies[hit.SurfaceId].WalkableTop)
                {
                    var shape = new S3Capsule(bodyRadius, Math.Max(0, standingHeight - 2 * bodyRadius));
                    if (HorizontalExit(frame, shape, _proxies[hit.SurfaceId].Solid, out var clear))
                    {
                        frame = clear;
                        d = d.Reject(clear.P).Reject(clear.Up).Unit();
                        continue;
                    }
                }
                double advance = Math.Max(0, first - (standingHeight > 0 ? .00015 : 1e-10) / Radius);
                var heading = surfaceStride ? new D2(d.Dot(frame.Right), d.Dot(frame.Back)) : default;
                frame = surfaceStride ? Ground.Advance(frame, d, advance) : frame.Travel(d, advance);
                onPosition?.Invoke(frame.P);
                D4 normalAtContact = wall;
                wall = wall.Reject(frame.P);
                if (standingHeight > 0) wall = wall.Reject(frame.Up);
                if (wall.Length < 1e-9) break;
                D4 forward = surfaceStride ? frame.Local(heading.X, 0, heading.Y) : ray.Tangent(advance);
                D4 slide = forward.Reject(wall.Unit());
                remaining = (remaining - advance) * slide.Length;
                if (remaining > 1e-9)
                {
                    d = slide.Unit();
                    // A tangent great circle bends into a positive-radius offset.
                    // Aim the slide chord at the same supporting small circle;
                    // its interior stays on the clear side. Sweep it normally so
                    // other features can still interrupt the slide.
                    double latitude = bodyRadius / Radius;
                    D4 support = ray.At(first)*Math.Sin(latitude) + normalAtContact*Math.Cos(latitude);
                    D4 side = wall.Unit();
                    double outward = support.Dot(frame.P)*Math.Tan(remaining/2) / support.Dot(side);
                    if (outward > 0 && outward < 1)
                        d = d*Math.Sqrt(1-outward*outward) + side*outward;
                }
            }
        }
        return frame.Orthonormalized();
    }
}
