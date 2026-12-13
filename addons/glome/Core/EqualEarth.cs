#nullable enable
using System;

namespace Glome.Core;

// Spherical Equal Earth (Šavrič, Patterson & Jenny, 2018), in unit-sphere coordinates.
internal static class EqualEarth
{
    private const double A1 = 1.340264, A2 = -.081106, A3 = .000893, A4 = .003796;
    private const double M = .86602540378443864676; // sqrt(3)/2
    private const double PoleTheta = Math.PI / 3;
    internal const double HalfWidth = Math.PI / (M * A1);
    internal static readonly double HalfHeight = LatitudePolynomial(PoleTheta).Y;

    private static (double Y, double Derivative) LatitudePolynomial(double theta)
    {
        double t2 = theta * theta, t6 = t2 * t2 * t2;
        return (theta * (A1 + A2*t2 + t6*(A3 + A4*t2)), A1 + 3*A2*t2 + t6*(7*A3 + 9*A4*t2));
    }

    internal static D2 Forward(double longitude, double sinLatitude)
    {
        double theta = Math.Asin(M * Math.Clamp(sinLatitude, -1, 1));
        var (y, slope) = LatitudePolynomial(theta);
        return new(longitude * Math.Cos(theta) / (M * slope), y);
    }

    // Near a pole, 1 - sin(latitude) loses its significant bits. Factor the
    // difference of projected ordinates to recover the polar angle directly.
    private static double PolarCosine(double theta, double y)
    {
        double u = theta*theta, v = PoleTheta*PoleTheta;
        double divided = A2 + A3*(u*u+u*v+v*v) + A4*(u+v)*(u*u+v*v);
        double slope = HalfHeight/PoleTheta + theta*(theta+PoleTheta)*divided;
        double gap = Math.Max(0,HalfHeight-y)/slope;
        return Math.Sqrt(Math.Sin(gap)*Math.Sin(2*PoleTheta-gap))/M;
    }

    internal static bool Inverse(double x, double y, S3Frame frame, out D4 ground)
    {
        const double eps = 1e-14;
        ground = default;
        if (Math.Abs(y) > HalfHeight + eps || Math.Abs(x) > HalfWidth + eps) return false;
        double theta = y / A1;
        for (int i = 0; i < 6; ++i)
        {
            var (at, slope) = LatitudePolynomial(theta);
            theta -= (at - y) / slope;
        }
        var (s, c) = Math.SinCos(theta);
        double longitude = x * (M * LatitudePolynomial(theta).Derivative) / c;
        if (Math.Abs(longitude) > Math.PI + eps) return false;
        var (sl, cl) = Math.SinCos(longitude);
        // The polar edge is a line of equivalent longitudes. Snap just rounding noise there.
        bool pole = Math.Abs(y) >= HalfHeight - 4e-16;
        double sinLatitude = pole ? Math.CopySign(1,y) : s/M;
        double cosLatitude = pole ? 0 : Math.Abs(theta) > .95 ? PolarCosine(Math.Abs(theta),Math.Abs(y))
            : Math.Sqrt((1-sinLatitude)*(1+sinLatitude));
        ground = (frame.P * cl + frame.Right * sl) * cosLatitude + frame.Back * sinLatitude;
        return true;
    }
}
