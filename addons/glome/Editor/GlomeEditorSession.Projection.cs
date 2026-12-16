#nullable enable
#if TOOLS
using System;
using System.Collections.Generic;
using Glome.Core;
using Godot;
using Dict = Godot.Collections.Dictionary;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private S3ProjectionMode projection = S3ProjectionMode.EqualEarth;
    private S3Frame ground = S3Frame.Identity;
    private double zoom = 1, cut = 1.5, azimuth, thickness = S3ViewportCamera.DefaultSectionHalfThickness, sectionHeight;
    private readonly HBoxContainer mapBar = new(), perspectiveBar = new(), cutBar = new(), sectionBar = new();
    private readonly Dictionary<S3ProjectionMode, Button> projectionButtons = [];
    private readonly Dictionary<S3ProjectionMode, (S3Frame Basis, double Zoom)> mapViews = [];
    private S3ProjectionMode lastMap = S3ProjectionMode.EqualEarth;
    private readonly HSlider cutSlider = new(), bearingSlider = new(), heightSlider = new(), thicknessSlider = new(), flySlider = new();
    private readonly SpinBox cutNumber = new(), bearingNumber = new(), heightNumber = new(), thicknessNumber = new(), flyNumber = new();
    private readonly Label mapZoom = new(), sectionZoom = new(), fovLabel = new();
    private readonly ScrollContainer parameters = new() { HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever,
        VerticalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };

    private S3ViewportCamera? displayedCamera;
    private bool IsMap => projection != S3ProjectionMode.Perspective;
    private bool CanEditView => !IsMap && displayedCamera is { IsMap: false };

    private S3ViewportCamera Camera(Vector2I size) => new(projection, IsMap ? ground : _view, _bake!.Geometry.Radius,
        size, lens, zoom, cut, azimuth: azimuth, sliceHalfThickness: thickness, sectionCenterHeight: sectionHeight);

    private void ProjectionMenu(PopupMenu parent)
    {
        var menu = new PopupMenu { Name = "Projection" };
        parent.AddSubmenuNodeItem("Projection", menu);
        foreach (var (mode, label) in Projections) menu.AddRadioCheckItem(label, (int)mode);
        Listen(menu, Window.SignalName.AboutToPopup, Callable.From(() =>
        {
            for (int i = 0; i < menu.ItemCount; ++i) menu.SetItemChecked(i, menu.GetItemId(i) == (int)projection);
        }));
        Listen(menu, PopupMenu.SignalName.IdPressed, Callable.From<long>(id => SetProjection((S3ProjectionMode)id)));
        FocusAfterMenu(menu);
    }

    private void AddMapControls()
    {
        var margin = new MarginContainer { ThemeTypeVariation = "MainToolBarMargin" };
        panel.AddChild(margin);
        margin.AddChild(mapBar);
        var group = new ButtonGroup();
        var switches = new HBoxContainer();
        switches.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        mapBar.AddChild(switches);
        int shortcut = 0;
        foreach (var (kind, label) in Projections)
        {
            int key = ++shortcut;
            string detail = kind switch
            {
                S3ProjectionMode.Perspective => "3D first-person perspective view for gizmo editing and camera fly-through.",
                S3ProjectionMode.EqualEarth => "Whole-world equal-area plan map. Drag to rotate, scroll to zoom, double-click to fly Perspective there.",
                S3ProjectionMode.DualEquidistant => "Two hemispheres side by side: Left disc = Near (O), Right disc = Far (-O). Every point's exact antipode sits at the same offset on the opposite disc. Double-click to fly Perspective there.",
                S3ProjectionMode.CrossSection => "Vertical great-circle elevation cut. Drag to pan, Shift-drag to rotate azimuth, double-click to fly Perspective there.",
                _ => label
            };
            var button = new Button { Text = kind switch { S3ProjectionMode.CrossSection => "Section",
                S3ProjectionMode.DualEquidistant => "Dual", _ => label }, ButtonGroup = group, ToggleMode = true,
                TooltipText = $"{label} ({key}): {detail} Tab toggles Perspective / last map." };
            projectionButtons.Add(kind,button);
            switches.AddChild(button);
            Listen(button,BaseButton.SignalName.Pressed,Callable.From(() => { SetProjection(kind); FocusViewport(); }));
        }
        switches.AddThemeConstantOverride("separation", Mathf.RoundToInt(4 * EditorScale));
        mapBar.AddChild(new VSeparator());
        var previous = new Button { Text = "‹", TooltipText = "Scroll parameters left", Visible = false };
        var next = new Button { Text = "›", TooltipText = "Scroll parameters right", Visible = false };
        mapBar.AddChild(previous);
        mapBar.AddChild(parameters);
        mapBar.AddChild(next);
        Listen(previous,BaseButton.SignalName.Pressed,Callable.From(() => parameters.ScrollHorizontal -= Mathf.RoundToInt(120*EditorScale)));
        Listen(next,BaseButton.SignalName.Pressed,Callable.From(() => parameters.ScrollHorizontal += Mathf.RoundToInt(120*EditorScale)));
        var scroll = parameters.GetHScrollBar();
        Listen(scroll,Godot.Range.SignalName.Changed,Callable.From(() =>
        {
            float reclaimed = previous.Visible ? previous.Size.X+next.Size.X+2*mapBar.GetThemeConstant("separation") : 0;
            previous.Visible = next.Visible = scroll.MaxValue > scroll.Page + reclaimed + 1;
        }));
        var bars = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        parameters.AddChild(bars);
        foreach (var bar in new[] { perspectiveBar, cutBar, sectionBar })
        {
            bar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            bars.AddChild(bar);
        }
        perspectiveBar.AddChild(fovLabel);
        Pair(perspectiveBar,"Fly",flySlider,flyNumber,"m/s",v => SetSpeed(v));
        flyNumber.MinValue = .25;
        flyNumber.MaxValue = 128;
        flyNumber.Step = .01;
        perspectiveBar.AddChild(new VSeparator());
        ActionButton(perspectiveBar,"Level","Level the horizon",() => SetView(GlomeAuthoring.Level(_view, ViewGround),null));
        ActionButton(perspectiveBar,"Origin","Go to the world origin",() => SetView(S3Frame.Identity,null));
        ActionButton(perspectiveBar,"Antipode","Move to the opposite viewpoint",() => SetView(GlomeAuthoring.Opposite(_view),-_pivot));
        ActionButton(perspectiveBar,"From 3D","Use the 3D editor camera",From3D);

        Pair(cutBar,"Cut h",cutSlider,cutNumber,"m",v => { cut = v; dirty = true; });
        ActionButton(cutBar,"Reset","Reset Cut h to 1.5 m",() => cutNumber.Value = 1.5);
        ActionButton(cutBar,"Above Roof","Place the cut above the highest geometry",() =>
        {
            if (_bake == null) return;
            cutNumber.Value = S3ViewportCamera.AboveRoof(_bake.Geometry);
        });
        cutBar.AddChild(new VSeparator());
        cutBar.AddChild(mapZoom);
        ActionButton(cutBar,"Fit","Fit the whole map",() => { zoom = 1; SyncMapControls(); dirty = true; });
        Pair(sectionBar,"Azimuth",bearingSlider,bearingNumber,"°",v =>
        {
            azimuth = Math.IEEERemainder(double.DegreesToRadians(v),Math.Tau);
            if (v == 360) bearingNumber.SetValueNoSignal(0);
            dirty = true;
        });
        bearingNumber.MaxValue = 360;
        bearingNumber.Step = .1;
        Pair(sectionBar,"Center h",heightSlider,heightNumber,"m",v => { sectionHeight = v; dirty = true; });
        Pair(sectionBar,"Half-thick ±",thicknessSlider,thicknessNumber,"m",v => { thickness = v; dirty = true; });
        sectionBar.AddChild(sectionZoom);
        ActionButton(sectionBar,"Reset","Reset section azimuth, center height and half-thickness",() =>
        {
            azimuth = sectionHeight = 0;
            thickness = S3ViewportCamera.DefaultSectionHalfThickness;
            SyncMapControls();
            dirty = true;
        });
    }

    private void Pair(Container parent, string label, HSlider slider, SpinBox number, string unit, Action<double> changed)
    {
        parent.AddChild(new Label { Text = label });
        slider.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        slider.AccessibilityName = number.AccessibilityName = label;
        parent.AddChild(slider);
        number.Format = $"%s {unit}";
        number.GetLineEdit().AddThemeConstantOverride("minimum_character_width",4);
        number.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        parent.AddChild(number);
        number.Share(slider);
        Listen(number,Godot.Range.SignalName.ValueChanged,Callable.From(changed));
    }

    private void ActionButton(Container bar,string label,string tip,Action action)
    {
        var button = new Button { Text = label, TooltipText = tip };
        bar.AddChild(button);
        Listen(button,BaseButton.SignalName.Pressed,Callable.From(() => { action(); FocusViewport(); }));
    }

    private void MeasureStrip()
    {
        int groupGap = Mathf.RoundToInt(6 * EditorScale);
        int buttonGap = Mathf.RoundToInt(4 * EditorScale);
        mapBar.AddThemeConstantOverride("separation", groupGap);
        if (mapBar.GetChildCount() > 0 && mapBar.GetChild(0) is HBoxContainer switches)
            switches.AddThemeConstantOverride("separation", buttonGap);
        foreach (var bar in new[] { perspectiveBar, cutBar, sectionBar })
            bar.AddThemeConstantOverride("separation", groupGap);
        foreach (var slider in new[] { cutSlider, flySlider, bearingSlider, heightSlider, thicknessSlider })
            slider.CustomMinimumSize = new(Mathf.RoundToInt((slider == cutSlider ? 130 : slider == flySlider ? 72 : 47)*EditorScale),0);
        float height = Math.Max(perspectiveBar.GetCombinedMinimumSize().Y,
            Math.Max(sectionBar.GetCombinedMinimumSize().Y,cutBar.GetCombinedMinimumSize().Y));
        mapBar.CustomMinimumSize = parameters.CustomMinimumSize = new(0,height);
    }

    private static float EditorScale => EditorInterface.Singleton.GetEditorScale();

    private (S3Frame Basis, double Zoom) MapView(S3ProjectionMode kind) =>
        kind == projection ? (ground, zoom) : mapViews.GetValueOrDefault(kind,(S3Frame.Identity,1d));

    private void ResetMap()
    {
        mapViews.Clear();
        lastMap = S3ProjectionMode.EqualEarth;
        ground = S3Frame.Identity;
        zoom = 1;
        // Map heights keep the equatorial datum. Start above the highest
        // latitude of the selected level so a positive cap is visible.
        cut = 1.5 + (_bake is { Geometry.GroundEnabled: true } bake
            ? Math.Max(0, bake.Ground.Angle) * bake.Geometry.Radius : 0);
        azimuth = sectionHeight = 0;
        thickness = S3ViewportCamera.DefaultSectionHalfThickness;
    }

    private void SetProjection(S3ProjectionMode value, double? restoredZoom = null)
    {
        StopFly();
        CancelDrag();
        _focus = null;
        if (restoredZoom.HasValue) zoom = restoredZoom.Value;
        else if (value != projection)
        {
            if (IsMap) mapViews[projection] = (ground,zoom);
            if (value != S3ProjectionMode.Perspective) (ground,zoom) = MapView(value);
        }
        if (value != S3ProjectionMode.Perspective) lastMap = value;
        ClearHover();
        projection = value;
        ClearSightline();
        SyncMapControls();
        dirty = true;
    }

    private void SyncMapControls()
    {
        bool ready = _bake != null;
        foreach (var (tool,button) in _toolButtons)
        {
            button.Disabled = IsMap && tool != GizmoTool.Select;
            button.TooltipText = $"{tool} ({("QWER"[(int)tool])})" + (button.Disabled ? " / Perspective mode only" : "");
            button.SetPressedNoSignal(IsMap ? tool == GizmoTool.Select : tool == _tool);
        }
        _snap.Disabled = IsMap;
        _snap.TooltipText = IsMap ? "Snap / Perspective mode only" : "Snap to 0.5 m or 15°. Ctrl snaps temporarily.";
        foreach (var (kind,button) in projectionButtons)
        {
            button.SetPressedNoSignal(kind == projection);
            button.SelfModulate = kind == projection ? new Color(.65f,.84f,1) : Colors.White;
        }
        perspectiveBar.Visible = !IsMap;
        sectionBar.Visible = projection == S3ProjectionMode.CrossSection;
        cutBar.Visible = IsMap && !sectionBar.Visible;
        foreach (var bar in new[] { perspectiveBar,cutBar,sectionBar })
            foreach (var child in bar.GetChildren())
            {
                if (child is Button button) button.Disabled = !ready;
                if (child is Slider slider) slider.Editable = ready;
                if (child is SpinBox box) box.Editable = ready;
            }
        mapZoom.Text = sectionZoom.Text = $"Zoom {zoom:0.##}×";
        fovLabel.Text = $"FOV {lens:0.#}°";
        flyNumber.SetValueNoSignal(speed);
        if (!ready) return;
        double limit = S3ViewportCamera.HeightLimit(_bake!.Geometry.Radius);
        double step = Math.Min(.05,limit/10);
        double wantedCut = cut, wantedThickness = thickness, wantedHeight = sectionHeight;
        foreach (var box in new[] { cutNumber,heightNumber,thicknessNumber })
        {
            // The analytic limit is generally an irrational number. Snap-free shared values
            // preserve exact reset heights while the arrows still advance in metric increments.
            box.Step = 0;
            box.CustomArrowStep = step;
            box.MinValue = box == thicknessNumber ? step : -limit;
            box.MaxValue = limit;
        }
        cutNumber.SetValueNoSignal(Math.Clamp(wantedCut,-limit,limit));
        heightNumber.SetValueNoSignal(Math.Clamp(wantedHeight,-limit,limit));
        thicknessNumber.SetValueNoSignal(Math.Clamp(wantedThickness,step,limit));
        cut = cutNumber.Value;
        sectionHeight = heightNumber.Value;
        thickness = thicknessNumber.Value;
        bearingNumber.SetValueNoSignal((double.RadiansToDegrees(azimuth)+360)%360);
    }

    private bool CenterMap(D4 point)
    {
        var horizontal = point.Reject(D4.Up);
        if (horizontal.Length < 1e-12) return false;
        var q = horizontal.Unit();
        var toward = q.Reject(ground.P);
        if (toward.Length > 1e-14 || ground.P.Dot(q) < 0)
            ground = ground.Travel(toward.Length > 1e-14 ? toward.Unit() : ground.Right, ground.P.AngleTo(q)).Orthonormalized();
        if (projection == S3ProjectionMode.CrossSection)
            sectionHeight = Math.Atan2(point.Y,horizontal.Length)*_bake!.Geometry.Radius;
        SyncMapControls();
        dirty = true;
        return true;
    }

    private void MapInput(InputEvent input)
    {
        if (_bake == null || displayedCamera is not { IsMap: true } camera || camera.Mode != projection) return;
        if (input is InputEventMouseButton { Pressed: true } button)
        {
            _image.GrabFocus();
            if (button.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
                zoom = Math.Clamp(zoom*Math.Pow(1.2, button.Factor*(button.ButtonIndex == MouseButton.WheelUp ? 1 : -1)), .5, 32);
            else if (button.ButtonIndex == MouseButton.Left) {
                if (button.DoubleClick) TeleportAt(button.Position);
                else Pick(button.Position,button.ShiftPressed);
            }
            else return;
        }
        else if (input is InputEventMouseMotion motion && (motion.ButtonMask & (MouseButtonMask.Middle | MouseButtonMask.Right)) != 0)
        {
            double scale = Math.PI/(2*zoom*Math.Max(1,camera.UnitPixels*ImageSize.X/camera.Size.X));
            double dx = -motion.Relative.X*scale, dy = motion.Relative.Y*scale;
            if (projection == S3ProjectionMode.CrossSection)
            {
                if (motion.ShiftPressed)
                {
                    double turn = Math.Abs(dx) >= Math.Abs(dy) ? -dx : dy;
                    azimuth = Math.IEEERemainder(azimuth+turn,Math.Tau);
                }
                else
                {
                    ground = ground.Travel(ground.Yaw(-azimuth).Back, dx).Orthonormalized();
                    sectionHeight = Math.Clamp(sectionHeight + dy*camera.Radius,
                        -S3ViewportCamera.HeightLimit(camera.Radius), S3ViewportCamera.HeightLimit(camera.Radius));
                }
            }
            else
            {
                double factor = projection == S3ProjectionMode.EqualEarth ? 2/Math.PI : 1;
                var delta = (ground.Right*dx + ground.Back*dy)*factor;
                if (delta.Length > 0) ground = ground.Travel(delta.Unit(), delta.Length).Orthonormalized();
            }
        }
        else return;
        dirty = true;
        SyncMapControls();
        _image.AcceptEvent();
    }

    private void SaveProjection(Dict state)
    {
        state["projection"] = (int)projection;
        state["lastMap"] = (int)lastMap;
        foreach (var (kind,_) in Projections)
        {
            if (kind == S3ProjectionMode.Perspective) continue;
            var pose = MapView(kind);
            state[$"basis{(int)kind}"] = FrameColumns(pose.Basis);
            state[$"zoom{(int)kind}"] = pose.Zoom;
        }
        state["ground"] = FrameColumns(ground);
        state["mapZoom"] = zoom; state["cutHeight"] = cut; state["azimuth"] = azimuth;
        state["thickness"] = thickness; state["sectionHeight"] = sectionHeight;
    }

    private void RestoreProjection(Dict state)
    {
        if (!state.TryGetValue("projection", out var saved))
        {
            SetProjection(S3ProjectionMode.Perspective);
            return;
        }
        // Preserve the hemisphere layout of old Lambert bookmarks and the single chart of cylindrical ones.
        var mode = saved.AsInt32() switch {
            2 => S3ProjectionMode.DualEquidistant, 3 => S3ProjectionMode.EqualEarth,
            var id when Enum.IsDefined((S3ProjectionMode)id) => (S3ProjectionMode)id, _ => S3ProjectionMode.Perspective
        };
        mapViews.Clear();
        foreach (var (kind,_) in Projections)
            if (state.TryGetValue($"basis{(int)kind}",out var frame) && frame.AsFloat64Array() is { Length: 16 } columns)
                mapViews[kind] = (ReadFrame(columns),state[$"zoom{(int)kind}"].AsDouble());
        if (state.TryGetValue("lastMap",out var last)) lastMap = (S3ProjectionMode)last.AsInt32();
        if (state.TryGetValue("ground", out var basis) && basis.AsFloat64Array() is { Length: 16 } a)
            ground = ReadFrame(a);
        cut = state["cutHeight"].AsDouble();
        azimuth = state["azimuth"].AsDouble(); thickness = state["thickness"].AsDouble();
        sectionHeight = state["sectionHeight"].AsDouble();
        SetProjection(mode, state["mapZoom"].AsDouble());
    }
}
#endif
