#nullable enable
using System;
using Godot;

namespace Glome.Core;

internal static class S3OverlayProjection
{
    // A shortest arc has no unique tangent at its antipode. Use the selected frame's forward axis there.
    internal static ArcRay Between(D4 start, D4 end, D4 fallback)
    {
        var tangent = end.Reject(start);
        return new(start, tangent.Length > 1e-12 ? tangent.Unit() : fallback.Reject(start).Unit());
    }

    // Roots of a*cos(t) + b*sin(t) = k on a finite arc, including grazing contact.
    private static void Roots(double a, double b, double k, double length, Span<double> cuts, ref int count)
    {
        double magnitude = Math.Sqrt(a*a + b*b);
        if (magnitude < 1e-14 || Math.Abs(k) > magnitude + 1e-14) return;
        double phase = Math.Atan2(b, a);
        double offset = Math.Acos(Math.Clamp(k / magnitude, -1, 1));
        for (int sign = -1; sign <= 1; sign += 2)
        {
            double t = (phase + sign*offset + Math.Tau) % Math.Tau;
            if (Math.Tau-t < 1e-12) t = 0;
            if (t <= length+1e-12) cuts[count++] = Math.Min(t,length);
        }
    }

    internal static void Arc(S3ViewportCamera camera, ArcRay arc, double length,
        Action<Vector2, Vector2, bool> segment, Action<Vector2>? crossing = null)
    {
        if (length <= 1e-12) return;
        if (!camera.IsMap)
        {
            var clip = new GuideProjection(camera.Basis, new(.5f*(float)camera.Aspect,.5f), Vector2.Zero, camera.TanHalfFov);
            // Homogeneous clipping takes minor arcs. Subdivide a half or full turn first.
            int parts = (int)Math.Ceiling(length / (Math.PI/2));
            Vector2 Uv(Vector2 xy) => new(.5f+xy.X/(float)camera.Aspect,.5f+xy.Y);
            for (int i=0; i<parts; i++)
                if (clip.Clip(arc.At(length*i/parts),arc.At(length*(i+1)/parts),out var a,out var b))
                    segment(Uv(a),Uv(b),false);
            return;
        }

        var frame = camera.RayBasis;
        bool section = camera.Mode == S3ProjectionMode.CrossSection;
        bool dual = camera.Mode == S3ProjectionMode.DualEquidistant;
        Span<double> cuts = stackalloc double[32];
        int count = 0;
        cuts[count++] = 0;
        cuts[count++] = length;
        D4 seam = dual ? frame.P : section ? frame.Back : frame.Right;
        Roots(arc.P.Dot(seam), arc.D.Dot(seam), 0, length, cuts, ref count);
        if (camera.Mode == S3ProjectionMode.EqualEarth)
        {
            // A meridian crossing a geographic pole emerges at another longitude.
            Roots(arc.P.Dot(frame.P),arc.D.Dot(frame.P),0,length,cuts,ref count);
        }
        double slab = Math.Sin(camera.SliceHalfThickness / camera.Radius);
        double normalA = arc.P.Dot(frame.Right), normalB = arc.D.Dot(frame.Right);
        if (section)
        {
            Roots(normalA,normalB,slab,length,cuts,ref count);
            Roots(normalA,normalB,-slab,length,cuts,ref count);
            Roots(normalA,normalB,0,length,cuts,ref count);
        }
        else Roots(arc.P.Y,arc.D.Y,Math.Sin(camera.CutHeight/camera.Radius),length,cuts,ref count);

        // A zoomed disc clips ground directions on a cone: (p.P)^2 = cos(c)^2 * (1-p.y^2).
        if (dual && camera.Zoom > 1)
        {
            double a = arc.P.Dot(frame.P), b = arc.D.Dot(frame.P);
            double k = Math.Pow(Math.Cos(Math.PI/(2*camera.Zoom)),2);
            double u = a*a+k*arc.P.Y*arc.P.Y, v = b*b+k*arc.D.Y*arc.D.Y;
            Span<double> half = stackalloc double[8];
            int n = 0;
            Roots((u-v)/2,a*b+k*arc.P.Y*arc.D.Y,k-(u+v)/2,Math.Tau,half,ref n);
            for (int i=0;i<n;i++)
                for (double t=half[i]/2;t<length;t+=Math.PI) cuts[count++]=t;
        }
        double halfX = section ? Math.Min(.5,2*camera.UnitPixels/camera.Size.X) : .5;
        double halfY = section ? Math.Min(.5,camera.UnitPixels/camera.Size.Y) : .5;
        cuts[..count].Sort();
        for (int i=0; i<count; i++)
        {
            double t = cuts[i];
            var start = arc.At(t);
            if (section && crossing != null && Math.Abs(start.Dot(frame.Right)) < 1e-12 &&
                Math.Abs(normalA)+Math.Abs(normalB)>1e-12 && (i==0 || t-cuts[i-1]>1e-12))
            {
                var mark = camera.Project(start,true);
                if (mark.Visible) crossing(new((float)mark.Uv.X,(float)mark.Uv.Y));
            }
            if (i+1==count) break;
            double end = cuts[i+1];
            if (end-t<1e-12) continue;
            var mid = arc.At((t+end)/2);
            if (section && Math.Abs(mid.Dot(frame.Right))>slab+1e-13) continue;
            int disc = dual && mid.Dot(frame.P)<0 ? 1 : 0;
            int sign = Math.Sign(mid.Dot(seam));
            double longitude = Math.Atan2(mid.Dot(frame.Right),mid.Dot(frame.P));
            bool ghost = !section && mid.Y > Math.Sin(camera.CutHeight/camera.Radius);
            int steps = Math.Max(1,(int)Math.Ceiling((end-t)*Math.Sqrt(camera.Zoom)*24));
            var previous = camera.Project(start,true,sign,disc,longitude,clipToViewport:false);
            for (int j=1; j<=steps; j++)
            {
                var next = camera.Project(arc.At(t+(end-t)*j/steps),true,sign,disc,longitude,clipToViewport:false);
                if (previous.Visible && next.Visible)
                {
                    var a = previous.Uv;
                    var b = next.Uv;
                    double lo = 0, hi = 1;
                    if (HalfSpace(a.X-.5+halfX,b.X-.5+halfX,ref lo,ref hi) &&
                        HalfSpace(.5+halfX-a.X,.5+halfX-b.X,ref lo,ref hi) &&
                        HalfSpace(a.Y-.5+halfY,b.Y-.5+halfY,ref lo,ref hi) &&
                        HalfSpace(.5+halfY-a.Y,.5+halfY-b.Y,ref lo,ref hi))
                    {
                        Vector2 At(double t) => new((float)(a.X+(b.X-a.X)*t),(float)(a.Y+(b.Y-a.Y)*t));
                        segment(At(lo),At(hi),ghost);
                    }
                }
                previous = next;
            }
        }
    }

