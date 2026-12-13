#nullable enable
#if TOOLS
using System;
using System.Collections.Generic;
using System.Linq;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal static class GlomeSocketSnap
{
    internal readonly record struct Socket(Marker3D Marker, bool East, S3Frame Frame);
    internal readonly record struct Match(Transform3D SocketPose, S3Frame From, S3Frame To);

    internal static Socket[] Targets(S3Space3D space) => GlomeChart.Descendants(space).OfType<Marker3D>()
        .Where(m => m.Name == "SocketEast" || m.Name == "SocketWest")
        .Select(m => (Marker: m, Placement: GlomeNodeEditing.Pose(m, space.Radius)))
        .Where(s => GlomeNodeEditing.Invertible(s.Placement.Pose.Basis))
        .Select(s => new Socket(s.Marker, s.Marker.Name == "SocketEast",
            Frame(s.Placement.Frame, s.Placement.Pose, space.Radius))).ToArray();

    // The derivative of central projection sends +X along the actual bay edge.
    // Use +Y to fix roll about that tangent, including on off-centre charts.
    internal static S3Frame Frame(S3Frame chart, Transform3D pose, double radius)
    {
        var p = GlomeNodeEditing.Lift(chart, pose.Origin, radius);
        D4 LiftAxis(Vector3 v) => chart.Local(v.X, v.Y, v.Z).Reject(p);
        var right = LiftAxis(pose.Basis.X).Unit();
        var up = LiftAxis(pose.Basis.Y).Reject(right).Unit();
        return new(right, up, -D4.Hodge(right, up, p), p);
    }

    internal static Match? Find(Node3D root, S3Frame chart, Transform3D pose, double radius,
        IReadOnlyList<Socket> targets, bool bypass)
    {
        if (bypass || targets.Count == 0) return null;
        var prefab = root;
        var childPose = Transform3D.Identity;
        // Space-level drops are wrapped by GlomeScenePlacement in a single-child anchor.
        if (root is S3Anchor3D && root.GetChildCount() == 1 && root.GetChild(0) is Node3D child
            && child is not S3Anchor3D and not Marker3D)
        {
            prefab = child;
            childPose = child.Transform;
        }
        Match? best = null;
        double limit = .45 / radius;
        foreach (bool east in new[] { false, true })
        {
            var marker = prefab.GetNodeOrNull<Marker3D>(east ? "SocketEast" : "SocketWest");
            if (marker == null) continue;
            var socket = childPose * marker.Transform;
            if (!GlomeNodeEditing.Invertible((pose * socket).Basis)) continue;
            var from = Frame(chart, pose * socket, radius);
            foreach (var target in targets)
            {
                if (east == target.East || !GodotObject.IsInstanceValid(target.Marker) ||
                    root.IsAncestorOf(target.Marker)) continue;
                double angle = from.P.AngleTo(target.Frame.P);
                if (angle >= limit) continue;
                limit = angle;
                best = new(socket, from, target.Frame);
            }
        }
        return best;
    }

    // Solve at the socket itself, then undo its local transform to obtain the root.
    internal static bool TryPose(S3Frame chart, Transform3D pose, Match match, double radius, out Transform3D result)
    {
        result = pose;
        var target = match.To;
        if (!GlomeNodeEditing.TryLocalPoint(chart, Transform3D.Identity, radius, target.P, out var origin)) return false;
        Vector3 Axis(D4 axis)
        {
            var v = axis - target.P * (axis.Dot(chart.P) / target.P.Dot(chart.P));
            return new Vector3((float)v.Dot(chart.Right), (float)v.Dot(chart.Up), (float)v.Dot(chart.Back)).Normalized();
        }
        var previous = pose * match.SocketPose;
        var basis = new Basis(Axis(target.Right), Axis(target.Up), Axis(target.Back)) * Basis.FromScale(previous.Basis.Scale);
        result = new Transform3D(basis, origin) * match.SocketPose.AffineInverse();
        return true;
    }
}
#endif
