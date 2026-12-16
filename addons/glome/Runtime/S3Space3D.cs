#nullable enable
using Godot;
using Glome.Core;
using System;
using System.Linq;

namespace Glome;

public enum S3GravityMode { MatchGround, Linear, ProductTorus, None }

public sealed record S3BakeSnapshot(long Revision, BakedGeometry Geometry,
                                    CapsuleWorld Collision, Node3D[]? TriangleOwners, GlomeMaterials? Materials,
                                    GlomeLight[] Lights, EnvironmentBlock Environment)
{
    public GlomeAuthoringSources? AuthoringSources { get; init; }
    public GlomeLightSource[] LightSources { get; init; } = [];
    public S3Ground Ground => Geometry.Ground;
    public S3Gravity Gravity => Collision.Gravity;
}

[Tool, GlobalClass]
public partial class S3Space3D : Node3D
{
    private double _radius = 1;

    [Export]
    public double Radius
    {
        get => _radius;
        set
        {
            if (!double.IsFinite(value)) return;
            double radius = ConstrainRadius(value);
            if (!double.IsFinite(radius) || radius <= 0 || _radius == radius) return;
            _radius = radius;
            OnRadiusChanged();
            RequestRebake();
        }
    }

    private bool _groundEnabled = true;
    private GroundKind _groundShape;
    private double _latitude = -30, _ratio = 1, _strength = S3Gravity.StandardStrength;
    private S3GravityMode _gravityMode;
    private Vector4 _axis = new(0, 1, 0, 0);

    private void SetField<T>(ref T current, T value)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(current, value)) return;
        current = value;
        RequestRebake();
    }

    /// <summary>Legacy serialized switch for all analytic ground shapes.</summary>
    [Export] public bool EquatorialGroundEnabled { get => _groundEnabled; set => SetField(ref _groundEnabled, value); }
    [Export] public GroundKind GroundShape { get => _groundShape; set => SetField(ref _groundShape, value); }
    [Export(PropertyHint.Range, "-89,89,0.01,degrees")]
    public double SphereLatitudeDegrees
    {
        get => _latitude;
        set { if (Math.Abs(value) < 90) SetField(ref _latitude, value); }
    }
    /// <summary>XY circle radius divided by ZW circle radius. One selects the Clifford torus.</summary>
    [Export(PropertyHint.Range, "0.02,50,0.001,exp")]
    public double TorusRadiusRatio
    {
        get => _ratio;
        set { if (value > 0 && Math.Atan(value) < Math.PI / 2) SetField(ref _ratio, value); }
    }
    [Export] public S3GravityMode GravityMode { get => _gravityMode; set => SetField(ref _gravityMode, value); }
    [Export] public double GravityStrength
    {
        get => _strength;
        set { if (double.IsFinite(value)) SetField(ref _strength, value); }
    }
    [Export] public Vector4 GravityAxis
    {
        get => _axis;
        set { if (value.IsFinite() && value.LengthSquared() > 1e-20f) SetField(ref _axis, value); }
    }

    public bool GroundEnabled => EquatorialGroundEnabled && Environment?.EquatorialGroundEnabled != false;
    public S3Ground Ground => GroundShape switch
    {
        GroundKind.SmallSphere => S3Ground.SmallSphere(double.DegreesToRadians(SphereLatitudeDegrees)),
        GroundKind.ProductTorus => S3Ground.ProductTorus(TorusRadiusRatio),
        _ => S3Ground.Equator
    };
    public S3Gravity Gravity => GravityMode switch
    {
        S3GravityMode.None => default,
        S3GravityMode.Linear => new(new D4(_axis.X, _axis.Y, _axis.Z, _axis.W).Unit(), GravityStrength),
        S3GravityMode.ProductTorus => S3Gravity.ForGround(S3Ground.ProductTorus(), GravityStrength),
        _ => S3Gravity.ForGround(Ground, GravityStrength)
    };

    [Export] public S3Environment Environment { get; set; } = new();
    [Export] public bool AutoStart { get; set; } = true;
    [Export] public S3RenderProgram? RenderProgram { get; set; }
    [Export] public TextureRect? OutputTarget { get; set; }
    [Export] public ShaderMaterial? OutputMaterial { get; set; }
    [Export(PropertyHint.Range, "0.1,2,0.05,or_greater")] public float ResolutionScale { get; set; } = 1;
    [Export] public CanvasItem.TextureFilterEnum DisplayFilter { get; set; } = CanvasItem.TextureFilterEnum.Linear;
    [Export] public BakeVisibility BakeVisibilityPolicy { get; set; } = BakeVisibility.HonoredUpToRoot;

    private GlomeStandaloneSession? _session;
    private bool _rebake;
    public Texture2D? OutputTexture => _session?.Output;

    internal S3Camera3D? CurrentCamera() => GlomeChart.Descendants(this).OfType<S3Camera3D>().FirstOrDefault(c => c.Current);
    internal S3Frame DefaultEye() => new WalkPose(Ground.FootFrame(S3Frame.Identity), 0).Eye(Radius, 1.65);
    internal S3Frame InitialView() => CurrentCamera()?.EyeFrame(Radius) ?? DefaultEye();

    internal void CamerasChanged(S3Camera3D? camera) => _session?.CamerasChanged(camera);
    internal event Action? BakeInvalidated;
    internal long BakeGeneration { get; private set; }
    internal long BeginBake() => ++BakeGeneration;
    public void RequestRebake()
    {
        BakeGeneration++;
        _rebake = _session != null;
        BakeInvalidated?.Invoke();
    }

    public override void _Ready()
    {
        if (!AutoStart || Engine.IsEditorHint()) return;
        _session = new(this);
        try { _session.Start(); }
        catch (Exception e) { StopSession(); GD.PushError(e.ToString()); }
    }

    public override void _Process(double delta)
    {
        if (_session == null) return;
        try
        {
            if (_rebake) { _rebake = false; _session.Rebake(); }
            _session.Process(delta);
        }
        catch (Exception e) { StopSession(); GD.PushError(e.ToString()); }
    }

    private void StopSession()
    {
        _session?.Dispose();
        _session = null;
        _rebake = false;
    }

    public override void _ExitTree()
    {
        StopSession();
        RequestReady();
    }

    // Only a completed bake advances the revision and replaces the published snapshot.
    public S3BakeSnapshot? LastBake { get; private set; }
    public long BakeRevision => LastBake?.Revision ?? 0;

    protected virtual double ConstrainRadius(double value) => value;
    internal double EffectiveRadius(double value) => ConstrainRadius(value);
    protected virtual void OnRadiusChanged() { }

    internal S3BakeSnapshot Publish(BakedGeometry geometry, CapsuleWorld collision, Node3D[]? owners, GlomeMaterials? materials,
                                    GlomeLight[] lights, EnvironmentBlock environment, GlomeLightSource[] lightSources,
                                    GlomeAuthoringSources? sources) =>
        LastBake = new(BakeRevision + 1, geometry, collision, owners, materials, lights, environment)
            { LightSources = lightSources, AuthoringSources = sources };
}
