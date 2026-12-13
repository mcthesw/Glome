#nullable enable
using System;

namespace Glome.Core;

// Intersections of the positive homogeneous cone with the unit 3-sphere.
// All candidate features use ambient unit vectors, including finite edges and rims.
internal sealed class ProxyBoundary
{
    internal readonly D4[] Faces;
    private readonly D4 _pole, _radialX, _radialZ, _axis;
    private readonly bool _round;
    private readonly D4 _capCentre;
    private readonly double _capCos, _capSin;
    internal bool MayIntersect(D4 centre, double sin, double cos) =>
        _capCos <= 0 || centre.Dot(_capCentre) >= _capCos * cos - _capSin * sin - 2e-14;
    private readonly record struct Edge(D4 A, D4 B, D4 Along, D4 Reverse, int Faces);
    private readonly Edge[] _edges;
    private readonly D4[] _corners;
    private readonly SphericalEllipse _lower, _upper, _side;

    internal ProxyBoundary(D4 pole, D4 x, D4 y, D4 z, D4 half, bool round)
    {
        _pole = pole;
        _round = round;
        _radialX = x/half.X;
        _radialZ = z/half.Z;
        Faces = [(x-pole*half.X).Unit(), (-x-pole*half.X).Unit(),
                 (z-pole*half.Z).Unit(), (-z-pole*half.Z).Unit(),
                 (y-pole*half.Y).Unit(), (-y-pole*half.Y).Unit()];
        // Dual basis of the inverse projective transform; pole.dot(point) = 1.
        static D4 Dual(D4 row, D4 a, D4 b, D4 c)
        {
            D4 v = D4.Hodge(a,b,c);
            return v/v.Dot(row);
        }
        D4 origin = Dual(pole,x,y,z), dx = Dual(x,y,z,pole)*half.X;
        D4 dy = Dual(y,x,z,pole), dz = Dual(z,x,y,pole)*half.Z;
        D4 bottom = origin - dy*half.Y, top = origin + dy*half.Y;
        _axis = dy.Unit();
        _lower = new(bottom,dx,dz);
        _upper = new(top,dx,dz);
        _side = new(origin.Reject(_axis),dx.Reject(_axis),dz.Reject(_axis));
        _corners = round ? [] : new D4[8];
        // Both solids lie inside the positive cone spanned by these eight box corners.
        _capCentre = origin.Unit();
        _capCos = 1;
        for (int i = 0; i < 8; i++)
        {
            var corner = (((i&4)==0 ? bottom : top) + ((i&2)==0 ? -dx : dx) + ((i&1)==0 ? -dz : dz)).Unit();
            if (!round) _corners[i] = corner;
            _capCos = Math.Min(_capCos, corner.Dot(_capCentre));
        }
        _capSin = Math.Sqrt(Math.Max(0, 1 - _capCos * _capCos));
        _edges = round ? [] : new Edge[12];
        int edge = 0;
        for (int i = 0; i < _corners.Length; i++)
        for (int bit = 1; bit <= 4; bit *= 2)
        {
            if ((i & bit) != 0) continue;
            D4 a = _corners[i], b = _corners[i | bit];
            int mask = (bit == 1 ? 0 : 1 << ((i & 1) == 0 ? 3 : 2))
                     | (bit == 2 ? 0 : 1 << ((i & 2) == 0 ? 1 : 0))
                     | (bit == 4 ? 0 : 1 << ((i & 4) == 0 ? 5 : 4));
            _edges[edge++] = new(a, b, b.Reject(a).Unit(), a.Reject(b), mask);
        }
    }

    private bool Within(D4 p)
    {
        foreach (D4 f in Faces) if (f.Dot(p) > 2e-14) return false;
        return !_round || double.Hypot(_radialX.Dot(p),_radialZ.Dot(p)) <= _pole.Dot(p) + 2e-14;
    }

