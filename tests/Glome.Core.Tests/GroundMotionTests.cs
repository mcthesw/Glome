using System;
using Glome.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Glome.Core.Tests;

[TestClass]
public sealed class GroundMotionTests
{
    private const double R = 16;
    private static readonly BodyProfile Profile = new(.22, 1.8, 1.65);
    private static readonly S3Ground[] Levels = [
        S3Ground.SmallSphere(.4), S3Ground.SmallSphere(-.5),
        S3Ground.ProductTorus(), S3Ground.ProductTorus(.35), S3Ground.ProductTorus(2.4)];

    private static EquatorialCharacter Walker(CapsuleWorld world) =>
        new(R, new(S3Frame.Identity, 0), Profile, world);

    [TestMethod]
    public void IntrinsicCircuitsCloseWithoutEyeDriftOrHeadingTwist()
    {
        foreach (var level in Levels)
        {
            var world = new CapsuleWorld(R, [], ground: level);
            var walker = Walker(world);
            var start = walker.Camera;
            foreach (bool across in new[] { true, false })
            {
                double circle = across && level.IsTorus ? level.Sin : level.Cos;
                for (int i = 0; i < 64; i++)
                {
                    walker.Move(across ? 1 : 0, 0, across ? 0 : -1, Math.Tau * R * circle / 64, seconds: .15);
                    var foot = walker.MovementFrame;
                    Assert.IsTrue(walker.Grounded);
                    Assert.AreEqual(0, level.HeightAngle(foot.P), 1e-11);
                    Assert.AreEqual(Profile.EyeHeight, level.HeightAngle(walker.Camera.P) * R, 1e-10);
                    Assert.IsLessThan(1e-10, (walker.Camera.Up - level.Normal(walker.Camera.P)).Length);
                    Assert.IsTrue(world.FindFloor(foot, .2, .18, out var hit),
                        $"Missing floor at {level.Angle}, across={across}, step {i}, h={level.HeightAngle(foot.P):G17}");
                    Assert.IsLessThan(1e-10, (hit.WalkableNormal - foot.Up).Length);
                }
                Assert.IsLessThan(1e-10, (walker.Camera.P - start.P).Length);
                Assert.IsLessThan(1e-10, (walker.Camera.Right - start.Right).Length);
                Assert.IsLessThan(1e-10, (walker.Camera.Back - start.Back).Length);
            }
            walker.ToggleFlight();
            walker.Move(1, .3, 0, 1);
            var target = level.Project(walker.Camera.P);
            walker.ToggleFlight();
            Assert.IsTrue(walker.Grounded);
            Assert.IsLessThan(1e-10, (walker.MovementFrame.P - target).Length);
        }
    }

    [TestMethod]
    public void BothSidesOfLevelContactsAndOpeningsUseTheSameFoot()
    {
        foreach (var level in Levels)
        {
            var world = new CapsuleWorld(R, [], ground: level);
            var open = new CapsuleWorld(R, [], ground: level, coversGround: p => p.X > .01);
            var f = level.FootFrame(S3Frame.Identity);
            foreach (int side in new[] { -1, 1 })
            {
                var above = f.Travel(f.Up, side * 2 / R);
                var ray = new ArcRay(above.P, above.Up * -side);
                Assert.IsTrue(world.SweepSphere(ray, 4 / R, .23, out double arc, out var normal));
                Assert.AreEqual(1.77, arc * R, 1e-10);
                Assert.IsGreaterThan(.999, side * normal.Dot(f.Up));
                Assert.IsFalse(open.SweepSphere(ray, 4 / R, .23, out _, out _));
            }
            Assert.IsFalse(open.FindFloor(f, .3, .2, out _));
            Assert.AreEqual(double.NegativeInfinity, open.SupportHeight(f.P, .1));
            var walker = Walker(open);
            walker.Move(0, 0, 0, 0, seconds: .2);
            Assert.IsFalse(walker.Grounded);
            Assert.IsTrue(level.HeightAngle(walker.Camera.P) * R < Profile.EyeHeight - .17);
        }
    }

    [TestMethod]
    public void FieldsCanDifferInTwoWorldsWithTheSameGround()
    {
        var level = S3Ground.ProductTorus(.35);
        CapsuleWorld World(S3Gravity gravity) => new(R, [], ground: level, gravity: gravity, coversGround: _ => false);
        var inert = Walker(World(default));
        var sideways = Walker(World(new(D4.Right, 4)));
        var start = inert.Camera;
        inert.Move(0, 0, 0, 0, seconds: .5);
        sideways.Move(0, 0, 0, 0, seconds: .5);
        Assert.IsLessThan(1e-10, (inert.Camera.P - start.P).Length);
        Assert.IsTrue(sideways.MovementFrame.P.X * R < -.45);
        var reversed = Walker(new(R, [], ground: level, gravity: S3Gravity.ForGround(level, -5)));
        reversed.Move(0, 0, 0, 0, seconds: .2);
        Assert.IsFalse(reversed.Grounded);
        Assert.IsGreaterThan(Profile.EyeHeight + .09, level.HeightAngle(reversed.Camera.P) * R);
        inert.SetWorld(new(R, [], ground: S3Ground.Equator));
        Assert.IsTrue(inert.Grounded);
        Assert.AreEqual(0, inert.MovementFrame.P.Y, 1e-12);
        Assert.Throws<NotSupportedException>(() => inert.CrossBoundary(World(default), start));
    }

