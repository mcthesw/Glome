#nullable enable
#if TOOLS
using System;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private readonly GlomeSightline _sightline = new();
    private readonly Label _opticalReadout = HudLabel();

    private void ClearSightline()
    {
        _sightline.Clear();
        _opticalReadout.Hide();
    }

    internal static void SampleGuideCircle(D4 pivot, D4 axis, Span<D4> points)
    {
        points[0] = points[4] = pivot;
        points[1] = axis;
        points[2] = -pivot;
        points[3] = -axis;
    }

    private void DrawAntipodeMarker(D4 target, Color color, string name)
    {
        bool onScreen = Project(target, out var screen);
        bool offSlice = false;
        if (!onScreen && displayedCamera is { Mode: S3ProjectionMode.CrossSection } section)
        {
            var planar = target.Reject(section.RayBasis.Right);
            offSlice = planar.Length > 1e-12 && Project(planar.Unit(), out screen);
        }
        if (!onScreen && !offSlice && displayedCamera is not { IsMap: false }) return;
        if (!onScreen && !offSlice)
        {
            var bearing = new Vector2((float)target.Dot(displayed.Right), -(float)target.Dot(displayed.Up));
            var half = ImageSize / 2 - Vector2.One * 16 * EditorScale;
            if (bearing.LengthSquared() < 1e-8f) bearing = Vector2.Down;
            screen = _image.Size / 2 + bearing / Math.Max(Math.Abs(bearing.X) / half.X, Math.Abs(bearing.Y) / half.Y);
        }
        float arm = 8 * EditorScale;
        overlay.DrawArc(screen, arm * .7f, 0, Mathf.Tau, 24, Colors.Black, 3.5f * EditorScale, true);
        if (AboveCut(target))
        {
            for (int i = 0; i < 4; i++)
                overlay.DrawArc(screen, arm * .7f, i * Mathf.Tau / 4, (i + .62f) * Mathf.Tau / 4, 8, color, 2 * EditorScale, true);
        }
        else overlay.DrawArc(screen, arm * .7f, 0, Mathf.Tau, 24, color, 2 * EditorScale, true);
        overlay.DrawLine(screen - Vector2.Right * arm, screen + Vector2.Right * arm, Colors.Black, 3 * EditorScale, true);
        overlay.DrawLine(screen - Vector2.Down * arm, screen + Vector2.Down * arm, Colors.Black, 3 * EditorScale, true);
        overlay.DrawLine(screen - Vector2.Right * arm, screen + Vector2.Right * arm, color, 1.5f * EditorScale, true);
        overlay.DrawLine(screen - Vector2.Down * arm, screen + Vector2.Down * arm, color, 1.5f * EditorScale, true);
        Caption(screen, onScreen ? name : offSlice ? $"{name} (off slice)" : $"{name} (offscreen)", color);
    }

    private void DrawCursorGuides()
    {
        if (hoverPoint is not { } cursor || !Shows(OverlayItem.CursorGuides) ||
            displayedBake == null || displayedCamera == null || flying || drag != null || _spanDrag != null) return;
        var cursorInk = new Color(.32f, .98f, 1f, .95f);
        var circleInk = new Color(.32f, .92f, 1f, .34f);
        var antipodeInk = new Color(1f, .42f, .90f, .98f);
        if (Project(cursor, out var cursorScreen))
        {
            float r = 4.5f * EditorScale;
            overlay.DrawArc(cursorScreen, r, 0, Mathf.Tau, 20, Colors.Black, 3 * EditorScale, true);
            overlay.DrawArc(cursorScreen, r, 0, Mathf.Tau, 20, cursorInk, 1.5f * EditorScale, true);
        }
        DrawAntipodeMarker(-cursor, antipodeInk, "-Cursor");

        D4 anchor = GodotObject.IsInstanceValid(selected) ? Pivot(selected!).P : D4.Pole;
        double angle = anchor.AngleTo(cursor);
        if (angle <= 1e-4) return;
        var fallback = GodotObject.IsInstanceValid(selected) ? -Pivot(selected!).Back : D4.Right;
        var arc = S3OverlayProjection.Between(anchor, cursor, fallback);
        if (Math.PI - angle >= 1e-3)
        {
            // Sweep the full live great circle faintly so the user sees the entire geodesic path
            // through both cursor and -cursor across the manifold, with the shortest arc highlighted.
            DrawArc(arc, Math.Tau, circleInk, 1, crossings: false);
            var label = DrawArc(arc, angle, cursorInk, 2.2f);
            if (Project(arc.At(angle / 2), out var mid)) label = mid;
            if (label is { } at)
            {
                string metric = Math.PI - angle < .026
                    ? $"Antipodal ({Math.PI * displayedBake.Geometry.Radius:0.0} m / 180°)"
                    : $"{angle * displayedBake.Geometry.Radius:0.0} m / {double.RadiansToDegrees(angle):0.0}°";
                Caption(at, metric, cursorInk, below: displayedCamera.Mode == S3ProjectionMode.CrossSection);
            }
        }
        else if (Project(cursor, out var at))
            Caption(at, $"Antipodal ({Math.PI * displayedBake.Geometry.Radius:0.0} m / 180°)", cursorInk, below: true);
    }

    private void DrawAuthoringGuides(S3Frame pivot)
    {
        bool guides = Shows(OverlayItem.GeodesicGuides);
        bool optics = Shows(OverlayItem.OpticalSightline);
        if (!optics || displayedBake == null || !ReferenceEquals(viewData?.Snapshot, displayedBake))
        {
            if (!_sightline.Segments.IsEmpty) ClearSightline();
            optics = false;
        }
        if ((!guides && !optics) || displayedBake == null) return;
        if (guides)
        {
            DrawArc(new(pivot.P,-pivot.Back),Math.Tau,Colors.LightSkyBlue);
            DrawArc(new(pivot.P,pivot.Right),Math.Tau,Colors.LightCoral);
            DrawAntipodeMarker(-pivot.P, Colors.Plum, "Antipode");
            if (GodotObject.IsInstanceValid(pairEnd))
            {
                var end = Pivot(pairEnd!).P;
                double angle = pivot.P.AngleTo(end);
                var arc = S3OverlayProjection.Between(pivot.P,end,-pivot.Back);
                var label = DrawArc(arc,angle,Colors.Gold,2);
                if (Project(arc.At(angle/2),out var mid)) label = mid;
                if (label is { } position)
                    Caption(position,Math.PI-angle < 1e-9 ? "Antipodal πR" :
                        $"{angle*displayedBake.Geometry.Radius:0.0} m / {double.RadiansToDegrees(angle):0.0}°",Colors.Gold,below: displayedCamera?.Mode == S3ProjectionMode.CrossSection);
            }
        }
        if (!optics) return;
        bool modelFront = selected is S3Anchor3D anchor && anchor.UsesModelFrontForSightline();
        if (_sightline.Update(displayedBake, selected!, new(pivot.P, modelFront ? pivot.Back : -pivot.Back), viewData!.IsMirror))
        {
            int bounces = _sightline.Segments.Length - 1;
            _opticalReadout.Text = $"Sightline ({(modelFront ? "+Z" : "−Z")})  |  {_sightline.Metres:0.00} m  |  {bounces} bounces";
            _opticalReadout.Show();
        }
        foreach (var segment in _sightline.Segments)
        {
            for (int i = segment.Start; i < segment.End; i++)
                Line(_sightline.Point(i), _sightline.Point(i + 1), Colors.Gold, 2);
            if (segment.Hit.Kind != HitKind.Miss && Project(_sightline.Point(segment.End), out var hit))
            {
                bool terminal = segment.End == _sightline.Segments[^1].End;
                overlay.DrawCircle(hit, 4, terminal ? Colors.Tomato : Colors.Gold);
            }
        }
        if (Project(pivot.P, out var origin)) overlay.DrawArc(origin, 5, 0, Mathf.Tau, 16, Colors.Aquamarine, 2, true);
    }

}
#endif
