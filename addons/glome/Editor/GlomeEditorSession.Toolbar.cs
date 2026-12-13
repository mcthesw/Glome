#nullable enable
#if TOOLS
using System.Collections.Generic;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private enum GizmoTool { Select, Move, Rotate, Scale }
    private static readonly (S3ProjectionMode Mode, string Label)[] Projections = [
        (S3ProjectionMode.Perspective, "Perspective"), (S3ProjectionMode.EqualEarth, "Equal Earth"), (S3ProjectionMode.DualEquidistant, "Dual Equidistant"),
        (S3ProjectionMode.CrossSection, "Cross-Section")];
    internal enum OverlayItem { AnchorPins = 0, SelectionBounds = 1, Collision = 2, LightsAndCameras = 3, GeodesicGuides, OpticalSightline, Graticule, CameraFrustum, SectionBand, CursorGuides }

    private GizmoTool _tool;
    private readonly Dictionary<GizmoTool, Button> _toolButtons = [];
    private Button _snap = null!;
    private PopupMenu _overlays = null!;
    private readonly VBoxContainer _viewportCorner = new() { MouseFilter = Control.MouseFilterEnum.Ignore };

    private void AddToolbar()
    {
        var margin = new MarginContainer { ThemeTypeVariation = "MainToolBarMargin" };
        var bar = new HBoxContainer { Name = "Toolbar" };
        bar.AddThemeConstantOverride("separation", Mathf.RoundToInt(4 * EditorScale));
        panel.AddChild(margin);
        margin.AddChild(bar);

        var tools = new ButtonGroup();
        foreach (var (tool, key) in new[] { (GizmoTool.Select, "Q"), (GizmoTool.Move, "W"),
                                            (GizmoTool.Rotate, "E"), (GizmoTool.Scale, "R") })
        {
            var button = AddToggle(bar, $"Tool{tool}", tool.ToString(), $"{tool} ({key})");
            button.ButtonGroup = tools;
            _toolButtons.Add(tool, button);
            Listen(button, BaseButton.SignalName.Pressed, Callable.From(() =>
            {
                SetTool(tool);
                _image.GrabFocus();
            }));
        }
        SetTool(GizmoTool.Move);
        bar.AddChild(new VSeparator());
        _snap = AddToggle(bar, "Snap", "Snap", "Snap to 0.5 m or 15°. Hold Ctrl for temporary snapping, Shift for fine motion.");
        Listen(_snap, BaseButton.SignalName.Pressed, Callable.From(() => _image.GrabFocus()));
        bar.AddChild(new VSeparator());

        AddAnchorMenu(AddMenu(bar, "Anchor", "Create, duplicate, or orient an anchor"));
        AddViewMenu(AddMenu(bar, "View", "Navigate, manage bookmarks, or rebake the preview"));
        _overlays = AddMenu(bar, "Overlays", "Choose which guides to show in the viewport");
        AddOverlayItems();
        bar.AddSpacer(false);
        bar.AddChild(mode);
        bar.AddChild(spaces);
        AddMapControls();
        FocusAfterMenu(spaces.GetPopup());
        Listen(spaces, OptionButton.SignalName.ItemSelected, Callable.From<long>(index => SelectSpace(spaceNodes[(int)index])));
    }

    private static Button AddToggle(Container bar, string icon, string label, string tip)
    {
        var button = new Button
        {
            Name = icon, AccessibilityName = label, TooltipText = tip, ToggleMode = true,
            ThemeTypeVariation = "FlatButton", Flat = false
        };
        bar.AddChild(button);
        return button;
    }

    private void SetTool(GizmoTool tool)
    {
        _tool = tool;
        _toolButtons[tool].ButtonPressed = true;
        CancelDrag();
    }

    private PopupMenu AddMenu(Container bar, string title, string tip)
    {
        var menu = new MenuButton
        {
            Name = title, Text = title, AccessibilityName = title, TooltipText = tip,
            ThemeTypeVariation = "FlatMenuButton",
            Flat = false, SwitchOnHover = true
        };
        bar.AddChild(menu);
        var popup = menu.GetPopup();
        FocusAfterMenu(popup);
        return popup;
    }

    private void FocusAfterMenu(PopupMenu popup) =>
        Listen(popup, Popup.SignalName.PopupHide, Callable.From(FocusViewport));

    private void FocusViewport()
    {
        if (_image.IsVisibleInTree()) _image.GrabFocus();
    }

    private void AddOverlayItems()
    {
        _overlays.HideOnCheckableItemSelection = false;
        _overlays.AddCheckItem("Anchor Pins", (int)OverlayItem.AnchorPins);
        _overlays.AddCheckItem("Selection Bounds", (int)OverlayItem.SelectionBounds);
        _overlays.AddCheckItem("Collision", (int)OverlayItem.Collision);
        _overlays.AddCheckItem("Lights & Cameras", (int)OverlayItem.LightsAndCameras);
        _overlays.AddCheckItem("Graticule & Landmarks",(int)OverlayItem.Graticule);
        _overlays.AddCheckItem("Camera Frustum",(int)OverlayItem.CameraFrustum);
        _overlays.AddCheckItem("Section Slice Band",(int)OverlayItem.SectionBand);
        _overlays.AddCheckItem("Geodesic Guides & Antipode", (int)OverlayItem.GeodesicGuides);
        _overlays.AddCheckItem("Cursor Antipode & Geodesic", (int)OverlayItem.CursorGuides);
        _overlays.AddCheckItem("Optical Sightline", (int)OverlayItem.OpticalSightline);
        foreach (var item in new[] { OverlayItem.AnchorPins, OverlayItem.GeodesicGuides, OverlayItem.CursorGuides, OverlayItem.Graticule, OverlayItem.CameraFrustum, OverlayItem.SectionBand })
            _overlays.SetItemChecked(_overlays.GetItemIndex((int)item),true);
        Listen(_overlays, PopupMenu.SignalName.IdPressed, Callable.From<long>(id =>
        {
            _overlays.ToggleItemChecked(_overlays.GetItemIndex((int)id));
            if ((OverlayItem)id == OverlayItem.SelectionBounds) RefreshBounds();
            overlay.QueueRedraw();
        }));
    }

    private bool Shows(OverlayItem item) => _overlays.IsItemChecked(_overlays.GetItemIndex((int)item));

    private void AddViewportControls()
    {
        _image.AddChild(_viewportCorner);

        FocusAfterMenu(mode.GetPopup());
        Listen(mode, OptionButton.SignalName.ItemSelected, Callable.From<long>(_ => ViewChanged()));
        var telemetry = new HBoxContainer { Name = "Telemetry" };
        panel.AddChild(telemetry);
        foreach (var label in new[] { _location, _status, _distortion, _delta, _opticalReadout, hover })
        {
            telemetry.AddChild(label);
            label.MaxLinesVisible = 1;
            label.ClipText = true;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }
        _location.CustomMinimumSize = new(155*EditorScale,0);
        _distortion.SizeFlagsStretchRatio = 3;
        hover.SizeFlagsStretchRatio = 2.5f;
        hover.HorizontalAlignment = HorizontalAlignment.Right;
        _opticalReadout.Hide();
        _status.Hide();
        Listen(_image, Control.SignalName.Resized, Callable.From(PositionPills));
        Listen(_image, Control.SignalName.MouseExited, Callable.From(ClearHover));
        _viewportCorner.AddChild(_speedBadge);
        _image.AddChild(_speedTimer);
        Listen(_speedTimer, Timer.SignalName.Timeout, Callable.From(_speedBadge.Hide));
    }

    private void RefreshEditorTheme()
    {
        var theme = EditorInterface.Singleton.GetEditorTheme();
        void SetIcon(Button button)
        {
            bool available = theme.HasIcon(button.Name, "EditorIcons");
            button.Icon = available ? theme.GetIcon(button.Name, "EditorIcons") : null;
            button.Text = available ? "" : button.AccessibilityName;
        }
        foreach (var button in _toolButtons.Values) SetIcon(button);
        SetIcon(_snap);

        _location.GetParent<Control>().CustomMinimumSize = new(0,_location.GetThemeDefaultFont().GetHeight(_location.GetThemeDefaultFontSize()));
        _speedBadge.AddThemeStyleboxOverride("normal",theme.GetStylebox("Information3dViewport","EditorStyles"));
        MeasureStrip();
        PositionPills();
    }

    private void PositionPills()
    {
        _viewportCorner.Position = (_image.Size-ImageSize)/2 + Vector2.One*Mathf.Round(8*EditorScale);
    }
}
#endif
