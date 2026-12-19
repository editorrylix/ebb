namespace Earshot.App.Motion;

/// <summary>
/// A damped spring that moves a value toward a target. Defined the way designers think about it:
/// <c>response</c> is roughly how long one swing takes (seconds) and <c>damping</c> is 1 for no
/// overshoot, below 1 for a little bounce. Retargeting mid-flight keeps the current velocity, so
/// interrupted animations never jerk.
/// </summary>
public sealed class Spring
{
    private const double MaxStep = 1.0 / 240; // fixed sub-steps keep it stable at any frame rate
    private double _stiffness;
    private double _damping;

    public Spring(double response = 0.42, double damping = 0.86, double value = 0)
    {
        Configure(response, damping);
        Value = Target = value;
    }

    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }

    /// <summary>How close counts as "arrived" (in the value's own units).</summary>
    public double Precision { get; set; } = 0.002;

    public bool IsSettled => Velocity == 0 && Value == Target;

    public void Configure(double response, double damping)
    {
        double omega = 2 * Math.PI / Math.Max(0.02, response);
        _stiffness = omega * omega;
        _damping = 2 * damping * omega;
    }

    /// <summary>Jumps straight to <paramref name="value"/> with no motion.</summary>
    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
    }

    /// <summary>Gives the spring a push (units per second) without changing its target.</summary>
    public void Kick(double velocity) => Velocity += velocity;

    /// <summary>Advances by <paramref name="dt"/> seconds. Returns true while still moving.</summary>
    public bool Step(double dt)
    {
        if (IsSettled) return false;
        dt = Math.Min(dt, 0.1);
        int steps = Math.Max(1, (int)Math.Ceiling(dt / MaxStep));
        double h = dt / steps;
        double x = Value, v = Velocity, t = Target;
        for (int i = 0; i < steps; i++)
        {
            double a = -_stiffness * (x - t) - _damping * v;
            v += a * h;
            x += v * h;
        }

        if (Math.Abs(x - t) < Precision && Math.Abs(v) < Precision * 10)
        {
            Value = t;
            Velocity = 0;
            return false;
        }

        Value = x;
        Velocity = v;
        return true;
    }
}

/// <summary>Shared spring personalities so motion feels consistent across the app.</summary>
public static class Springs
{
    /// <summary>Shape changes of the island: quick with a gentle settle.</summary>
    public static Spring Morph(double value = 0) => new(0.5, 0.78, value);

    /// <summary>Content fading and sliding in.</summary>
    public static Spring Content(double value = 0) => new(0.34, 1.0, value);

    /// <summary>Slow, liquid moves like the water level.</summary>
    public static Spring Liquid(double value = 0) => new(0.9, 0.9, value);

    /// <summary>A playful bump used for cue pulses.</summary>
    public static Spring Bouncy(double value = 0) => new(0.38, 0.55, value);
}
