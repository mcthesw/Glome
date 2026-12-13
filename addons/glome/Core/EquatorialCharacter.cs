#nullable enable
using System;

namespace Glome.Core;

public readonly record struct BodyProfile(double Radius, double Height, double EyeHeight);

public sealed class EquatorialCharacter
{
    public const double StepUp = .45, StepDownMax = .25;
    private BodyProfile _profile;
    private CapsuleWorld _collision;
    private S3Frame _body, _flight;
    private double _pitch;
    private double _height, _fallSpeed, _eyeOffset;
    private int _revision;
    private bool _supported;
    private S3Capsule Shape => new(_profile.Radius, Math.Max(0, _profile.Height - 2 * _profile.Radius));

    public bool Flying { get; private set; }
    public bool Grounded => !Flying && _supported;
    public S3Frame Camera => Flying ? _flight : new WalkPose(_body, _pitch, _height).Eye(_collision.Radius, _profile.EyeHeight);

    public S3Frame VisualCamera => Flying || _eyeOffset == 0 ? Camera :
        new WalkPose(_body, _pitch, _height + _eyeOffset).Eye(_collision.Radius, _profile.EyeHeight);

    public EquatorialCharacter(double radius, WalkPose arrival, BodyProfile profile, CapsuleWorld? collision = null)
    {
        if (collision != null && collision.Radius != radius)
            throw new ArgumentException("Collision charts must use the motor's radius.", nameof(collision));
        _collision = collision ?? new CapsuleWorld(radius, []);
        _profile = profile;
        Visit(arrival);
    }

    public void SetWorld(CapsuleWorld collision, BodyProfile? profile = null)
    {
        var camera = Camera;
        _collision = collision;
        _profile = profile ?? _profile;
        if (!Flying) Place(_height);
        if (!collision.EquatorialGroundEnabled) { _flight = camera; Flying = true; }
        ClearPlacement();
    }

    public void Visit(WalkPose arrival)
    {
        if (!_collision.EquatorialGroundEnabled)
        {
            Flying = true;
            _flight = _collision.ClearPlacement(arrival.Ground.Pitch(arrival.Pitch), _profile.Radius, 0);
            return;
        }
        Flying = false;
        _body = arrival.Ground;
        Place(arrival.Elevation);
        ClearPlacement();
        _pitch = arrival.Pitch;
    }

    public void ToggleFlight()
    {
        if (!_collision.EquatorialGroundEnabled) return;
        if (!Flying) { _flight = Camera; Flying = true; return; }
        Flying = false;
        _pitch = 0;
        double feet = Math.Asin(_flight.P.Y) * _collision.Radius - _profile.EyeHeight;
        // Free flight can cross a solid equator. A perforated floor can have valid landings below it.
        Place(_collision.ContinuousGround ? Math.Max(0, feet) : feet);
        ClearPlacement();
    }

    public void FlyTo(S3Frame camera)
    {
        _flight = camera;
        Flying = true;
        ClearPlacement();
    }

    // Flight adds an independent six-degree-of-freedom camera. Its equatorial
    // footprint also follows great circles (project the ray's 2-plane along U).
    private void TrackFlightPosition(D4 position)
    {
        if (!_collision.EquatorialGroundEnabled) return;
        D4 ground = position.Reject(D4.Up);
        if (ground.Length < 1e-12) return; // At the vertical pole, retain the last meridian.
        ground = ground.Unit();
        D4 d = ground.Reject(_body.P);
        double angle = Math.Atan2(d.Length, ground.Dot(_body.P));
        if (angle > 1e-14)
            _body = _body.Travel(d.Length > 1e-12 ? d.Unit() : -_body.Back, angle);
    }

    private void AlignFlightHeading()
    {
        if (!_collision.EquatorialGroundEnabled) return;
        D4 back = _flight.Back.Reject(D4.Up).Reject(_body.P);
        if (back.Length < 1e-9) return;
        back = back.Unit();
        _body = new(-D4.Hodge(D4.Up, back, _body.P), D4.Up, back, _body.P);
    }

    public void ClearPlacement()
    {
        if (Flying)
        {
            if (!_collision.EquatorialGroundEnabled)
                _flight = _collision.ClearPlacement(_flight, _profile.Radius, 0);
            TrackFlightPosition(_flight.P);
            AlignFlightHeading();
            return;
        }
        var sole = _body.Travel(_body.Up, _height / _collision.Radius);
        var clear = _collision.ClearPlacement(sole, _profile.Radius, _profile.Height);
        if (sole != clear) SetFoot(clear);
        _revision = _collision.Revision;
    }

    public S3Frame MovementFrame => Flying ? _flight : _body;

