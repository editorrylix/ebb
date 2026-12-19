using System.Diagnostics;
using System.Windows.Media;

namespace Earshot.App.Motion;

/// <summary>Something that animates frame by frame.</summary>
public interface IFrameAnimated
{
    /// <summary>Advances by <paramref name="dt"/> seconds. Return false once there's nothing left to animate.</summary>
    bool OnFrame(double dt);
}

/// <summary>
/// One shared hook into WPF's render loop. Elements ask for frames only while they are moving and
/// drop out when they settle, so a resting app costs nothing per frame.
/// </summary>
public static class FrameTicker
{
    private static readonly HashSet<IFrameAnimated> Active = new();
    private static readonly List<IFrameAnimated> Scratch = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static bool _hooked;
    private static double _last;
    private static TimeSpan _lastRenderTime;

    /// <summary>Seconds since the app started; a steady clock for ambient motion.</summary>
    public static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>Asks for frames until <paramref name="item"/> reports it has settled.</summary>
    public static void Request(IFrameAnimated item)
    {
        if (!Active.Add(item) || _hooked) return;
        _hooked = true;
        _last = Now;
        CompositionTarget.Rendering += OnRendering;
    }

    public static void Cancel(IFrameAnimated item) => Active.Remove(item);

    private static void OnRendering(object? sender, EventArgs e)
    {
        // WPF can raise Rendering more than once per frame; only step once per presented frame.
        if (e is RenderingEventArgs r)
        {
            if (r.RenderingTime == _lastRenderTime) return;
            _lastRenderTime = r.RenderingTime;
        }

        double now = Now;
        double dt = Math.Clamp(now - _last, 0, 0.1);
        _last = now;

        Scratch.Clear();
        Scratch.AddRange(Active);
        foreach (var item in Scratch)
        {
            if (!item.OnFrame(dt)) Active.Remove(item);
        }

        if (Active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            _hooked = false;
        }
    }
}
