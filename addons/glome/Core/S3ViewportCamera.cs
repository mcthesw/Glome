#nullable enable
using System;
using Godot;

namespace Glome.Core;

// Values are stored in editor bookmarks and sent to the projection shader.
public enum S3ProjectionMode { Perspective = 0, DualEquidistant = 1, CrossSection = 4, EqualEarth = 5 }

// UV is normalized, with (0,0) in the top left. Ray bounds and depth are arc angles.
// The D2 overloads retain subpixel precision across picking, baking and GPU diagnostics.
public sealed record S3ViewportCamera
{
    public S3ProjectionMode Mode { get; }
    public S3Frame Basis { get; }
    public double Radius { get; }
    public Vector2I Size { get; }
    public double Aspect => (double)Size.X / Size.Y;
    public double VerticalFov { get; }
    public double Zoom { get; }
    public double CutHeight { get; }
    public double MinAltitude { get; }
    public double Azimuth { get; }
    public double SliceHalfThickness { get; }
    public double SectionCenterHeight { get; }
    public bool IsMap => Mode != S3ProjectionMode.Perspective;
    public const double DefaultSectionHalfThickness = 4;
    internal double UnitPixels => Mode == S3ProjectionMode.EqualEarth
        ? .95 * Math.Min(Size.X / (2 * EqualEarth.HalfWidth), Size.Y / (2 * EqualEarth.HalfHeight))
        : Math.Min(Size.X / 4.0, Size.Y / 2.0);
    internal double TanHalfFov => Math.Tan(double.DegreesToRadians(VerticalFov) / 2);
    internal S3Frame RayBasis => Mode == S3ProjectionMode.CrossSection ? Basis.Yaw(-Azimuth) : Basis;
    public static double HeightLimit(double radius) => (Math.PI / 2 - 1e-6) * radius;
    // The north/south disc centres correspond to the two poles of the adjacent whole-world map.
    internal static S3Frame NorthDiscFrame(S3Frame map) => new(-map.P, map.Up, -map.Right, map.Back);
    internal static S3Frame WholeMapFrame(S3Frame north) => new(-north.Back, north.Up, north.P, -north.Right);

    public S3ViewportCamera(S3ProjectionMode mode, S3Frame basis, double radius, Vector2I size,
        double verticalFov = 70, double zoom = 1, double cutHeight = 1.5, double? minAltitude = null,
        double azimuth = 0, double sliceHalfThickness = DefaultSectionHalfThickness, double sectionCenterHeight = 0)
    {
        if (!Enum.IsDefined(mode) || !(radius > 0 && double.IsFinite(radius)) || size.X < 1 || size.Y < 1 ||
            !(verticalFov > 0 && verticalFov < 180) || !(zoom > 0 && double.IsFinite(zoom)) ||
            !double.IsFinite(cutHeight) || !double.IsFinite(azimuth) || !(sliceHalfThickness > 0) ||
            !double.IsFinite(sliceHalfThickness) || !double.IsFinite(sectionCenterHeight) ||
            minAltitude is { } min && !double.IsFinite(min)) throw new ArgumentException("Invalid viewport camera parameters.");
        Mode = mode;
        Basis = basis;
        if (IsMap && ((basis.Up - D4.Up).Length > 1e-10 || Math.Abs(basis.P.Y) > 1e-10))
            throw new ArgumentException("Map projections require an equatorial ground frame.", nameof(basis));
        Radius = radius;
        Size = size;
        VerticalFov = verticalFov;
        Zoom = zoom;
        double limit = HeightLimit(radius);
        CutHeight = Math.Clamp(cutHeight, -limit, limit);
        MinAltitude = Math.Clamp(minAltitude ?? -Math.PI / 2 * radius, -Math.PI / 2 * radius, CutHeight);
        Azimuth = Math.IEEERemainder(azimuth, Math.Tau);
        SliceHalfThickness = Math.Min(sliceHalfThickness, limit);
        SectionCenterHeight = Math.Clamp(sectionCenterHeight, -limit, limit);
    }

    public (bool Valid, int DiscIndex, ArcRay Ray, double TMin, double TMax) ScreenToRay(Vector2 uv) =>
        ScreenToRay(new D2(uv.X, uv.Y));

