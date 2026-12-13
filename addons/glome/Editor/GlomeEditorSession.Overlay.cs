#nullable enable
#if TOOLS
using System;
using System.Linq;
using Godot;
using Glome.Core;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private readonly Label _location = HudLabel(), _distortion = HudLabel(), _delta = HudLabel();
    private (S3Anchor3D Node, S3Frame Pose)[] _pins = [];
    private GlomeWireframe? _bounds;
    private GlomeAuthoring.Extent _extent;
    private double _arcDelta, _angleDelta;

    private static Label HudLabel()
    {
        var label = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        return label;
    }

    private void CacheAnchors(double radius)
    {
        socketTargets = GlomeSocketSnap.Targets(_space!);
        _charts = GlomeChart.Descendants(_space!).OfType<S3Anchor3D>().ToArray();
        _pins = _charts.Select(a => (a, GlomeAuthoring.Pivot(a, radius))).ToArray();
        _devices = GlomeChart.Descendants(_space!).OfType<Node3D>().Where(n => n is S3Camera3D or DirectionalLight3D or OmniLight3D).ToArray();
    }

    private void RefreshSelectionExtent()
    {
        _extent = _space != null && GodotObject.IsInstanceValid(selected)
            ? GlomeAuthoring.Measure(selected!, _space.Radius) : default;
        RefreshBounds();
        UpdateHud();
    }

    private void RefreshBounds() => _bounds = _bake != null && GodotObject.IsInstanceValid(selected)
        && Shows(OverlayItem.SelectionBounds) ? GlomeWireframe.Capture(selected!, _bake, bounds: true) : null;

    private void UpdateHud()
    {
        if (_space == null || _bake == null) return;
        double r = _space.Radius;
        _location.Text = $"R = {r:0.##} m | 2πR = {Math.Tau*r:0.0} m";
        _delta.Visible = drag != null;
        if (drag != null) _delta.Text = $"Δ {_arcDelta:0.00} m / {double.RadiansToDegrees(_angleDelta):0.0}°";
        _distortion.Modulate = Colors.White;
        if (!GodotObject.IsInstanceValid(selected)) { _distortion.Text = ""; return; }
        var pivot = _spanDrag?.Preview.Start ?? drag?.PreviewPivot ?? Pivot(selected!);
        double theta = pivot.P.AngleTo(D4.Pole);
        if (GodotObject.IsInstanceValid(pairEnd))
        {
            var b = Pivot(pairEnd!).P;
            double angle = pivot.P.AngleTo(b);
            string distance = Math.PI-angle < 1e-9 ? $"Antipodal (πR) {Math.PI*r:0.0} m"
                : $"{angle*r:0.0} m ({double.RadiansToDegrees(angle):0.0}°)";
            _distortion.Text = $"{selected!.Name} → {pairEnd!.Name}: {distance} | Δh {Height(b)-Height(pivot.P):0.00} m";
        }
        else
        {
            _distortion.Text = $"{selected!.Name} | Origin {theta*r:0.0} m / {double.RadiansToDegrees(theta):0.0}° | h {Height(pivot.P):0.00} m | chart {_extent.Compression(r):0.0}%";
            if (_extent.Distorted(r)) _distortion.Modulate = Colors.Orange;
            if (selected is S3GeodesicSpan3D span)
            {
                var layout = SelectedSpan(span);
                _distortion.Text += $" | L = {layout.Length:0.00} m | N = {layout.Bays}";
            }
        }
        _distortion.TooltipText = _distortion.Text;
        double Height(D4 point) => r*Math.Asin(Math.Clamp(point.Y,-1,1));
    }

    private bool AboveCut(D4 point) => displayedCamera is { Mode: S3ProjectionMode.EqualEarth or S3ProjectionMode.DualEquidistant } camera &&
        point.Y > Math.Sin(camera.CutHeight/camera.Radius);

    private void DrawPins()
    {
        if (!Shows(OverlayItem.AnchorPins) || displayedBake == null) return;
        foreach (var (anchor, cached) in _pins)
        {
            if (!GodotObject.IsInstanceValid(anchor) || !anchor.IsInsideTree()) continue;
            var pose = anchor == selected && drag != null ? drag.PreviewPivot : cached;
            if (!Project(pose.P, out var p)) continue;
            void Axis(D4 axis, Color color)
            {
                var end = new ArcRay(pose.P, axis).At(.42 / displayedBake.Geometry.Radius);
                Line(pose.P,end,color);
            }
            if (displayedCamera?.IsMap == false)
            {
                Axis(pose.Right,Colors.LightCoral);
                Axis(pose.Up,Colors.DarkSeaGreen);
                Axis(pose.Back,Colors.LightSkyBlue);
            }
            float width = anchor == selected ? 5 : 3.5f;
            Vector2[] diamond = [p + Vector2.Up * width, p + Vector2.Right * width, p + Vector2.Down * width,
                p + Vector2.Left * width, p + Vector2.Up * width];
            if (!AboveCut(pose.P)) overlay.DrawColoredPolygon(diamond[..4],Colors.Black);
            overlay.DrawPolyline(diamond, Colors.Black, 3, true);
            overlay.DrawPolyline(diamond, anchor == selected ? Colors.Gold : Colors.LightGray, 1, true);
        }
    }

    private bool PickAnchorPin(Vector2 mouse, bool extend)
    {
        if (!Shows(OverlayItem.AnchorPins) || displayedBake == null) return false;
        S3Anchor3D? hit = null;
        float best = 7*EditorScale;
        double arc = Math.PI;
        foreach (var (node, frame) in _pins)
        {
            if (!GodotObject.IsInstanceValid(node) || !node.IsInsideTree() || !Project(frame.P, out var pos)) continue;
            float pixels = pos.DistanceTo(mouse);
            double distance = displayed.P.AngleTo(frame.P);
            if (pixels > best || pixels == best && distance >= arc) continue;
            (hit, best, arc) = (node, pixels, distance);
        }
        if (hit == null) return false;
        SelectPicked(hit,extend);
        if (!IsMap) { _pivot = Pivot(hit).P; UpdateDistance(); }
        return true;
    }
}
#endif
