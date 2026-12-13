#nullable enable
using System;

namespace Glome.Core;

// All distances in metres. Movement trials return a value. Only the caller
// commits a pose, so failure in any of the three step sweeps is atomic.
public sealed class CharacterGround(CapsuleWorld world, S3Capsule shape, double perchRadius, double maxStep, double skin = .00012)
{
    private readonly double Skin = skin;
    private readonly double _axisSagitta = shape.Radius * (1 - Math.Cos(shape.AxisLength / world.Radius));
    private D4 _blockedStepPoint;
    private int _blockedStepRevision;
    public S3Capsule Shape => shape;
    public double PerchRadius => perchRadius;
    public CapsuleWorld World => world;

    public S3Frame Translate(S3Frame frame, D4 delta)
    {
        double metres = delta.Length;
        return metres < 1e-12 ? frame : frame.Travel(delta / metres, metres / world.Radius);
    }

    public bool SweepTo(S3Frame from, S3Frame target, out S3Frame reached, out CapsuleHit hit)
    {
        if ((from.P - target.P).Length < 1e-14 && (from.Up - target.Up).Length < 1e-13)
        {
            hit = default;
            reached = target;
            return false;
        }
        if (!world.SweepCapsule(shape, from, target, out hit))
        {
            reached = target;
            return false;
        }
        if (hit.Fraction == 0 && hit.Penetration > CapsuleWorld.ContactTolerance && world.ResolveOverlap(shape, from, out var clear))
        {
            var correction = S3Frame.LogMap(from.P, clear.P);
            target = target.At(S3Frame.ExpMap(target.P, correction.Reject(target.P)));
            from = clear;
            if (!world.SweepCapsule(shape, from, target, out hit))
            {
                reached = target;
                return false;
            }
        }
        double fraction = hit.Fraction;
        double distance = from.P.AngleTo(target.P) * world.Radius;
        double turn = from.At(target.P).Up.AngleTo(target.Up);
        double span = distance + turn * shape.AxisLength;
        fraction = Math.Max(0, fraction - Skin / Math.Max(Skin, span));
        var point = (from.P * (1 - fraction) + target.P * fraction).Unit();
        var moved = from.At(point);
        reached = turn < 1e-12 ? moved : moved.AlignUp(target.At(point).Up, turn * fraction);
        return true;
    }

    // Project into the admissible half-spaces using transverse impulses only.
    // The second transverse direction is orthogonal to the first constraint,
    // so resolving a crease cannot undo the first contact or change axial speed.
    public static D4 ClipAlongAxis(D4 value, D4 axis, D4 normal, D4 previous = default)
    {
        var m = normal.Reject(axis);
        double mm = m.Dot(m);
        if (mm < 1e-12) return value;
        var clipped = value - m * (Math.Min(0, normal.Dot(value)) / mm);
        if (previous == default || previous.Dot(clipped) >= 0) return clipped;
        var other = previous.Reject(axis);
        double oo = other.Dot(other);
        if (oo < 1e-12) return clipped;
        var single = value - other * (Math.Min(0, previous.Dot(value)) / oo);
        if (normal.Dot(single) >= 0) return single;
        var creaseImpulse = other - m * (other.Dot(m) / mm);
        double denominator = creaseImpulse.Dot(creaseImpulse);
        return denominator < 1e-12 ? clipped : clipped - creaseImpulse * (previous.Dot(clipped) / denominator);
    }

