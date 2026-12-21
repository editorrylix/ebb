using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Earshot.App.Motion;
using Earshot.App.Services;
using Earshot.Core.Analysis;
using Earshot.Core.Engine;

namespace Earshot.App.Island;

/// <summary>
/// Test hook (--record-island &lt;folder&gt;): plays scripted stories through the real island offscreen
/// on a stepped clock and saves each one as a transparent 60 fps PNG sequence, for the demo video.
/// Nothing is shown, captured or played: the music is the built-in demo track.
/// </summary>
internal static class IslandRecorder
{
    private const int W = 460, H = 300, Scale = 3, Fps = 60;

    private sealed record Beat(double At, Action Do);

    public static void Record(string folder)
    {
        Directory.CreateDirectory(folder);
        var engine = new AdaptiveAudioEngine(Path.Combine(folder, "engine")); // constructed, never started
        var music = new NowPlayingService();
        FrameTicker.FixedNow = 1000;
        music.StartDemo();

        var waiting = new EngineStatus(EngineState.WaitingForGame, "Balanced");
        var game = new EngineStatus(EngineState.Listening, "Competitive", "VALORANT", "VALORANT-Win64-Shipping", Mode: EngineMode.Game);
        var focus = new EngineStatus(EngineState.Listening, "Balanced", "YouTube", "chrome", Mode: EngineMode.Focus);

        // Story 1: music, a peek at the player, then a game, footsteps, and clutch.
        {
            var c = new IslandController(engine, music) { GameCount = 28 };
            var duck = new Envelope();
            var beats = new List<Beat>
            {
                new(0.0, () => c.Update(waiting, true, false)),
                new(2.6, () => OverlayIsland.ForceExpanded = true),
                new(6.4, () => OverlayIsland.ForceExpanded = false),
                new(8.0, () => c.Update(game, true, false)),
                new(12.4, () => duck.To(11, 0.18)),
                new(16.4, () => duck.To(0, 1.3)),
                new(18.6, () => { c.Update(game, true, true); duck.To(24, 0.25); }),
                new(21.8, () => { c.Update(game, true, false); duck.To(0, 1.5); }),
            };
            for (double t = 12.55; t < 16.2; t += 0.42) { double at = t; beats.Add(new(at, () => c.PushCue(new CueEvent(at, CueCategory.Footstep, 0.9f, 0.8f)))); }
            beats.Add(new(14.3, () => c.PushCue(new CueEvent(14.3, CueCategory.Voice, 0.9f, 0.9f))));
            Run(Path.Combine(folder, "game"), c, beats, duck, 24.5);
        }

        // Story 2: a video in front talks, the music steps aside for the voice, then drifts back.
        {
            var c = new IslandController(engine, music) { GameCount = 28 };
            var duck = new Envelope();
            var beats = new List<Beat>
            {
                new(0.0, () => c.Update(waiting, true, false)),
                new(1.6, () => { c.Update(focus, true, false); duck.To(9, 0.3); }),
                new(5.6, () => duck.To(0, 1.4)),
            };
            for (double t = 1.8; t < 5.4; t += 0.6) { double at = t; beats.Add(new(at, () => c.PushCue(new CueEvent(at, CueCategory.Voice, 0.9f, 0.85f)))); }
            Run(Path.Combine(folder, "focus"), c, beats, duck, 8.0);
        }
        FrameTicker.FixedNow = null;
    }

    private static void Run(string folder, IslandController c, List<Beat> beats, Envelope duck, double seconds)
    {
        Directory.CreateDirectory(folder);
        beats.Sort((a, b) => a.At.CompareTo(b.At));
        double start = 1000; // well past any real timestamps the controller has seen
        FrameTicker.FixedNow = start;
        var island = new OverlayIsland { Controller = c, OverlayMode = "always", Dock = IslandDock.Top };
        island.Measure(new Size(W, H));
        island.Arrange(new Rect(0, 0, W, H));
        var frame = (IFrameAnimated)island;

        int next = 0, frames = (int)(seconds * Fps);
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)Fps;
            FrameTicker.FixedNow = start + t;
            while (next < beats.Count && beats[next].At <= t) beats[next++].Do();
            c.DuckOverride = duck.At(t);
            frame.OnFrame(1.0 / Fps);
            island.UpdateLayout();

            var bitmap = new RenderTargetBitmap(W * Scale, H * Scale, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bitmap.Render(island);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, $"{i:0000}.png"));
            encoder.Save(file);
        }
        FrameTicker.Cancel(frame);
        OverlayIsland.ForceExpanded = false;
        island.Controller = null;
    }

    /// <summary>A duck depth that eases from where it is to a target, like the engine's envelope.</summary>
    private sealed class Envelope
    {
        private double _from, _to, _start, _length = 1e-6, _now;
        public void To(double db, double seconds) { _from = At(_now); _to = db; _start = _now; _length = Math.Max(1e-6, seconds); }
        public double At(double t)
        {
            _now = t;
            double k = Math.Clamp((t - _start) / _length, 0, 1);
            k = 1 - Math.Pow(1 - k, 3);
            return _from + (_to - _from) * k;
        }
    }
}