    internal (double Angle, D4 Plane) Distance(D4 p)
    {
        if (!_round) return BoxDistance(p);
        bool inside = Within(p);
        double best = double.PositiveInfinity;
        D4 nearest = default, support = default;
        void Candidate(D4 q, D4 plane = default)
        {
            double chord = (q-p).Dot(q-p);
            if (chord < best) { nearest = q; best = chord; support = plane; }
        }
        // A valid projection onto a violated support plane attains its lower bound.
        for (int i = 4; i < Faces.Length; i++)
        {
            D4 f = Faces[i];
            double signed = f.Dot(p);
            D4 projection = p.Reject(f);
            if (projection.Length < 1e-14) continue;
            D4 q = projection.Unit();
            if (!Within(q)) continue;
            if (signed >= 0) return (Math.Asin(Math.Clamp(signed,0,1)), f);
            Candidate(q,f);
        }
        // The infinite side is ruled by great circles through the axis.
        // Optimize in its perpendicular section, then clip the generator to the caps.
        D4 u = _side.Nearest(p.Reject(_axis));
        D4 projected = u*p.Dot(u) + _axis*p.Dot(_axis);
        if (p.Dot(u) > 0 && projected.Length > 0)
        {
            D4 q = projected.Unit();
            if (Faces[4].Dot(q) <= 1e-14 && Faces[5].Dot(q) <= 1e-14)
            {
                D4 sideNormal = (_radialX*_radialX.Dot(q) + _radialZ*_radialZ.Dot(q) - _pole*_pole.Dot(q)).Unit();
                Candidate(q,sideNormal);
            }
        }
        Candidate(_lower.Nearest(p));
        Candidate(_upper.Nearest(p));
        double angle = nearest.AngleTo(p);
        if (support == default)
        {
            D4 n = p.Reject(nearest);
            support = n.Length > 1e-14 ? n.Unit() * (inside ? -1 : 1) : Faces[4];
        }
        return (inside ? -angle : angle, support);
    }

    // If a whole axis is outside one face, its minimum positive distance
    // to a face interior is at an axis endpoint (sine is concave there).
    // Once endpoint minima are ruled out, only box edges and corners remain.
    internal bool TryClosestEdge(AxisSegment axis, out D4 point)
    {
        point = default;
        if (_round) return false;
        int visible = 0;
        bool separated = false;
        for (int i = 0; i < Faces.Length; i++)
        {
            double a = Faces[i].Dot(axis.Head), b = Faces[i].Dot(axis.Base);
            if (Math.Max(a, b) > 0) visible |= 1 << i;
            separated |= Math.Min(a, b) > 0;
        }
        if (!separated) return false;
        var search = new AxisEdgeSearch(axis);
        foreach (var edge in _edges)
            if ((edge.Faces & visible) != 0) search.Test(edge.A, edge.B, edge.Along, edge.Reverse);
        point = search.Point;
        return point != default;
    }

    private (double Angle, D4 Plane) BoxDistance(D4 p)
    {
        int outside = 0, nearestFace = 0;
        double largest = double.NegativeInfinity;
        for (int i = 0; i < Faces.Length; i++)
        {
            double height = Faces[i].Dot(p);
            if (height > 0) outside |= 1 << i;
            if (height > largest) (largest, nearestFace) = (height, i);
        }
        if (outside == 0) return (Math.Asin(Math.Clamp(largest, -1, 1)), Faces[nearestFace]);
        // The closest boundary point must belong to a visible face. Each
        // face projection is either interior, on an edge, or at a corner.
        for (int i = 0; i < Faces.Length; i++)
        {
            if ((outside & (1 << i)) == 0) continue;
            var projected = p.Reject(Faces[i]);
            if (projected.Length > 1e-14 && Within(projected.Unit()))
                return (Math.Asin(Math.Clamp(Faces[i].Dot(p), 0, 1)), Faces[i]);
        }
        double best = double.PositiveInfinity;
        D4 nearest = default;
        foreach (var edge in _edges)
        {
            if ((edge.Faces & outside) == 0) continue;
            double along = p.Dot(edge.Along);
            var q = along <= 0 ? edge.A : p.Dot(edge.Reverse) <= 0 ? edge.B :
                (edge.A * p.Dot(edge.A) + edge.Along * along).Unit();
            var delta = p - q;
            double squared = delta.Dot(delta);
            if (squared < best) (best, nearest) = (squared, q);
        }
        var n = p.Reject(nearest);
        return (Math.Atan2(n.Length, p.Dot(nearest)), n.Length < 1e-14 ? Faces[nearestFace] : n.Unit());
    }

}
