#nullable enable
#if TOOLS
using System;
using System.Linq;
using Godot;
using Glome.Core;
using Dict = Godot.Collections.Dictionary;
using Marks = Godot.Collections.Array<Godot.Collections.Dictionary>;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private string sceneKey = "";
    private Marks marks = new();
    private readonly System.Collections.Generic.Dictionary<string, Dict> pending = new();
    private int chosen = -1;

    private static double[] FrameColumns(S3Frame frame) =>
        new[] { frame.Right, frame.Up, frame.Back, frame.P }.SelectMany(a => new[] { a.X, a.Y, a.Z, a.W }).ToArray();

    private static S3Frame ReadFrame(double[] a)
    {
        D4 Axis(int i) => new(a[i], a[i+1], a[i+2], a[i+3]);
        return new(Axis(0), Axis(4), Axis(8), Axis(12));
    }

    private Dict CameraState()
    {
        var state = new Dict {
            ["horizon"] = FrameColumns(_horizon),
            ["view"] = Provider.Id, ["pitch"] = _pitch, ["pivot"] = new[] { _pivot.X, _pivot.Y, _pivot.Z, _pivot.W },
            ["pivotDist"] = _pivotDist
        };
        SaveProjection(state);
        return state;
    }

    private void SetCamera(Dict camera)
    {
        _focus = null;
        if (camera.TryGetValue("view", out var view) && Provider.Id != view.AsString()) SelectView(view.AsString());
        var h = camera["horizon"].AsFloat64Array();
        var c = camera["pivot"].AsFloat64Array();
        if (h.Length != 16 || c.Length != 4) return;
        _horizon = ReadFrame(h);
        polar = PoleProximity(_horizon.P) > .992;
        _pitch = camera["pitch"].AsDouble();
        _pivot = new(c[0], c[1], c[2], c[3]);
        _pivotDist = camera["pivotDist"].AsDouble();
        RestoreProjection(camera);
    }

    public Dict State()
    {
        if (pending.TryGetValue(sceneKey, out var buffered)) return buffered;
        if (_bake == null) return new();
        var state = CameraState();
        state["version"] = 4;
        state["scene"] = sceneKey;
        int overlays = 0;
        foreach (var item in Enum.GetValues<OverlayItem>())
            if (Shows(item)) overlays |= 1 << (int)item;
        state["overlays"] = overlays;
        state["speed"] = speed;
        state["bookmarks"] = marks.Duplicate(true);
        return state;
    }

    public void QueueState(Dict state)
    {
        if (!state.ContainsKey("version") || state["version"].AsInt32() is not (1 or 2 or 3 or 4)) return;
        string key = state["scene"].AsString();
        if (sceneKey == key && _bake != null) Restore(state);
        else pending[key] = state.Duplicate(true);
    }

    private void Restore(Dict state)
    {
        SetCamera(state);
        if (state.TryGetValue("overlays",out var mask))
        {
            int version = state["version"].AsInt32();
            foreach (var item in Enum.GetValues<OverlayItem>())
            {
                bool enabled = item == OverlayItem.CursorGuides && version < 4
                    ? true
                    : (mask.AsInt32() & (1 << (int)item)) != 0;
                _overlays.SetItemChecked(_overlays.GetItemIndex((int)item), enabled);
            }
            RefreshBounds();
            overlay.QueueRedraw();
        }
        SetSpeed(state["speed"].AsDouble());
        if (state.TryGetValue("mode", out var legacy))
        {
            // Version 1 had Clean at index zero and a single optional extension at one.
            SelectView(legacy.AsInt32() == 1 && providers.Length > 3 ? providers[3].Id : "ClayClean");
        }
        marks = state["bookmarks"].AsGodotArray<Dict>().Duplicate(true);
        chosen = -1;
    }

    private void AddBookmarks(PopupMenu viewMenu)
    {
        const int save = 0, rename = 1, delete = 2, separator = 3, firstBookmark = 4;
        var popup = new PopupMenu { Name = "Bookmarks" };
        viewMenu.AddSubmenuNodeItem("Bookmarks", popup);
        Listen(viewMenu, Window.SignalName.AboutToPopup, Callable.From(() =>
        {
            popup.Clear();
            popup.AddItem("Save Current View…", save);
            for (int i = 0; i < marks.Count; i++) popup.AddItem(marks[i]["name"].AsString(), firstBookmark + i);
            popup.AddSeparator(id: separator);
            popup.AddItem("Rename…", rename);
            popup.AddItem("Delete", delete);
            foreach (int id in new[] { rename, delete })
                popup.SetItemDisabled(popup.GetItemIndex(id), chosen < 0 || chosen >= marks.Count);
        }));
        var dialog = new ConfirmationDialog();
        var field = new LineEdit();
        dialog.AddChild(field);
        panel.AddChild(dialog);
        Marks? target = null;
        Dict? camera = null;
        int index = -1;
        Listen(dialog, Window.SignalName.VisibilityChanged, Callable.From(() =>
        {
            if (!dialog.Visible) FocusViewport();
        }));
        Listen(dialog, AcceptDialog.SignalName.Confirmed, Callable.From(() =>
        {
            string name = field.Text.Trim();
            if (target != marks || name.Length == 0) return;
            if (camera != null) { camera["name"] = name; marks.Add(camera); chosen = marks.Count - 1; }
            else if (index >= 0 && index < marks.Count) marks[index]["name"] = name;
        }));
        Listen(popup, PopupMenu.SignalName.IdPressed, Callable.From<long>(id =>
        {
            if (_bake == null) return;
            if (id >= firstBookmark) { chosen = (int)id - firstBookmark; SetCamera(marks[chosen]); return; }
            if (id == delete) { marks.RemoveAt(chosen); chosen = -1; return; }
            target = marks;
            index = chosen;
            camera = id == save ? CameraState() : null;
            dialog.Title = id == save ? "Save Current View" : "Rename Bookmark";
            field.Text = id == save ? $"View {marks.Count + 1}" : marks[chosen]["name"].AsString();
            dialog.PopupCentered(new Vector2I(320, 110));
            field.GrabFocus();
            field.SelectAll();
        }));
    }
}
#endif