    // The caller has swept up to the shell. Keep the integrator, ground
    // contact, look pitch and transported axes while switching collision charts.
    public void CrossBoundary(CapsuleWorld destination, S3Frame mapped)
    {
        if (_collision != destination)
        {
            _collision = destination;
            _revision = destination.Revision;
        }
        if (Flying)
        {
            _flight = mapped;
            TrackFlightPosition(mapped.P);
            AlignFlightHeading();
        }
        else _body = mapped;
    }

    public double Pitch => _pitch;

    public void Look(double yaw, double pitch)
    {
        if (Flying)
        {
            _flight = _flight.Yaw(yaw).Pitch(pitch).Orthonormalized();
            AlignFlightHeading();
        }
        else
        {
            _body = _body.Yaw(yaw);
            _pitch = Math.Clamp(_pitch + pitch, -1.54, 1.54);
        }
    }

    public void Move(double x, double y, double z, double metres, double roll = 0, double seconds = 0, bool collideInFlight = false)
    {
        if (Flying && roll != 0) _flight = _flight.Roll(roll);
        var frame = Flying ? _flight : _body;
        D4 movement = frame.Local(x, Flying ? y : 0, z);
        if (!Flying)
        {
            int strides = Math.Max(1, (int)Math.Ceiling(metres / .18));
            for (int i = 0; i < strides; i++)
                Walk(_body.Local(x, 0, z), metres / strides, seconds / strides);
            return;
        }
        if (movement.Length < 1e-12) return;
        if (_collision.EquatorialGroundEnabled && !collideInFlight)
        {
            // Dev flight moves cleanly along great circles without colliding/tilting on curved walls.
            _flight = _flight.Travel(movement.Unit(), metres / _collision.Radius);
            TrackFlightPosition(_flight.P);
        }
        else
        {
            _flight = _collision.Move(frame, movement.Unit(), metres, _profile.Radius, 0, TrackFlightPosition);
        }
        AlignFlightHeading();
    }

    private void Place(double desired)
    {
        double support = _collision.SupportHeight(_body.P, desired + StepUp);
        _supported = double.IsFinite(support);
        // Contact vertices come from single-precision authoring. Keep exact
        // designed horizons stable when placing the eye on the equator.
        _height = _supported ? Math.Round(support, 6) : desired;
        _eyeOffset = _fallSpeed = 0;
    }

    private void SetFoot(S3Frame sole)
    {
        var horizontal = sole.P.Reject(D4.Up).Unit();
        _body = _body.At(horizontal);
        _height = Math.Asin(Math.Clamp(sole.P.Y, -1, 1)) * _collision.Radius;
    }

    private void Walk(D4 direction, double metres, double dt)
    {
        if (_revision != _collision.Revision) ClearPlacement();
        double r = _collision.Radius;
        if (Grounded && !_collision.HasElevation && _height == 0 && _collision.ContinuousGround)
        {
            if (direction.Length > 1e-12)
                _body = _collision.Move(_body, direction.Unit(), metres, _profile.Radius, _profile.Height);
            return;
        }
        var origin = _body;
        double before = _height;
        var sole = _body.Travel(D4.Up, before / r);
        if (metres > 0 && direction.Length > 1e-12)
        {
            var moved = _collision.Move(sole, direction.Unit(), metres, _profile.Radius, _profile.Height);
            SetFoot(moved);
        }
        double gravity = S3Gravity.StandardStrength * Math.Cos(before / r);
        double drop = (_fallSpeed + .5 * gravity * dt) * dt;
        double support = _collision.SupportHeight(_body.P, before + (Grounded ? StepUp : 0) + 1e-8);
        if (double.IsFinite(support) && support >= before - (Grounded ? StepDownMax : drop) - 1e-9)
        {
            if (support > before + .002)
            {
                // A step lifts the upper sphere too. Check its ascent under
                // lintels before committing either part of the stride.
                var head = Shape.Eye(_body.Travel(D4.Up, before / r), r);
                if (_collision.SweepCapsule(new(_profile.Radius, 0), head,
                    head.Travel(head.Up, (support - before) / r), out _))
                {
                    _body = origin;
                    _height = before;
                    return;
                }
            }
            _height = support;
            _supported = true;
            _fallSpeed = 0;
            _eyeOffset = Math.Clamp(_eyeOffset + before - _height, -.35, .35) * Math.Exp(-dt / .085);
            return;
        }
        _supported = false;
        var eye = Shape.Eye(_body.Travel(D4.Up, before / r), r);
        var lower = eye.Travel(-eye.Up, drop / r);
        if (drop > 0 && _collision.SweepCapsule(Shape, eye, lower, out var hit) &&
            hit.Normal.Dot(eye.Up) > .05)
        {
            var reached = (eye.P * (1 - hit.Fraction) + lower.P * hit.Fraction).Unit();
            SetFoot(Shape.Sole(eye.At(reached), r));
            _supported = hit.Walkable;
            _fallSpeed = 0;
        }
        else
        {
            _height = before - drop;
            _fallSpeed += gravity * dt;
        }
        _eyeOffset = 0;
    }
}
