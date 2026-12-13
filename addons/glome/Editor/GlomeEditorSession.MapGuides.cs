#nullable enable
#if TOOLS
using System;
using Glome.Core;
using Godot;

namespace Glome.Editor;

internal sealed partial class GlomeEditorSession
{
    private S3Frame displayedSlice;
    private double displayedWidth;

    private Vector2? DrawArc(ArcRay arc,double length,Color ink,float width = 1,bool crossings = true)
    {
        if (displayedCamera == null) return null;
        Vector2? fallback = null;
        var size = ImageSize;
        var origin = (_image.Size-size)/2;
        S3OverlayProjection.Arc(displayedCamera,arc,length,(a,b,ghost) =>
        {
            var start = origin+a*size;
            var end = origin+b*size;
            if (fallback == null || start.DistanceSquaredTo(_image.Size/2)<fallback.Value.DistanceSquaredTo(_image.Size/2))
                fallback = start;
            if (start.DistanceSquaredTo(end)<.01f) return;
            if (ghost) overlay.DrawDashedLine(start,end,new Color(ink,ink.A*.72f),width,4*EditorScale,false,true);
            else overlay.DrawLine(start,end,ink,width,true);
        },crossings ? uv => overlay.DrawCircle(origin+uv*size,2.5f*EditorScale,ink) : null);
        return fallback;
    }

    private void Caption(Vector2 point,string text,Color color,bool below = false)
    {
        var font = overlay.GetThemeDefaultFont();
        int size = Mathf.RoundToInt(12*EditorScale);
        var rect = new Rect2((_image.Size-ImageSize)/2,ImageSize).Grow(-3);
        var at = point + new Vector2(9,below ? 19 : -6)*EditorScale;
        at.X = Math.Clamp(at.X,rect.Position.X,Math.Max(rect.Position.X,rect.End.X-font.GetStringSize(text,fontSize:size).X));
        at.Y = Math.Clamp(at.Y,rect.Position.Y+size,Math.Max(rect.Position.Y+size,rect.End.Y-font.GetDescent(size)));
        overlay.DrawStringOutline(font,at,text,fontSize:size,size:3,modulate:Colors.Black);
        overlay.DrawString(font,at,text,fontSize:size,modulate:color);
    }

    private void DrawLandmarks()
    {
        if (!Shows(OverlayItem.Graticule)) return;
        float leftEdge = (_image.Size.X - ImageSize.X) / 2;
        bool section = displayedCamera?.Mode == S3ProjectionMode.CrossSection;
        foreach (var (point,name) in new[] { (D4.Pole,"O"),(-D4.Pole,"-O") })
            if (Project(point,out var mark))
            {
                overlay.DrawArc(mark,4*EditorScale,0,Mathf.Tau,20,Colors.WhiteSmoke,1,true);
                bool below = section && mark.X - leftEdge < 64 * EditorScale;
                Caption(mark,name,Colors.WhiteSmoke,below);
            }
    }

