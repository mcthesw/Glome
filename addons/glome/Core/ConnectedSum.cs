#nullable enable
using System;

namespace Glome.Core;

/// <summary>The ordered tangent axes identify the boundary S². Reflecting one axis
/// realizes an orientation-reversing identification without changing either radius.</summary>
public sealed class ThroatSide
{
    public D4 Centre { get; }
    public D4 X { get; }
    public D4 Y { get; }
    public D4 Z { get; }
    public double Radius { get; }
    public double Aperture { get; }
    public double Sin => Aperture / Radius;
    public double Cos { get; }

    public ThroatSide(double radius, double aperture, D4 centre, D4 x, D4 y, D4 z)
    {
        if (!(aperture > 0 && aperture <= radius && double.IsFinite(radius)))
            throw new ArgumentOutOfRangeException(nameof(aperture));
        Radius = radius;
        Aperture = aperture;
        Cos = Math.Sqrt((1 - Sin) * (1 + Sin));
        Centre = centre.Unit();
        X = x.Reject(Centre).Unit();
        Y = y.Reject(Centre).Reject(X).Unit();
        Z = z.Reject(Centre).Reject(X).Reject(Y).Unit();
    }

    // The physical intersection of the cap with the walking equator.
    public ThroatSide? GroundSection() => GroundSection(S3Ground.Equator);

    public ThroatSide? GroundSection(S3Ground ground)
    {
        if (ground != S3Ground.Equator)
            throw new NotSupportedException("The circular walking section is defined only for the equator.");
        var horizontal = Centre.Reject(D4.Up);
        if (horizontal.Length <= Cos) return null;
        double cosine = Cos / horizontal.Length;
        return new(Radius, Radius * Math.Sqrt((1 - cosine) * (1 + cosine)),
            horizontal.Unit(), X.Reject(D4.Up), D4.Up, Z.Reject(D4.Up));
    }

    public double InwardRoot(ArcRay ray, bool consumed = false)
    {
        double a = Centre.Dot(ray.P), b = Centre.Dot(ray.D);
        // From an identified boundary the second root is exactly twice the phase.
        // Inward at launch means zero belongs to this interval unless already consumed.
        if (consumed || Math.Abs(a - Cos) <= 1.1e-15)
        {
            if (Math.Abs(b) < 2e-15) return double.PositiveInfinity;
            if (b > 0) return consumed ? Math.Tau : 0;
            return Math.Tau + 2 * Math.Atan2(b, Cos);
        }
        // Evaluate the discriminant in the orthogonal complement. Near a small
        // cap this avoids subtracting two numbers nearly equal to one.
        var residual = Centre - ray.P * a - ray.D * b;
        double gap = Sin * Sin - residual.Dot(residual);
        if (gap <= 4e-15 * Sin) return double.PositiveInfinity;
        double t = Math.Atan2(b, a) - Math.Atan2(Math.Sqrt(gap), Cos);
        return t < 0 ? t + Math.Tau : t;
    }

    internal D4 Map(D4 v, ThroatSide other) =>
        other.X * X.Dot(v) + other.Y * Y.Dot(v) + other.Z * Z.Dot(v);

    public S3Frame Transport(S3Frame boundary, ThroatSide other)
    {
        var right = Transport(new ArcRay(boundary.P, boundary.Right), 0, other);
        var up = Transport(new ArcRay(boundary.P, boundary.Up), 0, other);
        var back = Transport(new ArcRay(boundary.P, boundary.Back), 0, other);
        return new(right.D, up.D, back.D, right.P);
    }

    // Extend the boundary identification in signed physical normal distance.
    // Used only in the walking body's collar, where the radial direction is unique.
    public S3Frame Unfold(S3Frame pose, ThroatSide other)
    {
        double distance = (Centre.AngleTo(pose.P) - Math.Asin(Sin)) * Radius;
        var radial = -Centre.Reject(pose.P).Unit();
        var boundary = pose.Travel(radial, -distance / Radius);
        var mapped = Transport(boundary, other);
        return mapped.Travel(-other.Centre.Reject(mapped.P).Unit(), -distance / other.Radius);
    }

    public ArcRay Transport(ArcRay ray, double t, ThroatSide other)
    {
        if (Math.Abs(Aperture - other.Aperture) > 1e-10) throw new ArgumentException("Boundary radii differ.");
        var q = ray.At(t).Reject(Centre).Unit();
        var n = q * Cos - Centre * Sin; // points into the retained region
        var incoming = ray.Tangent(t);
        var w = incoming.Reject(Centre).Reject(q);
        var q2 = Map(q, other).Reject(other.Centre).Unit();
        var p = other.Centre * other.Cos + q2 * other.Sin;
        var n2 = q2 * other.Cos - other.Centre * other.Sin;
        var d = Map(w, other).Reject(other.Centre).Reject(q2) - n2 * incoming.Dot(n);
        return new(p.Unit(), d.Reject(p).Unit());
    }
}
