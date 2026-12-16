#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Glome.Core;
using Godot;

namespace Glome.StandaloneTests;

internal static class GroundChecks
{
    internal static async Task Run(Node parent, Func<int, Task> frames)
    {
        var sphere = Example("SmallSphere");
        var torus = Example("ProductTorus");
        foreach (var space in new[] { sphere, torus })
        {
            var walker = space.GetNode<S3CharacterController>("Walker");
            var camera = walker.GetNode<S3Camera3D>("Eye");
            walker.EnableDefaultInput = walker.CaptureMouseOnStart = false;
            space.ResolutionScale = .33333334f;
            var initial = camera.EyeFrame(space.Radius);
            parent.AddChild(space);
            await frames(5);
            Check(walker.Grounded && !walker.Flying && camera.EyeFrame(space.Radius).P.AngleTo(initial.P) < 1e-10,
                "authored and bound camera");
            using var image = space.OutputTexture!.GetImage();
            var pixels = Enumerable.Range(0, 64).Select(i => image.GetPixel(40 + i%8*80, 20 + i/8*45).Luminance);
            Check(pixels.Max() - pixels.Min() > .1, "rendered example contrast");
            for (int i = 0; i < 60; i++) walker.Move(Vector3.Right, 1.0/60);
            var eye = camera.EyeFrame(space.Radius);
            var ground = space.LastBake!.Ground;
            Check(walker.Grounded && eye.P.AngleTo(initial.P) > .1 && ground == space.LastBake.Collision.Ground &&
                Math.Abs(ground.HeightAngle(eye.P)*space.Radius - walker.EyeHeight) < 1e-6 &&
                eye.Up.AngleTo(ground.Normal(eye.P)) < 1e-7, "walking normal, collision and eye");
            Check(space.LastBake.Geometry.Trace(new(eye.P, -eye.Up)).Kind == HitKind.Ground, "visible support");
#if TOOLS
            var down = new ArcRay(eye.P, -eye.Up);
            var placed = Editor.GlomeScenePlacement.Surface(down, space.LastBake.Geometry.Trace(down), space.LastBake, eye);
            var snap = Editor.GlomeAuthoring.Ground(eye, ground);
            Check(placed.P.AngleTo(snap.P) < 1e-8 && placed.Up.AngleTo(snap.Up) < 1e-8,
                "editor surface placement and snap agree");
#endif
        }
        var old = sphere.LastBake!;
        Check(old.Ground.Kind == GroundKind.SmallSphere && torus.LastBake!.Ground.IsTorus, "serialized ground choices");
        torus.TorusRadiusRatio = 1;
        torus.GravityMode = S3GravityMode.Linear;
        torus.GravityAxis = new(1, 0, 0, 0);
        torus.GravityStrength = 3;
        await frames(4);
        Check(sphere.LastBake == old && torus.LastBake!.Ground == S3Ground.ProductTorus() &&
            torus.LastBake.Gravity == new S3Gravity(D4.Right, 3), "independent live rebake");
        var masked = await GlomeBaker.BakeAsync(torus, new GlomeBakeOptions(GroundMask: Covered));
        var foot = masked.Ground.FootFrame(S3Frame.Identity);
        Check(masked.Gravity == torus.Gravity && !masked.Collision.FindFloor(foot, .2, .15, out _), "async aperture");
        torus.QueueFree();
        sphere.QueueFree();
        await frames(4);

        int checkedRays = 0;
        foreach (var level in new[] { S3Ground.Equator, S3Ground.SmallSphere(.42), S3Ground.SmallSphere(-.5),
                     S3Ground.ProductTorus(), S3Ground.ProductTorus(.35), S3Ground.ProductTorus(2.4) })
            foreach (var coverage in Enum.GetValues<Coverage>())
                checkedRays += await Compare(level, coverage, frames);
        GD.Print($"[GLOME-GROUND-PASS] Two live worlds, independent rebake and {checkedRays} CPU/Vulkan rays.");
    }