    private static bool HalfSpace(double a, double b, ref double lo, ref double hi)
    {
        if (a < 0 && b < 0) return false;
        if (a < 0) lo = Math.Max(lo, a / (a - b));
        if (b < 0) hi = Math.Min(hi, a / (a - b));
        return lo <= hi;
    }

    // Clip the homogeneous chord before perspective division. Its normalization
    // traces the same minor geodesic and cancels out of both screen coordinates.
    internal readonly struct GuideProjection(S3Frame eye, Vector2 halfSize, Vector2 center, double tanHalfFov)
    {
        private D4 Coordinates(D4 p) => new(p.Dot(eye.Right) * halfSize.Y / halfSize.X,
            -p.Dot(eye.Up), -p.Dot(eye.Back) * tanHalfFov, 0);

        private Vector2 Pixel(D4 p) => center + halfSize * new Vector2((float)(p.X / p.Z), (float)(p.Y / p.Z));

        internal bool Clip(D4 start, D4 end, out Vector2 p, out Vector2 q)
        {
            p = q = default;
            D4 a = Coordinates(start), b = Coordinates(end);
            double lo = 0, hi = 1;
            if (!HalfSpace(a.Z - 1e-9, b.Z - 1e-9, ref lo, ref hi) ||
                !HalfSpace(a.Z + a.X, b.Z + b.X, ref lo, ref hi) ||
                !HalfSpace(a.Z - a.X, b.Z - b.X, ref lo, ref hi) ||
                !HalfSpace(a.Z + a.Y, b.Z + b.Y, ref lo, ref hi) ||
                !HalfSpace(a.Z - a.Y, b.Z - b.Y, ref lo, ref hi)) return false;
            p = Pixel(a + (b - a) * lo);
            q = Pixel(a + (b - a) * hi);
            return true;
        }
    }
}
