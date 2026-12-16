using System;
using System.Collections.Generic;
using Glome.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Glome.Core.Tests;

[TestClass]
public sealed class GroundTests
{
    private const double R = 13;
    private static readonly S3Ground[] Levels = [
        S3Ground.Equator, S3Ground.SmallSphere(.4), S3Ground.SmallSphere(-.55),
        S3Ground.ProductTorus(), S3Ground.ProductTorus(.35), S3Ground.ProductTorus(2.4)];
    private static readonly ArcRay Meridian = new(D4.Pole, D4.Up);

    [TestMethod]
    public void ProjectionNormalEyeAndPotentialShareOneLevel()
    {
        var sample = S3Frame.Identity.Travel((D4.Back + D4.Right).Unit(), .56).Travel(D4.Up, .2);
        foreach (var level in Levels)
        {
            var foot = level.FootFrame(sample);
            var field = S3Gravity.ForGround(level, 7);
            Assert.AreEqual(0, level.HeightAngle(foot.P), 1e-13);
            Assert.AreEqual(0, field.SpecificPotential(foot.P, R), 1e-12);
            Assert.IsLessThan(1e-12, (field.SampleAcceleration(foot.P) + foot.Up * 7).Length);
            var eye = new WalkPose(foot, 0).Eye(R, 1.6);
            var hit = new BakedGeometry(R, [], [], ground: level).Trace(new(eye.P, -eye.Up));
            Assert.AreEqual(HitKind.Ground, hit.Kind);
            Assert.AreEqual(1.6, hit.T * R, 1e-12);
            Assert.AreEqual(1.6, level.HeightAngle(eye.P) * R, 1e-12);
            Assert.IsLessThan(1e-12, (eye.Up - level.Normal(eye.P)).Length);
            var acceleration = field.SampleAcceleration(eye.P);
            Assert.AreEqual(0, acceleration.Dot(eye.P), 1e-12);
            foreach (var d in new[] { eye.Right, eye.Back, eye.Up })
            {
                const double e = 1e-6;
                double V(double t) => field.SpecificPotential(new ArcRay(eye.P, d).At(t), R);
                Assert.AreEqual(-acceleration.Dot(d), (V(e) - V(-e)) / (2*e*R), 1e-8);
            }
            foreach (var p in new[] { D4.Pole, D4.Up, -D4.Up, D4.Right })
            {
                Assert.AreEqual(1, level.Project(p).Length, 1e-13);
                Assert.AreEqual(1, level.Normal(p).Length, 1e-13);
                if (level.IsTorus) Assert.AreEqual(0, field.SampleAcceleration(p).Length, 1e-13);
            }
        }
    }

    [TestMethod]
    public void GravityTransportConservesEnergyAndTangency()
    {
        foreach (var level in Levels)
        {
            var g = S3Gravity.ForGround(level);
            var frame = level.FootFrame(S3Frame.Identity);
            var velocity = frame.Up * 2 + frame.Right * 3;
            for (int i = 0; i < 500; i++) frame = g.Integrate(frame, ref velocity, .001, R);
            Assert.AreEqual(0, frame.P.Dot(velocity), 1e-11);
            Assert.AreEqual(6.5, g.SpecificPotential(frame.P, R) + .5 * velocity.Dot(velocity), 2e-6);
        }
    }

    [TestMethod]
    public void EachRootTestsItsOwnMaskAndUvIncludingTheClosedEndpoint()
    {
        foreach (var level in Levels)
        {
            double t = level.Angle;
            var times = new List<double>();
            var scene = new BakedGeometry(R, [], [], ground: level, groundMask: p =>
            {
                double angle = Math.Atan2(p.Y, p.W);
                times.Add(angle <= 0 ? angle + Math.Tau : angle);
                return false;
            });
            Assert.AreEqual(HitKind.Miss, scene.Trace(Meridian).Kind);
            if (level == S3Ground.Equator) continue;
            double[] roots = level.IsTorus ? [t, Math.PI-t, Math.PI+t, Math.Tau-t]
                : t > 0 ? [t, Math.PI-t] : [Math.PI-t, Math.Tau+t];
            Assert.AreEqual(roots.Length, times.Count);
            for (int i = 0; i < times.Count; i++) Assert.AreEqual(roots[i], times[i], 1e-13);
            var masked = new BakedGeometry(R, [], [], ground: level, groundMask: p => p.Dot(Meridian.At(roots[^1])) > .999);
            Assert.AreEqual(roots[^1], masked.Trace(Meridian).T, 1e-13);
            var origin = level.FootFrame(S3Frame.Identity);
            var closed = new BakedGeometry(R, [], [], ground: level, groundMask: p => p.Dot(origin.P) > .999);
            var endpoint = closed.Trace(new(origin.P, origin.Up));
            Assert.AreEqual(HitKind.Ground, endpoint.Kind);
            Assert.AreEqual(Math.Tau, endpoint.T, 1e-13);
        }
        var torus = S3Ground.ProductTorus();
        var scissor = new BakedGeometry(R, [], [], ground: torus, cutoutGround: 0,
            covers: (_, uv) => Math.Abs(uv.X) > 1 && Math.Abs(uv.Y) < 1);
        Assert.AreEqual(Math.Tau-torus.Angle, scissor.Trace(Meridian).T, 1e-12);
    }

    [TestMethod]
    public void TangencyAndCoincidentGeodesicAreDistinct()
    {
        foreach (var level in Levels)
        {
            var f = level.FootFrame(S3Frame.Identity);
            var scene = new BakedGeometry(R, [], [], ground: level);
            var ray = f.Travel(f.Back, -.2);
            var tangent = scene.Trace(new(ray.P, ray.Back));
            if (level == S3Ground.Equator) Assert.AreEqual(HitKind.Miss, tangent.Kind);
            else Assert.AreEqual(.2, tangent.T, 1e-12);
            if (!level.IsTorus) continue;
            var ruling = new ArcRay(f.P, f.Right * level.Sin + f.Back * level.Cos);
            Assert.AreEqual(HitKind.Miss, scene.Trace(ruling).Kind);
        }
    }

    [TestMethod]
    public void OnlyOpaqueEquatorMayStopAtHalfTurn()
    {
        var ray = new ArcRay(D4.Pole, D4.Back);
        var far = S3Frame.Identity.Travel(D4.Back, 4.8);
        ChartVertex Vertex(double x, double y) =>
            ChartVertex.Project(far, R, far.Local(x, y, 0), -far.Back, default);
        GeodesicTriangle[] faces = [new(Vertex(-1,-1), Vertex(0,1), Vertex(1,-1), 0)];
        var nodes = CapBvhBuilder.Build(faces);
        var equator = new BakedGeometry(R, faces, nodes);
        Assert.AreEqual(Math.PI, equator.Trace(ray).T);
        Assert.AreEqual(HitKind.Triangle, equator.Trace(ray, includeEquator: false).Kind);
        foreach (var level in Levels[1..])
        {
            var scene = new BakedGeometry(R, faces, nodes, ground: level);
            Assert.AreEqual(HitKind.Miss, scene.Trace(ray, hi: Math.PI).Kind);
            var hit = scene.Trace(ray);
            Assert.AreEqual(HitKind.Triangle, hit.Kind);
            Assert.AreEqual(4.8, hit.T, 1e-12);
            Assert.AreEqual(hit, scene.Trace(ray, bruteForce: true));
        }
    }
}
