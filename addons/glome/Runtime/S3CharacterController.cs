#nullable enable
using System;
using Glome.Core;
using Godot;

namespace Glome;

[Tool, GlobalClass]
public partial class S3CharacterController : Node3D
{
    [Export] public float BodyRadius { get; set; } = 0.28f;
    [Export] public float BodyHeight { get; set; } = 1.8f;
    [Export] public float EyeHeight { get; set; } = 1.65f;
    [Export] public float WalkSpeed { get; set; } = 3.4f;
    [Export] public float SprintSpeed { get; set; } = 6.8f;
    [Export] public float FlightSpeed { get; set; } = 6.6f;
    [Export] public float MouseSensitivity { get; set; } = 0.0022f;
    [Export] public bool CaptureMouseOnStart { get; set; } = true;
    [Export] public bool EnableDefaultInput { get; set; } = true;

    private EquatorialCharacter? _motor;
    private S3Camera3D? _camera;
    private Input.MouseModeEnum? _previousMouseMode;
    public bool Flying => _motor?.Flying ?? false;
    public bool Grounded => _motor?.Grounded ?? false;

    private WalkPose Arrival(double radius, bool enabled, S3Ground ground)
    {
        var authored = GlomeChart.At(this, radius);
        if (!enabled) return new(authored, 0);
        var foot = ground.FootFrame(authored);
        var up = ground == S3Ground.Equator ? D4.Up : ground.Normal(authored.P);
        return new(foot, Math.Asin(Math.Clamp(-authored.Back.Dot(up), -1, 1)));
    }

    internal S3Frame AuthoredEye(double radius)
    {
        var space = GlomeChart.SpaceOf(this);
        bool enabled = space?.GroundEnabled != false;
        var pose = Arrival(radius, enabled, space?.Ground ?? default);
        return enabled ? pose.Eye(radius, EyeHeight) : pose.Ground;
    }

    internal void Bind(S3Camera3D camera, CapsuleWorld world)
    {
        _camera = camera;
        var profile = new BodyProfile(BodyRadius, BodyHeight, EyeHeight);
        if (_motor != null) _motor.SetWorld(world, profile);
        else
        {
            _motor = new(world.Radius, Arrival(world.Radius, world.GroundEnabled, world.Ground), profile, world);
            if (CaptureMouseOnStart && EnableDefaultInput && DisplayServer.GetName() != "headless") Capture();
        }
        camera.DrivenEye = _motor.VisualCamera;
    }

    internal void Unbind()
    {
        if (IsInstanceValid(_camera)) _camera!.DrivenEye = null;
        _camera = null;
        _motor = null;
        ReleaseMouse();
    }

    public override void _ExitTree() => Unbind();

    public void Move(Vector3 direction, double delta, bool sprint = false)
    {
        if (_motor == null || delta <= 0) return;
        var speed = Flying ? FlightSpeed : sprint ? SprintSpeed : WalkSpeed;
        _motor.Move(direction.X, direction.Y, direction.Z, speed * delta, seconds: delta);
        _camera!.DrivenEye = _motor.VisualCamera;
    }

    public void Look(Vector2 motion)
    {
        if (_motor == null) return;
        _motor.Look(motion.X * MouseSensitivity, -motion.Y * MouseSensitivity);
        _camera!.DrivenEye = _motor.VisualCamera;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_motor == null || !EnableDefaultInput) return;
        static int Press(Key key, Key alternate) =>
            Input.IsPhysicalKeyPressed(key) || Input.IsPhysicalKeyPressed(alternate) ? 1 : 0;
        Move(new(Press(Key.D, Key.Right) - Press(Key.A, Key.Left),
            (Input.IsPhysicalKeyPressed(Key.Space) ? 1 : 0) - (Input.IsPhysicalKeyPressed(Key.Ctrl) ? 1 : 0),
            Press(Key.S, Key.Down) - Press(Key.W, Key.Up)), delta, Input.IsPhysicalKeyPressed(Key.Shift));
    }

    private void Capture()
    {
        _previousMouseMode ??= Input.MouseMode;
        Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    private void ReleaseMouse()
    {
        if (_previousMouseMode is { } mode && Input.MouseMode == Input.MouseModeEnum.Captured)
            Input.MouseMode = mode;
        _previousMouseMode = null;
    }

    public override void _UnhandledInput(InputEvent input)
    {
        if (_motor == null || !EnableDefaultInput) return;
        if (input is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            if (_previousMouseMode != null) ReleaseMouse();
            else Capture();
        }
        else if (input is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured) Look(motion.Relative);
        else return;
        GetViewport().SetInputAsHandled();
    }
}
