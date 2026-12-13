#nullable enable
#if TOOLS
using System;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal sealed class GlomeSightline
{
    internal const int MaxBounces = 8;
    internal readonly record struct Segment(ArcRay Ray, RayHit Hit, int Start, int End);
    private readonly Segment[] _segments = new Segment[MaxBounces + 1];
    // A full turn needs four quarter arcs and their common starting point.
    private readonly D4[] _points = new D4[(MaxBounces + 1) * 5];
    private readonly Predicate<int> _isEmitter;
    private S3BakeSnapshot? _snapshot;
    private Node3D? _selection;
    private ulong _instance;
    private ArcRay _key;
    private Predicate<GeodesicTriangle>? _isMirror;
    private int _count;
    internal ReadOnlySpan<Segment> Segments => _segments.AsSpan(0, _count);
    internal D4 Point(int index) => _points[index];
    internal double Metres { get; private set; }

    internal GlomeSightline() => _isEmitter = IsEmitter;

    internal void Clear()
    {
        _snapshot = null;
        _selection = null;
        _isMirror = null;
        _count = 0;
    }

    private bool IsEmitter(int triangle)
    {
        var source = _snapshot!.AuthoringSources?.SourceForTriangle(triangle) ?? _snapshot.TriangleOwners?[triangle];
        return GodotObject.IsInstanceValid(source) && (source == _selection || _selection!.IsAncestorOf(source));
    }

    // Quantize only the cache key. Trace from the original unit frame, including during a drag.
    private static D4 Quantize(D4 v) => new(Math.Round(v.X * 1e8), Math.Round(v.Y * 1e8),
        Math.Round(v.Z * 1e8), Math.Round(v.W * 1e8));

    internal bool Update(S3BakeSnapshot snapshot, Node3D selection, ArcRay ray, Predicate<GeodesicTriangle>? isMirror)
    {
        var key = new ArcRay(Quantize(ray.P), Quantize(ray.D));
        ulong instance = selection.GetInstanceId();
        if (ReferenceEquals(snapshot, _snapshot) && instance == _instance && key == _key && _isMirror == isMirror) return false;
        (_snapshot, _selection, _instance, _key) = (snapshot, selection, instance, key);
        _isMirror = isMirror;
        Metres = 0;
        _count = 0;
        int departed = -1, next = 0;
        while (_count < _segments.Length)
        {
            var hit = snapshot.Geometry.Trace(ray, hi: Math.Tau, ignoredTriangle: departed,
                excludeHit: _count == 0 ? _isEmitter : null);
            int start = next;
            _points[next++] = ray.P;
            for (double t = Math.PI / 2; t < hit.T; t += Math.PI / 2)
                _points[next++] = ray.At(t);
            _points[next++] = ray.At(hit.T);
            _segments[_count++] = new(ray, hit, start, next - 1);
            Metres += hit.T * snapshot.Geometry.Radius;
            if (_count == _segments.Length || hit.Kind != HitKind.Triangle) break;
            var tri = snapshot.Geometry.Triangles[hit.Triangle];
            bool mirror = isMirror?.Invoke(tri) ?? snapshot.Materials?.IsMirror(tri.Material) ?? false;
            if (!mirror || tri.Reflect(ray, hit.T) is not { } reflected) break;
            departed = hit.Triangle;
            ray = reflected;
        }
        return true;
    }
}
#endif