    public S3Frame Slide(S3Frame start, D4 remaining, CapsuleHit first, out CapsuleHit last,
        Func<D4, CapsuleHit, D4>? contactAxis = null)
    {
        var pose = start;
        D4 previous = default;
        CapsuleHit previousHit = default;
        last = first;
        for (int pass = 0; pass < 4 && remaining.Length > 1e-8; pass++)
        {
            var normal = last.Normal.Reject(pose.P).Unit();
            var axial = contactAxis?.Invoke(pose.P, last) ?? default;
            var priorAxis = previous == default ? default : contactAxis?.Invoke(pose.P, previousHit) ?? default;
            bool smoothPair = previous == default || priorAxis != default;
            var slide = axial != default && smoothPair
                ? ClipAlongAxis(remaining, axial, normal, previous == default ? default : previous.Reject(pose.P).Unit())
                : remaining - normal * Math.Min(0, remaining.Dot(normal));
            if ((axial == default || !smoothPair) && previous != default && slide.Dot(previous) < 0)
            {
                var crease = D4.Hodge(pose.P, normal, previous);
                if (crease.Length > 1e-8) slide = crease * (slide.Dot(crease) / crease.Dot(crease));
            }
            if (slide.Length < 1e-9) break;
            var separation = axial == default ? normal : normal.Reject(axial);
            // At a polygon seam both finite faces need skin. Offsetting only the
            // last contact can keep the capsule at t=0 on the other face.
            if (previous != default && (axial != default || priorAxis != default))
            {
                var old = previous.Reject(pose.P).Unit();
                separation += axial == default ? old : old.Reject(axial);
            }
            var target = Translate(pose, slide + separation * Math.Min(Skin, slide.Length * 0.02));
            if (!SweepTo(pose, target, out pose, out var hit)) break;
            var preserveAxis = contactAxis?.Invoke(pose.P, hit) ?? default;
            if (hit.Fraction < 1e-6 && preserveAxis != default)
            {
                var correction = ShaftEdgeClearance(pose, hit, preserveAxis);
                pose = Translate(pose, correction);
                target = Translate(target, correction.Reject(target.P));
            }
            bool sideContact = !hit.Walkable || hit.Normal.Dot(hit.WalkableNormal) < 0.5;
            if (sideContact && hit.Fraction < 1e-6 && normal.Dot(hit.Normal) > 0.9)
            {
                // A middle-of-spine contact on a finite edge can stall even
                // a tangential gravity impulse. The endpoint clearance differs
                // from that at the contact by at most the spherical sagitta.
                var plane = hit.Normal.Reject(hit.Point).Unit();
                var axis = AxisSegment.At(target, shape.AxisLength / world.Radius);
                double gap = world.Radius * Math.Asin(Math.Clamp(Math.Min(plane.Dot(axis.Head), plane.Dot(axis.Base)), -1, 1));
                double lift = Math.Clamp(shape.Radius + Skin - gap, Skin, Skin + _axisSagitta);
                var away = plane.Reject(target.P).Unit();
                if (contactAxis?.Invoke(target.P, hit) is { } preserve && preserve != default)
                    away = away.Reject(preserve);
                target = Translate(target, away * lift);
                if (!SweepTo(pose, target, out pose, out hit)) break;
            }
            remaining = S3Frame.LogMap(pose.P, target.P) * world.Radius;
            previousHit = last;
            previous = normal;
            last = hit;
        }
        return pose;
    }

    private D4 ShaftEdgeClearance(S3Frame pose, CapsuleHit hit, D4 axis)
    {
        // At a ring joint the supporting plane can cut the end caps by the
        // spherical sagitta. Clear it transversely before retrying the sweep.
        var plane = hit.Normal.Reject(hit.Point).Unit();
        var inward = plane.Reject(pose.P).Reject(axis);
        double leverage = inward.Dot(inward);
        if (leverage < .25) return default;
        var spine = AxisSegment.At(pose, shape.AxisLength / world.Radius);
        double signed = Math.Min(plane.Dot(spine.Head), plane.Dot(spine.Base));
        double gap = world.Radius * Math.Asin(Math.Clamp(signed, -1, 1));
        double skin = Math.Clamp(shape.Radius + Skin - gap, Skin, Skin + _axisSagitta);
        var correction = inward * (skin / leverage);
        var cleared = Translate(pose, correction);
        if (world.SweepCapsule(shape, pose, cleared, out var obstacle) &&
            (obstacle.SurfaceId != hit.SurfaceId || obstacle.Penetration > skin)) return default;
        return correction;
    }

    public bool Settle(S3Frame pose, double down, out S3Frame standing, out CapsuleHit floor)
    {
        standing = pose;
        var sole = shape.Sole(pose, world.Radius);
        var probe = sole.Travel(sole.Up, 0.002 / world.Radius);
        if (!world.FindFloor(probe, down + 0.002, perchRadius, out floor)) return false;
        var target = pose.Travel(-pose.Up, down / world.Radius);
        if (!SweepTo(pose, target, out var rest, out var hit) || hit.Normal.Dot(pose.Up) < 0.02)
            return false;
        standing = rest;
        return true;
    }

