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
    private double _height, _eyeOffset;
    private D4 _velocity;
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
        bool changed = _collision.Ground != collision.Ground;
        bool restore = !_collision.GroundEnabled && collision.GroundEnabled;
        _collision = collision;
        _profile = profile ?? _profile;
        if (!collision.GroundEnabled) { _flight = camera; Flying = true; }
        else if (restore) { Visit(new(collision.Ground.FootFrame(camera), 0)); return; }
        else if (Flying && changed) _body = collision.Ground.FootFrame(camera);
        else if (!Flying)
        {
            if (changed) _body = collision.Ground.FootFrame(_body);
            Place(_height);
        }
        ClearPlacement();
    }

    public void Visit(WalkPose arrival)
    {
        if (!_collision.GroundEnabled)
        {
            Flying = true;
            _flight = _collision.ClearPlacement(arrival.Ground.Pitch(arrival.Pitch), _profile.Radius, 0);
            return;
        }
        Flying = false;
        _body = _collision.Ground == S3Ground.Equator ? arrival.Ground : _collision.Ground.FootFrame(arrival.Ground);
        Place(arrival.Elevation);
        ClearPlacement();
        _pitch = arrival.Pitch;
    }

    public void ToggleFlight()
    {
        if (!_collision.GroundEnabled) return;
        if (!Flying) { _flight = Camera; Flying = true; return; }
        Flying = false;
        _pitch = 0;
        double feet = _collision.Ground.HeightAngle(_flight.P) * _collision.Radius - _profile.EyeHeight;
        // A perforated floor can have valid landings below it.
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
        if (!_collision.GroundEnabled || _collision.Ground != S3Ground.Equator) return;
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
        if (!_collision.GroundEnabled) return;
        if (_collision.Ground != S3Ground.Equator)
        {
            _body = _collision.Ground.FootFrame(_flight);
            return;
        }
        D4 back = _flight.Back.Reject(D4.Up).Reject(_body.P);
        if (back.Length < 1e-9) return;
        back = back.Unit();
        _body = new(-D4.Hodge(D4.Up, back, _body.P), D4.Up, back, _body.P);
    }

    public void ClearPlacement()
    {
        if (Flying)
        {
            if (!_collision.GroundEnabled)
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
        if (!Flying && (_collision.Ground != S3Ground.Equator || destination.Ground != S3Ground.Equator))
            throw new NotSupportedException("Walking through a circular throat requires two equatorial sections.");
        if (!Flying && _velocity != default)
        {
            var from = _body.Travel(_body.Up, _height / _collision.Radius);
            var to = mapped.Travel(mapped.Up, _height / destination.Radius);
            _velocity = to.Local(_velocity.Dot(from.Right), _velocity.Dot(from.Up), _velocity.Dot(from.Back));
        }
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
            int strides = Math.Max(1, (int)Math.Ceiling(Math.Max(metres / .18, seconds * 30)));
            for (int i = 0; i < strides; i++)
                Walk(_body.Local(x, 0, z), metres / strides, seconds / strides);
            return;
        }
        if (movement.Length < 1e-12) return;
        if (_collision.GroundEnabled && !collideInFlight)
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
        _eyeOffset = 0;
        _velocity = default;
    }

    private void SetFoot(S3Frame sole)
    {
        _body = _collision.Ground.FootFrame(sole);
        _height = _collision.Ground.HeightAngle(sole.P) * _collision.Radius;
    }

    private void Walk(D4 direction, double metres, double dt)
    {
        if (_revision != _collision.Revision) ClearPlacement();
        double r = _collision.Radius;
        var gravity = _collision.Gravity;
        bool standard = _collision.Ground.Kind == GroundKind.Equator && gravity == S3Gravity.Standard;
        if (Grounded && !_collision.HasElevation && _height == 0 && _collision.ContinuousGround &&
            (standard || gravity.SampleAcceleration(_body.P).Dot(_body.Up) <= 1e-10))
        {
            if (direction.Length > 1e-12)
                _body = _collision.Move(_body, direction.Unit(), metres, _profile.Radius, _profile.Height);
            return;
        }
        var origin = _body;
        double before = _height;
        var sole = _body.Travel(_body.Up, before / r);
        if (metres > 0 && direction.Length > 1e-12)
        {
            var moved = _collision.Move(sole, direction.Unit(), metres, _profile.Radius, _profile.Height);
            SetFoot(moved);
        }
        sole = _body.Travel(_body.Up, before / r);
        bool lifts = gravity.SampleAcceleration(sole.P).Dot(sole.Up) > 1e-10;
        double support = _collision.SupportHeight(_body.P, before + (Grounded ? StepUp : 0) + 1e-8);
        if (!lifts && double.IsFinite(support) && support >= before - (Grounded ? StepDownMax : 0) - 1e-9)
        {
            if (support > before + .002)
            {
                // A step lifts the upper sphere too. Check its ascent under
                // lintels before committing either part of the stride.
                var head = Shape.Eye(sole, r);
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
            _velocity = default;
            _eyeOffset = Math.Clamp(_eyeOffset + before - _height, -.35, .35) * Math.Exp(-dt / .085);
            return;
        }
        _supported = false;
        _eyeOffset = 0;
        if (dt <= 0) return;
        var next = gravity.Integrate(sole, ref _velocity, dt, r);
        next = next.AlignUp(_collision.Ground.Normal(next.P));
        var eye = Shape.Eye(sole, r);
        var target = Shape.Eye(next, r);
        if (_collision.SweepCapsule(Shape, eye, target, out var hit))
        {
            var reached = (eye.P * (1 - hit.Fraction) + target.P * hit.Fraction).Unit();
            var standing = eye.At(reached).AlignUp(_collision.Ground.Normal(reached));
            SetFoot(Shape.Sole(standing, r));
            _supported = hit.Walkable && hit.Normal.Dot(standing.Up) > .05 && hit.WalkableNormal.Dot(standing.Up) > .55;
            if (_supported && hit.SurfaceId == -1) _height = 0;
            _velocity = _supported ? default : _velocity.Reject(hit.Normal);
        }
        else SetFoot(next);
    }
}