    private void DrawMapOverlay()
    {
        var camera = displayedCamera!;
        bool section = camera.Mode == S3ProjectionMode.CrossSection;
        if (section) SectionRulers.Draw(overlay,new((_image.Size-ImageSize)/2,ImageSize),camera,EditorScale);
        if (Shows(OverlayItem.Graticule))
        {
            if (camera.Mode == S3ProjectionMode.EqualEarth) DrawGraticule();
            if (camera.Mode == S3ProjectionMode.DualEquidistant) DrawDiscs(camera);

        }
        if (!section && Shows(OverlayItem.SectionBand))
        {
            var frame = displayedSlice;
            var ink = new Color(.36f,.88f,.82f,.72f);
            DrawArc(new(frame.P,frame.Back),Math.Tau,ink);
            // On the cut shell p = q cos(h/R) + Up sin(h/R). Its intersection with
            // either slab wall therefore lies at q.N = ±sin(w/R)/cos(h/R).
            double offset = Math.Sin(displayedWidth/camera.Radius)/Math.Cos(camera.CutHeight/camera.Radius);
            if (offset < 1)
            {
                double width = Math.Sqrt(1-offset*offset);
                foreach (int sign in new[] { -1,1 })
                    SmallCircle(frame.Right*(sign*offset),frame.P*width,frame.Back*width,new Color(ink,.5f));
            }
            D4 nose = (frame.P+frame.Right*.08).Unit();
            Line((frame.P+frame.Back*.035).Unit(),nose,ink,2);
            Line((frame.P-frame.Back*.035).Unit(),nose,ink,2);
        }
        if (Shows(OverlayItem.CameraFrustum))
        {
            double vertical = double.DegreesToRadians(displayedFov)/2;
            double half = section ? vertical : Math.Atan(Math.Tan(vertical)*perspectiveAspect);
            var axis = section ? displayed.Up : displayed.Right;
            double reach = Math.Min(.24,4/camera.Radius);
            var a = new ArcRay(displayed.P,-displayed.Back*Math.Cos(half)+axis*Math.Sin(half)).At(reach);
            var b = new ArcRay(displayed.P,-displayed.Back*Math.Cos(half)-axis*Math.Sin(half)).At(reach);
            var ink = Colors.Aquamarine;
            bool outsideSlab = section && Math.Abs(displayed.P.Dot(camera.RayBasis.Right)) >
                Math.Sin(camera.SliceHalfThickness/camera.Radius);
            D4 Reference(D4 point)
            {
                if (!outsideSlab) return point;
                var planar = point.Reject(camera.RayBasis.Right);
                return planar.Length > 1e-12 ? planar.Unit() : camera.RayBasis.P;
            }
            var cameraPoint = Reference(displayed.P);
            a = Reference(a);
            b = Reference(b);
            Line(cameraPoint,a,ink,2);
            Line(cameraPoint,b,ink,2);
            Line(a,b,ink);
            if (Project(cameraPoint,out var eye))
            {
                overlay.DrawCircle(eye,4*EditorScale,Colors.Black);
                overlay.DrawArc(eye,4*EditorScale,0,Mathf.Tau,16,ink,2,true);
                Caption(eye,outsideSlab ? "Camera (off slice)" : "Camera",ink);
            }
        }
    }

    private double perspectiveAspect = 16d/9;
    private void DrawDiscs(S3ViewportCamera camera)
    {
        float unit = (float)camera.UnitPixels*ImageSize.X/camera.Size.X;
        foreach (int sign in new[] { -1,1 })
        {
            var centre = _image.Size/2 + Vector2.Right*(sign*unit);
            float radius = unit*(float)Math.Min(1,camera.Zoom);
            for (int i=1;i<=3;i++)
            {
                overlay.DrawArc(centre,radius*i/3,0,Mathf.Tau,144,new Color(.76f,.82f,.86f,i==3 ? .55f : .22f),1,true);
                Caption(centre+Vector2.Up*(radius*i/3),$"{Math.PI/2*camera.Radius*i/3/Math.Max(1,camera.Zoom):0.#} m",Colors.Silver);
            }
            string label = sign < 0 ? "Near Hemisphere" : "Far Hemisphere";
            if (camera.Basis.P.AngleTo(D4.Pole)<1e-9) label += sign < 0 ? " (O)" : " (-O)";
            Caption(centre+Vector2.Down*(radius*.78f),label,Colors.WhiteSmoke);
        }
    }

    private void SmallCircle(D4 centre,D4 a,D4 b,Color ink)
    {
        D4 previous = centre+a;
        for (int i=1;i<=96;i++)
        {
            var (s,c) = Math.SinCos(i*Math.Tau/96);
            var next = centre+a*c+b*s;
            Line(previous,next,ink);
            previous = next;
        }
    }

    private void DrawGraticule()
    {
        var ink = new Color(.77f,.83f,.86f,.23f);
        for (int i=0;i<6;i++)
        {
            var (s,c) = Math.SinCos(i*Math.PI/6);
            DrawArc(new(D4.Pole*c+D4.Right*s,D4.Back),Math.Tau,ink);
        }
        for (int i=-2;i<=2;i++)
        {
            var (s,c) = Math.SinCos(i*Math.PI/6);
            SmallCircle(D4.Back*s,D4.Pole*c,D4.Right*c,ink);
        }
    }
}
#endif