    public bool StepUp(S3Frame origin, D4 delta, out S3Frame standing, out CapsuleHit floor)
    {
        if (world.Counters is {} stats) stats.Steps++;
        standing = origin;
        floor = default;
        var raised = origin.Travel(origin.Up, maxStep / world.Radius);
        if (world.SweepCapsule(shape, origin, raised, out _)) return false;
        D4 forward = raised.Local(delta.Dot(origin.Right), 0, delta.Dot(origin.Back));
        var across = Translate(raised, forward);
        if (world.SweepCapsule(shape, raised, across, out var blocker))
        {
            _blockedStepPoint = blocker.Point;
            _blockedStepRevision = world.Revision;
            return false;
        }
        if (!Settle(across, maxStep * 2 + Skin, out var trial, out var support)) return false;
        standing = trial;
        floor = support;
        return true;
    }

    // A mostly tangential stride keeps its along-edge component. Crossing
    // deliberately uses the complete displacement and may enter free fall.
    public static D4 GetLedgeMove(D4 delta, D4 outward, double deliberateCosine)
    {
        double away = delta.Dot(outward);
        return away > 0 && away < deliberateCosine * delta.Length ? delta - outward * away : delta;
    }

    public bool Walk(S3Frame origin, D4 delta, CapsuleHit previous, double deliberateCosine,
        out S3Frame moved, out CapsuleHit floor)
    {
        if (TryStride(origin, delta, previous, out moved, out floor, out bool blocked)) return true;

        var sole = shape.Sole(origin, world.Radius);
        var offEdge = -previous.Point.Reject(sole.P).Reject(sole.Up);
        if (offEdge.Length * world.Radius > .025)
        {
            var guarded = GetLedgeMove(delta, offEdge.Unit().Reject(origin.P).Unit(), deliberateCosine);
            if (guarded != delta)
            {
                if (TryStride(origin, guarded, previous, out moved, out floor, out _)) return true;
                moved = origin;
                floor = previous;
                return true;
            }
        }
        // A jamb may slide a grazing stride away from its support.
        if (blocked && offEdge.Length > 1e-9 && delta.Dot(offEdge.Unit()) < deliberateCosine * delta.Length)
        {
            moved = origin;
            floor = previous;
            return true;
        }
        return false;
    }

    private bool TryStride(S3Frame origin, D4 delta, CapsuleHit previous, out S3Frame moved,
        out CapsuleHit floor, out bool blocked)
    {
        // The chamber deck can slope relative to meridian vertical. Follow its
        // supporting plane so a tangent stride does not hit the floor at t=0.
        var supportNormal = previous.WalkableNormal.Reject(origin.P);
        double up = supportNormal.Dot(origin.Up);
        if (up > 0.55) delta -= origin.Up * (delta.Dot(supportNormal) / up);
        var target = Translate(origin, delta);
        blocked = SweepTo(origin, target, out moved, out var wall);
        if (blocked)
        {
            // A point on the obstacle strictly inside the raised destination capsule
            // already proves that the across sweep cannot clear it.
            var raised = origin.Travel(origin.Up, maxStep / world.Radius);
            var across = Translate(raised, raised.Local(delta.Dot(origin.Right), 0, delta.Dot(origin.Back)));
            bool InsideRaisedCapsule(D4 point)
            {
                double along = Math.Clamp(Math.Atan2(-across.Up.Dot(point), across.P.Dot(point)),
                    0, shape.AxisLength / world.Radius);
                var nearest = new ArcRay(across.P, -across.Up).At(along);
                return nearest.Dot(point) > Math.Cos((shape.Radius - Skin) / world.Radius);
            }
            bool canClear = !InsideRaisedCapsule(wall.Point) &&
                (_blockedStepRevision != world.Revision || _blockedStepPoint == default || !InsideRaisedCapsule(_blockedStepPoint));
            if (canClear && StepUp(origin, delta, out var step, out floor))
            {
                moved = step;
                return true;
            }
            moved = Slide(moved, delta.Reject(moved.P) * (1 - wall.Fraction), wall, out _);
        }
        return Settle(moved, maxStep + Skin, out moved, out floor);
    }
}