    private static S3Space3D Example(string name) =>
        GD.Load<PackedScene>($"res://addons/glome/Examples/{name}.tscn").Instantiate<S3Space3D>();
    private static bool Covered(D4 p) => p.W >= .1 && p.Y <= .02;
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Ground check failed: " + label);
    }

    private static ArcRay[] Rays(S3Ground level)
    {
        var foot = level.FootFrame(S3Frame.Identity);
        var tangent = foot.Travel(foot.Back, -.24);
        var eye = foot.Travel(foot.Up, .12);
        var rays = new List<ArcRay> {
            new(D4.Pole, D4.Up), new(D4.Pole, -D4.Up), new(D4.Pole, D4.Back), new(D4.Pole, D4.Right),
            new(foot.P, foot.Up), new(eye.P, -eye.Up), new(tangent.P, tangent.Back),
            new(foot.P, (foot.Right * level.Sin + foot.Back * level.Cos).Unit())
        };
        var random = new Random(225);
        double V() => random.NextDouble()*2-1;
        D4 Direction() => new D4(V(),V(),V(),V()).Unit();
        for (int i = 0; i < 48; i++)
        {
            var p = Direction();
            rays.Add(new(p, Direction().Reject(p).Unit()));
        }
        return rays.ToArray();
    }

    private enum Coverage { Solid, Aperture, Cutout }

    private static async Task<int> Compare(S3Ground level, Coverage coverage, Func<int, Task> frames)
    {
        const double r = 14;
        var far = S3Frame.Identity.Travel(D4.Back, 4.8);
        ChartVertex V(double x, double y) => ChartVertex.Project(far, r, far.Local(x,y,0), -far.Back, default);
        GeodesicTriangle[] faces = [new(V(-1,-1), V(0,1), V(1,-1), 0)];
        bool holes = coverage == Coverage.Aperture, cutout = coverage == Coverage.Cutout;
        var material = MaterialRecord.White;
        if (cutout)
        {
            material.AlphaCutoff = .5f;
            material.AlbedoRef = 0;
            material.Flags = MaterialRecord.Nearest;
        }
        TextureBank[] banks = cutout ? [new(2, 2, 1, [[255,255,255,0, 255,255,255,255, 255,255,255,255, 255,255,255,0]])] : [];
        var materials = new GlomeMaterials([material], banks);
        var scene = new BakedGeometry(r, faces, CapBvhBuilder.Build(faces), ground: level, groundMask: holes ? Covered : null,
            covers: materials.Covers, cutoutGround: cutout ? 0 : -1, groundUvOffset: new(.27f, .31f));
        using var env = new S3Environment();
        var environment = env.Capture(0);
        environment.GroundUvTransform = new(.25f,.25f,.27f,.31f);
        var buffers = GlomeBuffers.Pack(scene, materials.Records, GlomeLight.Pack([]), environment, banks);
        var rays = Rays(level);
        var probes = rays.Select(ray => new ProbeRecord { Pos = GlomeBuffers.Vec(ray.P), Direction = GlomeBuffers.Vec(ray.D) }).ToArray();
        using var program = holes ? new S3RenderProgram { Shader = GD.Load<RDShaderFile>("res://ground_probe.glsl") } : new GlomeStandardProgram();
        using var renderer = new GlomeComputeRenderer(buffers, new(8,8), program, MemoryMarshal.AsBytes(probes.AsSpan()).ToArray());
        renderer.Draw(S3Frame.Identity, r, scene.Nodes.Length, 0, probeCount: rays.Length);
        for (int frame = 0; frame < 90; frame++)
        {
            renderer.PollProbe();
            await frames(1);
            if (!renderer.Notices.TryDequeue(out var notice)) continue;
            Check(notice.Kind == RenderNoticeKind.Probe && notice.Data != null, notice.Message);
            MemoryMarshal.Cast<byte,ProbeRecord>(notice.Data).CopyTo(probes);
            for (int i = 0; i < rays.Length; i++)
            {
                var hit = scene.Trace(rays[i]);
                var gpu = probes[i];
                string key = $"{level.Kind} {level.Angle:F3} {coverage} ray {i}";
                Check((int)hit.Kind == gpu.Kind && hit.Triangle == gpu.Id && Math.Abs(hit.T - gpu.Angle) < 5e-5,
                    $"{key} expected {hit.Kind} {hit.T}, got {gpu.Kind} {gpu.Angle}");
                Check(Math.Abs(hit.Uv.X - gpu.U) < .0003 && Math.Abs(hit.Uv.Y - gpu.V) < .0003,
                    $"{key} UV {hit.Uv} vs {gpu.U}, {gpu.V}");
                if (holes && hit.Kind == HitKind.Ground)
                    Check((gpu.Pos - GlomeBuffers.Vec(level.Normal(rays[i].At(hit.T)))).Length() < .0001, key + " normal");
            }
            return rays.Length;
        }
        throw new TimeoutException("Ground probe readback");
    }
}