    public (bool Valid, int DiscIndex, ArcRay Ray, double TMin, double TMax) ScreenToRay(D2 uv)
    {
        if (!(uv.X >= 0 && uv.X <= 1 && uv.Y >= 0 && uv.Y <= 1)) return default;
        const double lo = BakedGeometry.RayStart;
        if (!IsMap)
            return (true, -1, new(Basis.P, Basis.Local((2*uv.X-1)*Aspect*TanHalfFov,
                (1-2*uv.Y)*TanHalfFov, -1).Unit()), lo, Math.Tau);

        double x = (uv.X-.5)*Size.X/UnitPixels, y = (.5-uv.Y)*Size.Y/UnitPixels;
        var frame = RayBasis;
        D4 q;
        int disc = -1;
        if (Mode == S3ProjectionMode.EqualEarth)
        {
            if (!EqualEarth.Inverse(x / Zoom, y / Zoom, frame, out q)) return default;
        }
        else if (Mode == S3ProjectionMode.DualEquidistant)
        {
            disc = x <= 0 ? 0 : 1;
            x += disc == 0 ? 1 : -1;
            double r = Math.Sqrt(x*x+y*y);
            if (r > Math.Min(1, Zoom)+1e-14) return default;
            double c = Math.PI/2*r/Zoom;
            q = frame.P*Math.Cos(c);
            if (r > 0) q += (frame.Right*x+frame.Back*y)*(Math.Sin(c)/r);
            if (disc == 1) q = -q;
        }
        else
        {
            if (Math.Abs(x) > 2+1e-14 || Math.Abs(y) > 1+1e-14) return default;
            double lon = x*Math.PI/(2*Zoom), lat = y*Math.PI/(2*Zoom) + SectionCenterHeight/Radius;
            if (Math.Abs(lon) > Math.PI+1e-14 || Math.Abs(lat) > Math.PI/2+1e-14) return default;
            var (s, c) = Math.SinCos(lon);
            var (sh, ch) = Math.SinCos(lat);
            var centre = (frame.P*c + frame.Back*s)*ch + frame.Up*sh;
            var (st, ct) = Math.SinCos(SliceHalfThickness/Radius);
            return (true, -1, new(centre*ct-frame.Right*st, centre*st+frame.Right*ct), 0, 2*SliceHalfThickness/Radius);
        }
        var (sin, cos) = Math.SinCos(CutHeight/Radius);
        return (true, disc, new(q*cos+frame.Up*sin, q*sin-frame.Up*cos), 0, (CutHeight-MinAltitude)/Radius);
    }

    public (bool Visible, int DiscIndex, Vector2 Uv, double Depth) WorldToScreen(D4 point)
    {
        var p = WorldToScreenExact(point);
        return (p.Visible, p.DiscIndex, new((float)p.Uv.X, (float)p.Uv.Y), p.Depth);
    }

    public (bool Visible, int DiscIndex, D2 Uv, double Depth) WorldToScreenExact(D4 point) =>
        Project(point, false);

