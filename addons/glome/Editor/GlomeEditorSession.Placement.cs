#nullable enable
#if TOOLS
using System;
using System.Collections.Generic;
using System.Linq;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private bool DisplayRay(Vector2 position, out ArcRay ray) => PickRay(position, out ray, out _, out _);

    private bool PickRay(Vector2 position, out ArcRay ray, out double lo, out double hi)
    {
        ray = default;
        lo = hi = 0;
        var size = ImageSize;
        if (displayedCamera == null || size.X <= 0 || size.Y <= 0) return false;
        var uv = (position - (_image.Size-size)/2)/size;
        var sample = new D2((Math.Floor(uv.X*displayedSize.X)+.5)/displayedSize.X,
            (Math.Floor(uv.Y*displayedSize.Y)+.5)/displayedSize.Y);
        var hit = displayedCamera.ScreenToRay(sample);
        (ray, lo, hi) = (hit.Ray, hit.TMin, hit.TMax);
        return hit.Valid;
    }

    private void SelectPicked(Node? source,bool extend = false)
    {
        var target = GlomeNodeEditing.EditableTarget(source, plugin.GetTree().EditedSceneRoot);
        var selection = EditorInterface.Singleton.GetSelection();
        syncingSelection = true;
        try
        {
            if (!extend) selection.Clear();
            if (target != null && GlomeChart.SpaceOf(target) == _space)
            {
                if (!selection.GetSelectedNodes().Contains(target)) selection.AddNode(target);
                if (!extend) EditorInterface.Singleton.InspectObject(target);
            }
        }
        finally { syncingSelection = false; }
        SelectionChanged();
    }

    private void Pick(Vector2 position,bool extend)
    {
        if (PickDevice(position,extend) || PickAnchorPin(position,extend)) return;
        if (!PickRay(position, out var ray, out var lo, out var hi)) return;
        var snapshot = displayedBake!;
        var hit = displayedCamera!.VisibleSurface(snapshot.Geometry,ray,lo,hi);
        if (!IsMap)
        {
            if (hit.Kind != HitKind.Miss) _pivot = ray.At(hit.T);
            else VirtualPivot();
            UpdateDistance();
        }
        Node? source = null;
        if (hit.Kind == HitKind.Triangle)
            source = snapshot.AuthoringSources is { } sources
                ? sources.SourceForTriangle(hit.Triangle) : snapshot.TriangleOwners?[hit.Triangle];
        SelectPicked(source,extend);
    }

    private bool CursorPoint(Vector2 position,out D4 point,out bool surface)
    {
        point = default;
        surface = false;
        if (displayedBake == null || !PickRay(position,out var ray,out var lo,out var hi)) return false;
        var hit = displayedCamera!.VisibleSurface(displayedBake.Geometry,ray,lo,hi);
        surface = hit.Kind != HitKind.Miss;
        if (!surface && !displayedCamera.IsMap) return false;
        point = ray.At(surface ? hit.T : displayedCamera.Mode == S3ProjectionMode.CrossSection ? hi/2 : 0);
        return true;
    }

    private void TeleportAt(Vector2 position)
    {
        if (!CursorPoint(position,out var point,out _)) return;
        var from = _horizon;
        var axis = point.Reject(from.P);
        var frame = from.Travel(axis.Length > 1e-12 ? axis.Unit() : from.Right,from.P.AngleTo(point));
        SetView(GlomeAuthoring.Focus(GlomeAuthoring.Level(frame, ViewGround),_space!.Radius,0,lens),point);
    }

    private D4? hoverPoint;

    private void ClearHover()
    {
        hover.Text = "";
        hover.TooltipText = "";
        if (!hoverPoint.HasValue) return;
        hoverPoint = null;
        overlay.QueueRedraw();
    }

    private void UpdateHover(Vector2 position)
    {
        if (flying || drag != null || _spanDrag != null ||
            !CursorPoint(position, out var point, out bool hit) || displayedCamera == null)
        {
            ClearHover();
            return;
        }
        hoverPoint = point;
        var cam = displayedCamera!;
        double r = cam.Radius;
        var basis = cam.RayBasis;
        string layer = hit ? "Surface hit" : cam.Mode == S3ProjectionMode.CrossSection ? "Section midplane" : "Cut shell";
        if (cam.Mode == S3ProjectionMode.CrossSection)
        {
            var projected = point.Reject(basis.Right).Unit();
            double station = Math.PI + Math.Atan2(projected.Dot(basis.Back),projected.Dot(basis.P));
            hover.Text = $"s {station*r:0.0} m / h {Math.Asin(Math.Clamp(projected.Y,-1,1))*r:0.0} m | {layer}";
        }
        else
        {
            var q = point.Reject(D4.Up);
            double lon = Math.Atan2(q.X,q.W), lat = Math.Atan2(q.Z,Math.Sqrt(q.X*q.X+q.W*q.W));
            hover.Text = $"lon {double.RadiansToDegrees(lon):0.#}° / lat {double.RadiansToDegrees(lat):0.#}° | d(O) {r*point.AngleTo(D4.Pole):0.#} / d(-O) {r*point.AngleTo(-D4.Pole):0.#} m | {layer}";
        }
        hover.TooltipText = hover.Text;
        if (Shows(OverlayItem.CursorGuides)) overlay.QueueRedraw();
    }

    private bool CanPlace(Vector2 position, string[] paths)
    {
        var root = plugin.GetTree().EditedSceneRoot;
        return CanEditView && _space != null && root != null && (_space == root || GlomeNodeEditing.EditableTarget(_space, root) == _space) &&
            displayedBake == _bake && DisplayRay(position, out _) && !paths.Contains(root.SceneFilePath);
    }

    private void Place(Vector2 position, string[] paths)
    {
        if (!CanEditView || !DisplayRay(position, out var ray)) return;
        var scene = plugin.GetTree().EditedSceneRoot;
        var target = GlomeScenePlacement.Surface(ray, displayedBake!.Geometry.Trace(ray), displayedBake, displayed);
        var chart = GlomeAuthoring.AnchorOf(Selected);
        if (chart != null && (chart.SceneFilePath.Length != 0 && !scene.IsEditableInstance(chart) ||
            GlomeNodeEditing.EditableTarget(chart, scene) != chart)) chart = null;
        List<GlomeInsertion> insertions = [];
        foreach (string path in paths)
        {
            var packed = ResourceLoader.Load<PackedScene>(path);
            if (packed == null || GlomeScenePlacement.Instance(packed, _space!, chart, target) is not { } insertion)
            {
                foreach (var item in insertions) item.Root.Free();
                Message("Place a 3D scene inside the selected chart's forward hemisphere, or clear the selection.");
                return;
            }
            if (GlomeScenePlacement.Snap(insertion, _space!.Radius, socketTargets, Input.IsKeyPressed(Key.Alt)) is { } joint)
            {
                placementJoint = joint;
                placementCueUntil = _time + 1;
            }
            insertions.Add(insertion);
        }
        Insert("Place S³ scene", insertions);
    }

    private void Insert(string title, IReadOnlyList<GlomeInsertion> insertions)
    {
        GlomeScenePlacement.Insert(plugin.GetUndoRedo(), EditorInterface.Singleton.GetSelection(),
            plugin.GetTree().EditedSceneRoot, title, insertions);
        _image.GrabFocus();
    }
}
#endif
