using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;

namespace Earshot.App.Motion;

/// <summary>Something that animates frame by frame.</summary>
public interface IFrameAnimated
{
    /// <summary>Advances by <paramref name="dt"/> seconds. Return false once there's nothing left to animate.</summary>
    bool OnFrame(double dt);
}

/// <summary>
/// One shared hook into WPF's render loop, held only while something is actually moving.
/// </summary>
/// <remarks>
/// While anything is subscribed to <see cref="CompositionTarget.Rendering"/>, WPF runs a full frame
/// cycle on every vsync even when nothing changed, so skipping frames inside the handler still
/// costs CPU. Springs that are moving get every frame through <see cref="Request"/>; slow ambient
/// motion (water at rest, a graph that updates twice a second) uses <see cref="RequestAfter"/>,
/// which wakes the item for a single frame from one shared timer and leaves the render loop idle
/// in between. Each item keeps its own clock, so its dt is right however it was woken.
/// </remarks>
public static class FrameTicker
{
    private static readonly HashSet<IFrameAnimated> Active = new();
    private static readonly List<IFrameAnimated> Scratch = new();
    private static readonly Dictionary<IFrameAnimated, double> LastFrame = new();
    private static readonly Dictionary<IFrameAnimated, double> Due = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static DispatcherTimer? _timer;
    private static bool _hooked;
    private static TimeSpan _lastRenderTime;

    /// <summary>Seconds since the app started; a steady clock for ambient motion.</summary>
    public static double Now => FixedNow ?? Clock.Elapsed.TotalSeconds;

    /// <summary>Test hooks only: a clock the recorder steps itself, so offscreen frames are deterministic.</summary>
    internal static double? FixedNow { get; set; }

    /// <summary>Asks for every frame until <paramref name="item"/> reports it has settled.</summary>
    public static void Request(IFrameAnimated item)
    {
        // Coming back from a scheduled wake keeps the item's clock; a fresh start begins one frame back
        // so the first step is a normal frame rather than a jump.
        if (!Due.Remove(item) && !Active.Contains(item)) LastFrame[item] = Now - 1.0 / 60;
        Hook(item);
    }

    /// <summary>Gives <paramref name="item"/> one frame after <paramref name="seconds"/>, without holding the render loop.</summary>
    public static void RequestAfter(IFrameAnimated item, double seconds)
    {
        double due = Now + Math.Max(0.001, seconds);
        Due[item] = Due.TryGetValue(item, out var existing) ? Math.Min(existing, due) : due;
        ArmTimer();
    }

    public static void Cancel(IFrameAnimated item)
    {
        Active.Remove(item);
        Due.Remove(item);
        LastFrame.Remove(item);
    }

    private static void Hook(IFrameAnimated item)
    {
        if (!Active.Add(item) || _hooked) return;
        _hooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void ArmTimer()
    {
        if (Due.Count == 0)
        {
            _timer?.Stop();
            return;
        }
        double next = double.MaxValue;
        foreach (var t in Due.Values) next = Math.Min(next, t);
        _timer ??= CreateTimer();
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.001, next - Now));
        _timer.Start();
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            double now = Now + 0.004;
            Scratch.Clear();
            foreach (var (item, due) in Due)
                if (due <= now) Scratch.Add(item);
            foreach (var item in Scratch)
            {
                Due.Remove(item);
                Hook(item);
            }
            ArmTimer();
        };
        return timer;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        // WPF can raise Rendering more than once per frame; only step once per presented frame.
        if (e is RenderingEventArgs r)
        {
            if (r.RenderingTime == _lastRenderTime) return;
            _lastRenderTime = r.RenderingTime;
        }

        double now = Now;
        Scratch.Clear();
        Scratch.AddRange(Active);
        foreach (var item in Scratch)
        {
            double last = LastFrame.TryGetValue(item, out var l) ? l : now - 1.0 / 60;
            double dt = Math.Clamp(now - last, 0, 0.1);
            LastFrame[item] = now;
            if (!item.OnFrame(dt)) Active.Remove(item);
        }

        if (Active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            _hooked = false;
        }
    }
}
