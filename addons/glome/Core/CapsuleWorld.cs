#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Glome.Core;

public sealed partial class CapsuleWorld
{
    internal const double ContactTolerance = 0.00002;
    private const double Skin = ContactTolerance;
    private readonly CollisionProxy[] _proxies;
    private readonly int[] _slots;
    private sealed record Neighbourhood(D4 Centre, double Radius, int Revision, int[] Slots);
    private Neighbourhood? _nearby;
    // Repeated slide and step trials share the same initial spine. Cache only
    // distances to immutable triangles; floor masks and mutable proxies are still evaluated.
    private struct Witness
    {
        internal GeodesicTriangle? Face;
        internal AxisSegment Spine;
        internal bool Supporting;
        internal (D4 Point,double Distance,D4 Plane) Result;
    }
    [ThreadStatic] private static Witness[]? _witness;
    private StaticContactBake? _dynamicMesh;
    private readonly Predicate<D4>? _coversGround;
    public sealed class QueryCounters
    {
        public int Queries, Proxies, Triangles, Overlaps, Steps, Iterations;
    }
    public QueryCounters? Counters { get; set; }
    public double Radius { get; }
    public bool EquatorialGroundEnabled { get; }
    public bool GroundEnabled => EquatorialGroundEnabled;
    public S3Ground Ground { get; }
    public S3Gravity Gravity { get; }
    public int ProxyCount => _proxies.Length;
    internal ReadOnlySpan<CollisionFace> Faces => ContactMesh.Faces;
    internal StaticContactBake ContactMesh { get; }
    public int Revision { get; private set; }
    private int? _deckVersion;
    public int DynamicDeckVersion => _deckVersion ?? 0;
    private readonly bool _walkableFaces;
    private int _walkableProxies;
    public bool HasElevation => _dynamicMesh != null || _walkableFaces || _walkableProxies != 0;
    internal bool ContinuousGround => EquatorialGroundEnabled && _coversGround == null;

    public CapsuleWorld(double radius, IEnumerable<CollisionProxy> proxies, bool equatorialGroundEnabled = true,
        IEnumerable<CollisionFace>? surfaces = null, Predicate<int>? includeProxy = null, Predicate<D4>? coversGround = null,
        S3Ground ground = default, S3Gravity? gravity = null)
        : this(radius, proxies.ToArray(), equatorialGroundEnabled, surfaces, includeProxy, coversGround, null, ground, gravity) { }