    [TestMethod]
    public void CircularThroatRetainsOnlyTheEquatorialWalkingSection()
    {
        var side = new ThroatSide(R, 2, D4.Pole, D4.Right, D4.Up, D4.Back);
        Assert.AreEqual(2, side.GroundSection()!.Aperture, 1e-12);
        Assert.AreEqual(2, side.GroundSection(S3Ground.Equator)!.Aperture, 1e-12);
        foreach (var level in Levels)
            Assert.Throws<NotSupportedException>(() => side.GroundSection(level));
    }

    [TestMethod]
    public void SweepFindsEntryEvenWhenBothEndsAreClear()
    {
        foreach (var level in Levels)
        {
            var foot = level.FootFrame(S3Frame.Identity);
            // A geodesic tangent to this level bends away on both sides.
            var start = foot.Travel(foot.Back, -.15);
            var ray = new ArcRay(start.P, start.Back);
            const double radius = .03;
            Assert.IsGreaterThan(radius, Math.Abs(level.HeightAngle(ray.P)) * R);
            Assert.IsGreaterThan(radius, Math.Abs(level.HeightAngle(ray.At(.3))) * R);
            var world = new CapsuleWorld(R, [], ground: level);
            Assert.IsTrue(world.SweepSphere(ray, .3, radius, out double first, out var normal));
            Assert.IsLessThan(.15, first);
            Assert.AreEqual(radius, Math.Abs(level.HeightAngle(ray.At(first))) * R, 1e-10);
            Assert.IsLessThan(0, normal.Dot(ray.Tangent(first)));
        }
    }

    [TestMethod]
    public void EmbeddedSpawnExitsAlongTheSurface()
    {
        foreach (var level in Levels)
        {
            var foot = level.FootFrame(S3Frame.Identity).Yaw(.28);
            var column = new CollisionProxy(foot, R,
                new(D4.Right, D4.Up, D4.Back, new(1,1,1,0), 0), new(.5,2,.7,0), ProxyShape.Box);
            var world = new CapsuleWorld(R, [column], ground: level);
            var clear = world.ClearPlacement(foot, Profile.Radius, Profile.Height);
            Assert.AreEqual(0, level.HeightAngle(clear.P), 1e-10);
            Assert.IsLessThan(1e-10, clear.Up.AngleTo(level.Normal(clear.P)));
            Assert.IsGreaterThan(.71, foot.P.AngleTo(clear.P)*R);
            var shape = new S3Capsule(Profile.Radius, Profile.Height - 2*Profile.Radius);
            var eye = shape.Eye(clear, R);
            Assert.IsFalse(world.SweepCapsule(shape, eye, eye, out _));
        }
    }

    [TestMethod]
    public void ElevatedDeckWallAndLandingFollowLocalUp()
    {
        foreach (var level in Levels)
        {
            var f = level.FootFrame(S3Frame.Identity);
            CollisionProxy Box(double y, double z, double height, double depth, bool deck) =>
                new(f, R, new(D4.Right, new(0, 1, 0, -y), new(0, 0, 1, -z), new(1,1,1,0), Math.Abs(z)),
                    new(1.5,height,depth,0), ProxyShape.Box, deck);
            var world = new CapsuleWorld(R, [Box(.3, 0, .3, .8, true), Box(1, 3, 1, .1, false)], ground: level);
            Assert.AreEqual(R * Math.Atan(.6/R), world.SupportHeight(f.P, .7), 1e-10);
            var walker = Walker(world);
            walker.Visit(new(f, 0, .6));
            Assert.IsTrue(walker.Grounded);
            Assert.AreEqual(Profile.EyeHeight + R * Math.Atan(.6/R), level.HeightAngle(walker.Camera.P) * R, 1e-5);
            walker.Move(0,0,1,1.6, seconds: .4);
            walker.Move(0,0,0,0, seconds: .6);
            Assert.IsTrue(walker.Grounded);
            Assert.AreEqual(Profile.EyeHeight, level.HeightAngle(walker.Camera.P) * R, 1e-5);
            walker.Move(0,0,1,5, seconds: 1);
            var stop = walker.MovementFrame;
            var plane = (f.P * 2.9 - f.Back * R).Unit();
            double Clearance(double h) => R * Math.Asin(plane.Dot(stop.Travel(stop.Up, h/R).P));
            double clearance = Math.Min(Clearance(Profile.Radius), Clearance(Profile.Height - Profile.Radius));
            Assert.AreEqual(Profile.Radius, clearance, .002, $"{level.Angle} wall clearance");
            walker.Move(0,0,1,1, seconds: .3);
            Assert.IsLessThan(.001, stop.P.AngleTo(walker.MovementFrame.P) * R);
            Assert.IsTrue(walker.Grounded);
        }
    }
}
