#nullable enable
#if TOOLS
using System;
using System.Threading.Tasks;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal static class SectionRulers
{
    internal static void Draw(Control canvas, Rect2 image, S3ViewportCamera camera,float scale = 1)
    {
        var centre = image.GetCenter();
        float unit = (float)camera.UnitPixels * image.Size.X / camera.Size.X;
        double metresPerPixel = Math.PI * camera.Radius / (2 * unit * camera.Zoom);
        double halfCircuit = Math.PI * camera.Radius, midHeight = camera.SectionCenterHeight;
        float left = centre.X - Math.Min(2*unit, (float)(halfCircuit/metresPerPixel));
        float right = 2*centre.X-left;
        float top = centre.Y - Math.Min(unit, (float)((halfCircuit/2-midHeight)/metresPerPixel));
        float bottom = centre.Y + Math.Min(unit, (float)((halfCircuit/2+midHeight)/metresPerPixel));
        var font = canvas.GetThemeDefaultFont();
        int size = Mathf.RoundToInt(Math.Clamp(image.Size.Y/(60*scale),12,19)*scale);
        if (bottom-top < size*1.5f || right-left < size*2) return;
        var ink = new Color(.76f,.84f,.89f);
        var datum = new Color(.46f,.90f,1);
        var shadow = new Color(.06f,.09f,.12f,.92f);
        void Label(Vector2 at, string text, Color color)
        {
            at.X = Math.Clamp(at.X,image.Position.X,Math.Max(image.Position.X,image.End.X-font.GetStringSize(text,fontSize:size).X));
            at.Y = Math.Clamp(at.Y,image.Position.Y+size,Math.Max(image.Position.Y+size,image.End.Y-font.GetDescent(size)));
            canvas.DrawStringOutline(font,at,text,fontSize:size,size:3,modulate:shadow);
            canvas.DrawString(font,at,text,fontSize:size,modulate:color);
        }
        double stride = 10*Math.Max(1,Math.Ceiling(2.2*size*metresPerPixel/10));
        double low = midHeight-(bottom-centre.Y)*metresPerPixel;
        double high = midHeight+(centre.Y-top)*metresPerPixel;
        for (double h = stride*Math.Ceiling(low/stride); h <= high; h += stride)
        {
            float y = centre.Y-(float)((h-midHeight)/metresPerPixel);
            var color = h == 0 ? datum : ink;
            canvas.DrawLine(new(left,y),new(left+7,y),color);
            Label(new(left+10, Math.Clamp(y-4,top+size,bottom)),h == 0 ? "h = 0 m" : $"{h:+0;-0;0} m",color);
        }
        stride = 10*Math.Max(1,Math.Ceiling(4*size*metresPerPixel/10));
        double first = halfCircuit+(left-centre.X)*metresPerPixel;
        double last = halfCircuit+(right-centre.X)*metresPerPixel;
        for (double s = stride*Math.Ceiling(first/stride); s <= last; s += stride)
        {
            float x = centre.X+(float)((s-halfCircuit)/metresPerPixel);
            string text = $"{s:0} m";
            float width = font.GetStringSize(text,fontSize:size).X;
            float labelY = bottom+size+5 <= image.End.Y ? bottom+size+5 : bottom-8;
            canvas.DrawLine(new(x,bottom-5),new(x,bottom),ink);
            Label(new(Math.Clamp(x-width/2,left,Math.Max(left,right-width)),labelY),text,ink);
        }
    }

    // Render the same native CanvasItem scale as the editor over an immutable GPU frame.
    internal static async Task<bool> Capture(Node host, GlomeComputeRenderer renderer, S3ViewportCamera camera, string path)
    {
        using var source = await renderer.Snapshot();
        using var texture = ImageTexture.CreateFromImage(source);
        var viewport = new SubViewport { Size = camera.Size, Disable3D = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Once };
        host.AddChild(viewport);
        try
        {
            var paper = new TextureRect { Size = camera.Size, Texture = texture, TextureFilter = CanvasItem.TextureFilterEnum.Nearest };
            viewport.AddChild(paper);
            var scale = new Control { Size = camera.Size };
            paper.AddChild(scale);
            scale.Draw += () => Draw(scale,new(Vector2.Zero,camera.Size),camera);
            await host.ToSignal(RenderingServer.Singleton,RenderingServer.SignalName.FramePostDraw);
            using var result = viewport.GetTexture().GetImage();
            return result.SavePng(path) == Error.Ok;
        }
        finally { viewport.Free(); }
    }
}
#endif