    internal CapsuleWorld(double radius, CollisionProxy[] proxies, bool ground, IEnumerable<CollisionFace>? surfaces,
        Predicate<int>? includeProxy, Predicate<D4>? coversGround, StaticContactBake? cached,
        S3Ground surface = default, S3Gravity? gravity = null)
    {
        if (!double.IsFinite(radius) || radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        Radius = radius;
        EquatorialGroundEnabled = ground;
        Ground = surface;
        Gravity = gravity ?? S3Gravity.ForGround(surface);
        _proxies = proxies;
        _slots = Array.FindAll(Enumerable.Range(0, proxies.Length).ToArray(), includeProxy ?? (_ => true));
        ContactMesh = cached ?? StaticContactBake.Build(surfaces?.ToArray() ?? []);
        _walkableFaces = Array.Exists(ContactMesh.Faces, f => f.Walkable);
        _walkableProxies = _slots.Count(id => _proxies[id].WalkableTop);
        _coversGround = coversGround;
    }

    public void ReplaceProxy(int id, CollisionProxy replacement)
    {
        if (_proxies[id].WalkableTop != replacement.WalkableTop && Array.BinarySearch(_slots, id) >= 0)
            _walkableProxies += replacement.WalkableTop ? 1 : -1;
        _proxies[id] = replacement;
        Revision++;
    }

    public void SetDynamicDecks(int version, ConvexDeck[] decks)
    {
        if (_deckVersion == version) return;
        _dynamicMesh = decks.Length == 0 ? null : StaticContactBake.Build(decks.SelectMany(deck => deck.Faces()).ToArray());
        _deckVersion = version;
        Revision++;
    }

    // Successive sweep, floor and overlap probes usually share a small patch.
    // A replacement invalidates membership even when the player is stationary.
    private int[] Nearby(D4 centre, double bound)
    {
        var cached = _nearby;
        if (cached != null && cached.Revision == Revision && bound <= cached.Radius &&
            centre.Dot(cached.Centre) >= Math.Cos(cached.Radius - bound) + 2e-14) return cached.Slots;
        double radius = bound + 1.5 / Radius;
        if (radius >= Math.PI / 2) return _slots;
        var (sin, cos) = Math.SinCos(radius);
        var slots = Array.FindAll(_slots, id => _proxies[id].Solid.MayIntersect(centre, sin, cos));
        _nearby = new(centre, radius, Revision, slots);
        return slots;
    }

    // Both end spheres sweep along short arcs. Subdivide large changes of
    // orientation about the upper centre so the lower sphere describes the turn.
    public bool SweepCapsule(S3Capsule shape, S3Frame start, S3Frame end, out CapsuleHit hit)
    {
        double turn = start.At(end.P).Up.AngleTo(end.Up);
        int pieces = Math.Max(1, (int)Math.Ceiling(turn / 0.035));
        var previous = start;
        for (int i = 1; i <= pieces; i++)
        {
            double t = (double)i / pieces;
            var position = i == pieces ? end.P : (start.P * (1 - t) + end.P * t).Unit();
            var next = i == pieces ? end : start.At(position).AlignUp(end.At(position).Up, turn * t);
            if (Query(shape, previous, next, false, out hit))
            {
                hit = hit with { Fraction = (i - 1 + hit.Fraction) / pieces };
                return true;
            }
            previous = next;
        }
        hit = default;
        return false;
    }

    public bool ResolveOverlap(S3Capsule shape, S3Frame pose, out S3Frame clear)
    {
        if (Counters is {} stats) stats.Overlaps++;
        clear = pose;
        for (int pass = 0; pass < 12; pass++)
        {
            if (!Query(shape, clear, clear, false, out var hit) || hit.Penetration <= Skin) return true;
            var normal = hit.Normal.Reject(clear.P).Unit();
            clear = clear.Travel(normal, (hit.Penetration + Skin) / Radius);
        }
        return !Query(shape, clear, clear, false, out _);
    }

    // Query the lower hemisphere with an effective foot radius. The starting
    // support plane stays at the sole when the perch radius is reduced.
    public bool FindFloor(S3Frame sole, double distance, double perchRadius, out CapsuleHit hit)
    {
        var start = sole.Travel(sole.Up, perchRadius / Radius);
        var end = start.Travel(-start.Up, distance / Radius);
        return Query(new(perchRadius, 0), start, end, true, out hit);
    }

    public bool WithinReach(S3Frame shoulder, S3Capsule reach, int region, out CapsuleHit hit) =>
        Query(reach, shoulder, shoulder, false, out hit, region);

    private enum StepGeometry { All, Barriers, Treads }

    private bool Query(S3Capsule shape, S3Frame start, S3Frame end, bool floorOnly, out CapsuleHit result, int? region = null, bool nextEntry = false, StepGeometry step = StepGeometry.All)
    {
        if (Counters is {} stats) stats.Queries++;
        var a = AxisSegment.At(start, shape.AxisLength / Radius);
        var b = AxisSegment.At(end, shape.AxisLength / Radius);
        var centre = (a.Head + a.Base + b.Head + b.Base).Unit();
        double bound = Math.Max(Math.Max(centre.AngleTo(a.Head), centre.AngleTo(a.Base)),
            Math.Max(centre.AngleTo(b.Head), centre.AngleTo(b.Base))) + (shape.Radius + Skin) / Radius;
        var (sin, cos) = Math.SinCos(Math.Min(Math.PI / 2, bound));
        double rho = shape.Radius / Radius, tolerance = nextEntry ? 2e-13 : Skin / Radius;
        double offset = Math.Sin(rho), limit = Math.Sin(rho + tolerance);
        double clearPlane = Math.Max(offset - tolerance, Math.Sin(rho - tolerance));
        // Every point of the swept spherical axis lies within this distance
        // of its initial Euclidean chord. The sag term bounds normalization.
        var chord = a.Base - a.Head;
        double length2 = chord.Dot(chord);
        double motion = Math.Max((b.Head-a.Head).Length,(b.Base-a.Base).Length);
        double envelope = motion + 1 - Math.Max(0,cos) + rho + tolerance + 2e-12;
        double speedBound = motion / Math.Max(0.1, cos);
        double headBend = 2*(1-a.Head.Dot(b.Head)), baseBend = 2*(1-a.Base.Dot(b.Base));
        bool found = false;
        CapsuleHit best = default;

        var witnesses=_witness ??= new Witness[2048];
        void Test(CapsuleFeature obstacle,int face=-1, GeodesicTriangle? triangle=null)
        {
            if (floorOnly && !obstacle.CanSupport || !obstacle.MayReach(a, b, limit, clearPlane)) return;
            double t = 0;
            for (int iteration = 0; iteration < 40 && (!found || t <= best.Fraction + 1e-8); iteration++)
            {
                if (Counters is {} metrics) metrics.Iterations++;
                var current = t == 0 ? a : a.Toward(b, t);
                (D4 point,double distance,D4 plane) contact;
                if (t==0 && face>=0)
                {
                    ref var entry=ref witnesses[face & (witnesses.Length-1)];
                    if (entry.Face!=triangle || entry.Spine!=a)
                    {
                        entry.Face=triangle!;
                        entry.Spine=a;
                        entry.Result=obstacle.Closest(a);
                        var n=entry.Result.Plane;
                        entry.Supporting=n.Dot(entry.Face.A.V)<=2e-14 && n.Dot(entry.Face.B.V)<=2e-14 && n.Dot(entry.Face.C.V)<=2e-14;
                    }
                    contact=entry.Result;
                }
                else contact=obstacle.Closest(current);
                var (point,distance,plane)=contact;
                // When both final centres are on the clear side, the whole
                // ruled sweep stays there. This also permits tangential slides.
                // At a point probe's crossing, roundoff can select the back
                // of a two-sided face. Orient its normal toward the approach.
                if (nextEntry && rho == 0 && t > 0 && distance <= tolerance && plane.Dot(a.Head) < 0)
                    plane = -plane;
                double finish = Math.Min(plane.Dot(b.Head), plane.Dot(b.Base));
                if (nextEntry && t == 0 && distance < rho - 2e-12) return;
                if (distance >= rho - tolerance && finish >= offset - tolerance) return;
                if (distance <= rho + tolerance)
                {
                    var hit = obstacle.Hit(t, point, distance, plane, (rho - distance) * Radius);
                    if (obstacle.UsesGroundMask && _coversGround != null && !_coversGround(hit.Point)) return;
                    if (floorOnly && (!hit.Walkable || hit.WalkableNormal.Dot(start.Up) < 0.55 ||
                        hit.Normal.Dot(start.Up) < 0.05)) return;
                    if (!found || t < best.Fraction - 1e-8 || t <= best.Fraction + 1e-8 &&
                        (hit.Penetration > best.Penetration || hit.Walkable && !best.Walkable))
                    {
                        found = true;
                        best = hit;
                    }
                    return;
                }
                // Solve the first crossing of this support plane on the chord
                // of each centre. Normalization can only delay a positive offset.
                double Enter(D4 first, D4 last, double bend)
                {
                    double lo = plane.Dot(first), hi = plane.Dot(last);
                    if (hi >= offset || lo <= hi) return double.PositiveInfinity;
                    // |lerp(first,last,u)|² = 1 - 2(1-dot(first,last))u(1-u).
                    double u = Math.Clamp((lo - offset) / (lo - hi), t, 1);
                    for (int k = 0; k < (nextEntry ? 6 : 3); k++)
                    {
                        double length = Math.Sqrt(1 - bend * u * (1 - u));
                        u = Math.Clamp((lo - offset * length) / (lo - hi), t, 1);
                    }
                    return u;
                }
                // A curved axis can touch a finite edge before either endpoint
                // supplies a tight separating plane. Advance by a distance bound too.
                t = Math.Max(t + (distance - rho) / Math.Max(1e-14, speedBound),
                    Math.Min(Enter(a.Head, b.Head, headBend), Enter(a.Base, b.Base, baseBend)));
                if (t > 1) return;
                if (!double.IsFinite(t)) return;
            }
        }

        if (!region.HasValue)
        {
            if (GroundEnabled && step != StepGeometry.Barriers)
            {
                if (Ground.Kind == GroundKind.Equator) Test(CapsuleFeature.Ground);
                // A constrained stride follows an exact parallel level. Its
                // interpolation chord can cut the surface between clear feet.
                else if (step == StepGeometry.All && Math.Abs(Ground.HeightAngle(centre)) <= bound)
                    found = SweepGround(a, b, rho, speedBound, start.Up, floorOnly, nextEntry, out best);
            }
            foreach (int id in Nearby(centre, bound))
            {
                if (step != StepGeometry.All && _proxies[id].WalkableTop != (step == StepGeometry.Treads)) continue;
                if (bound < Math.PI / 2 && !_proxies[id].Solid.MayIntersect(centre, sin, cos)) continue;
                if (Counters is {} metrics) metrics.Proxies++;
                Test(new(_proxies[id], id));
            }
        }
        if (step != StepGeometry.Barriers)
        {
            TestMesh(ContactMesh, _proxies.Length);
            if (_dynamicMesh is { } decks) TestMesh(decks, _proxies.Length + Faces.Length);
        }
        void TestMesh(StaticContactBake mesh, int firstFace)
        {
            // A query thread may outlive the optical field. Only static faces
            // can enter its bounded witness cache.
            bool cacheWitness = mesh == ContactMesh;
            for (int i = 0; i < mesh.Nodes.Length;)
            {
                var node = mesh.Nodes[i];
                if (node.Cap.CosAlpha > 0 && centre.Dot(node.Cap.Center) < node.Cap.CosAlpha * cos - mesh.NodeSin[i] * sin)
                {
                    i = node.Escape;
                    continue;
                }
                for (int j = node.First; j < node.First + node.Count; j++)
                    if (!region.HasValue || mesh.Faces[j].Triangle.Surface == region)
                    {
                        var cap = mesh.Faces[j].Triangle.Cap;
                        if (bound < Math.PI / 2 && cap.CosAlpha > 0 &&
                            centre.Dot(cap.Center) < cap.CosAlpha * cos - mesh.FaceSin[j] * sin - 2e-14) continue;
                        if (bound < Math.PI / 2 && cap.CosAlpha > 0)
                        {
                            var delta = cap.Center - a.Head;
                            double along = length2 > 0 ? Math.Clamp(delta.Dot(chord)/length2, 0, 1) : 0;
                            var off = delta - chord*along;
                            double reach = envelope + mesh.FaceChord[j];
                            if (off.Dot(off) > reach*reach) continue;
                        }
                        // The witness is also a separating great plane for later,
                        // slightly different slide trials. Check the four endpoints;
                        // this certificate never assumes equal or rounded poses.
                        ref var witness=ref witnesses[(firstFace + j) & (witnesses.Length-1)];
                        if (cacheWitness && witness.Face==mesh.Faces[j].Triangle && witness.Supporting &&
                            CapsuleFeature.Clear(witness.Result.Plane,a,b,clearPlane+1e-12)) continue;
                        if (Counters is {} metrics) metrics.Triangles++;
                        Test(new(mesh.Faces[j], firstFace + j), cacheWitness ? firstFace + j : -1, mesh.Faces[j].Triangle);
                    }
                i++;
            }
        }
        result = best;
        return found;
    }
}