    // At a chart boundary the caller chooses the sheet containing the arc interior.
    internal (bool Visible, int DiscIndex, D2 Uv, double Depth) Project(D4 point, bool overlay,
        int seamSign = 0, int discOverride = -1, double poleLongitude = 0, bool clipToViewport = true)
    {
        const double eps = 1e-13;
        var f = RayBasis;
        if (!IsMap)
        {
            double z = -point.Dot(f.Back);
            if (z <= 1e-14) return default;
            var uv = new D2(.5+.5*point.Dot(f.Right)/(z*Aspect*TanHalfFov), .5-.5*point.Dot(f.Up)/(z*TanHalfFov));
            return (OnScreen(uv), -1, uv, f.P.AngleTo(point));
        }
        double x, y, t;
        int disc = -1;
        if (Mode == S3ProjectionMode.CrossSection)
        {
            double side = point.Dot(f.Right), along = point.Dot(f.Back), front = point.Dot(f.P);
            double plane = Math.Sqrt(along*along+front*front);
            double angle = Math.Atan2(side, Math.Sqrt(plane*plane+point.Y*point.Y));
            t = SliceHalfThickness/Radius + angle;
            if (Math.Abs(angle) > SliceHalfThickness/Radius+eps) return default;
            x = plane < eps ? 0 : Longitude(along, front, seamSign)*2/Math.PI*Zoom;
            y = (Math.Atan2(point.Y,plane)-SectionCenterHeight/Radius)*2/Math.PI*Zoom;
        }
        else
        {
            var ground = point.Reject(f.Up);
            double height = Math.Atan2(point.Y,ground.Length);
            t = CutHeight/Radius - height;
            if ((!overlay && (t < -eps || height < MinAltitude/Radius-eps)) || ground.Length < eps) return default;
            var q = ground.Unit();
            double side = q.Dot(f.Right), north = q.Dot(f.Back), front = q.Dot(f.P);
            if (Mode == S3ProjectionMode.EqualEarth)
            {
                double flat = Math.Sqrt(side*side+front*front);
                var projected = EqualEarth.Forward(flat < eps ? poleLongitude : Longitude(side, front, seamSign), north);
                x = projected.X * Zoom;
                y = projected.Y * Zoom;
            }
            else
            {
                disc = discOverride >= 0 ? discOverride : front < -eps ? 1 : 0;
                double radial = Math.Sqrt(side*side+north*north);
                double c = Math.Atan2(radial, Math.Abs(front));
                double r = Zoom*2*c/Math.PI;
                if (r > 1+eps) return default;
                double scale = radial > eps ? (disc == 0 ? r : -r)/radial : 0;
                x = side*scale + (disc == 0 ? -1 : 1);
                y = north*scale;
            }
        }
        if (clipToViewport && Mode == S3ProjectionMode.CrossSection && (Math.Abs(x) > 2+eps || Math.Abs(y) > 1+eps)) return default;
        var p = new D2(.5+x*UnitPixels/Size.X, .5-y*UnitPixels/Size.Y);
        return (!clipToViewport || OnScreen(p), disc, p, Math.Max(0,t));
    }

    private static double Longitude(double side, double front, int seamSign) =>
        seamSign != 0 && front < 0 && Math.Abs(side) < 1e-11 ? seamSign * Math.PI : Math.Atan2(side, front);

    internal static double AboveRoof(BakedGeometry geometry)
    {
        double peak = geometry.GroundEnabled && geometry.Ground.Sin > 0
            ? geometry.Ground.Sin : double.NegativeInfinity;
        for (int i = 0; i < geometry.Triangles.Length; ++i)
        {
            var face = geometry.Triangles[i];
            if (face == GeodesicTriangle.Hidden || !geometry.WorldVertices(i,out var a,out var b,out var c,out var transform)) continue;
            peak = Math.Max(peak,Math.Max(a.Y,Math.Max(b.Y,c.Y)));
            // A spherical face can crest between its vertices. Check its interior
            // and the stationary point on each minor edge in presented world space.
            var top = D4.Up.Reject(geometry.NormalOf(i));
            if (top.Length > 1e-12)
            {
                var local = transform?.ToLocal(top) ?? top;
                if (face.Dual0.Dot(local)>=0 && face.Dual1.Dot(local)>=0 && face.Dual2.Dot(local)>=0)
                    peak = Math.Max(peak,top.Unit().Y);
            }
            Edge(a,b);
            Edge(b,c);
            Edge(c,a);
        }
        return double.IsFinite(peak) ? geometry.Radius*Math.Asin(Math.Clamp(peak,-1,1))+.5 : 1.5;

        void Edge(D4 a,D4 b)
        {
            var tangent = b.Reject(a);
            if (tangent.Length < 1e-12) return;
            double y = tangent.Unit().Y, t = Math.Atan2(y,a.Y);
            if (t > 0 && t < a.AngleTo(b)) peak = Math.Max(peak,Math.Sqrt(a.Y*a.Y+y*y));
        }
    }

    internal RayHit VisibleSurface(BakedGeometry geometry, ArcRay ray, double lo, double hi)
    {
        var first = geometry.Trace(ray, lo: lo, hi: IsMap ? hi : null);
        double half = hi / 2;
        if (Mode != S3ProjectionMode.CrossSection || first.Kind == HitKind.Miss || first.T >= half) return first;
        var rear = geometry.Trace(new(ray.At(half), ray.Tangent(half)), lo: 0, hi: half);
        return rear.Kind == HitKind.Miss ? first : rear with { T = rear.T + half };
    }

    private static bool OnScreen(D2 p) => p.X >= -1e-13 && p.X <= 1+1e-13 && p.Y >= -1e-13 && p.Y <= 1+1e-13;
}
