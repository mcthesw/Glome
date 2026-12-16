#nullable enable
namespace Glome.Core;

// Potential per unit mass in m²/s². Acceleration is its negative intrinsic
// gradient, in m/s², including at the two zero-field circles of a torus.
public readonly record struct S3Gravity(D4 Vertical, double Strength)
{
    public const double StandardStrength = 9.81;
    public static S3Gravity Standard => new(D4.Up, StandardStrength);
    public S3Ground Reference { get; private init; }

    // The chosen level is at zero potential, with acceleration -strength * normal.
    public static S3Gravity ForGround(S3Ground ground, double strength = StandardStrength) =>
        new(ground.IsTorus ? default : D4.Up, strength) { Reference = ground };

    public D4 SampleAcceleration(D4 position) => Reference.IsTorus
        ? -S3Ground.XY(position).Reject(position) * (Strength / (Reference.Sin * Reference.Cos))
        : -Vertical.Reject(position) * (Strength / Reference.Cos);

    public double SpecificPotential(D4 position, double radius)
    {
        double s = Reference.Sin;
        double level = Reference.IsTorus
            ? (S3Ground.XY(position).Dot(position) - s*s) / (2*s)
            : Vertical.Dot(position) - s;
        return Strength * radius * level / Reference.Cos;
    }

    // A kick on each side of a great-circle drift keeps velocity tangent.
    public S3Frame Integrate(S3Frame frame, ref D4 velocity, double seconds, double radius)
    {
        velocity = velocity.Reject(frame.P) + SampleAcceleration(frame.P) * (.5 * seconds);
        double speed = velocity.Length;
        if (speed > 1e-14) frame = frame.Travel(velocity / speed, speed * seconds / radius, ref velocity);
        velocity += SampleAcceleration(frame.P) * (.5 * seconds);
        return frame;
    }
}
