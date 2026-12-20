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
/// Test hook (--snapshot-island &lt;folder&gt;): draws every state of the floating island offscreen and
/// saves one contact sheet, without opening a window, starting audio capture or touching playback.
/// </summary>
internal static class IslandSnapshots
{
    private const int W = 440, H = 290;

    public static void Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var engine = new AdaptiveAudioEngine(Path.Combine(folder, "engine")); // constructed, never started

        var music = new NowPlayingService();
        var withMusic = new IslandController(engine, music) { GameCount = 14 };
        music.StartDemo();
        var silent = new IslandController(engine, new NowPlayingService()) { GameCount = 14 };
        var listening = new EngineStatus(EngineState.Listening, "Competitive", "VALORANT", "VALORANT-Win64-Shipping", Mode: EngineMode.Game);
        var waiting = new EngineStatus(EngineState.WaitingForGame, "Balanced");

        var states = new List<(string Name, IslandController C, bool Expanded, Action Setup)>
        {
            ("Music", withMusic, false, () => withMusic.Update(waiting, true, false)),
            ("Music, hovered", withMusic, true, () => withMusic.Update(waiting, true, false)),
            ("Announcement", silent, false, () => silent.Update(listening, true, false)),
            ("Listening", silent, false, () => { silent.Update(listening, true, false); Quiet(silent); }),
            ("Ducking for footsteps", silent, false, () =>
            {
                silent.Update(listening, true, false);
                Quiet(silent);
                silent.DuckOverride = 11;
            }),
            ("Clutch", silent, false, () => { silent.Update(listening, true, true); Quiet(silent); silent.DuckOverride = 24; }),
            ("Game, hovered", silent, true, () => { silent.Update(listening, true, false); Quiet(silent); silent.DuckOverride = 6; }),
        };

        var tiles = new List<(string, BitmapSource, BitmapSource)>();
        foreach (var (name, c, expanded, setup) in states)
        {
            c.DuckOverride = null;
            setup();
            tiles.Add((name, Draw(c, expanded, light: false), Draw(c, expanded, light: true)));
        }

        // Contact sheet: dark desktop on the left, light window on the right, one row per state.
        const int label = 26;
        var sheet = new DrawingVisual();
        using (var dc = sheet.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1B)), null, new Rect(0, 0, W * 2 + 10, tiles.Count * (H + label)));
            var face = new Typeface("Segoe UI");
            for (int i = 0; i < tiles.Count; i++)
            {
                double y = i * (H + label);
                dc.DrawText(new FormattedText(tiles[i].Item1, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 13, Brushes.White, 1), new Point(8, y + 5));
                dc.DrawImage(tiles[i].Item2, new Rect(0, y + label, W, H));
                dc.DrawImage(tiles[i].Item3, new Rect(W + 10, y + label, W, H));
            }
        }
        var bitmap = new RenderTargetBitmap((W * 2 + 10) * 2, tiles.Count * (H + label) * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(sheet);
        Save(bitmap, Path.Combine(folder, "island-states.png"));
    }

    private static void Quiet(IslandController c) => c.Announce("", "", "", Colors.White, -1);

    private static BitmapSource Draw(IslandController c, bool expanded, bool light)
    {
        OverlayIsland.ForceExpanded = expanded;
        var island = new OverlayIsland { Controller = c, OverlayMode = "always" };
        island.Measure(new Size(W, H));
        island.Arrange(new Rect(0, 0, W, H));
        if (c.DuckOverride is > 10 and < 12) c.PushCue(new CueEvent(0, CueCategory.Footstep, 0.9f, 0.8f)); // the ducking row shows its cue
        var frame = (IFrameAnimated)island;
        for (int i = 0; i < 150; i++) frame.OnFrame(1.0 / 60);
        FrameTicker.Cancel(frame);
        island.UpdateLayout(); // outside a window, a pending InvalidateVisual only renders on a layout pass
        OverlayIsland.ForceExpanded = false;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = light
                ? new LinearGradientBrush(Color.FromRgb(0xF4, 0xF4, 0xF2), Color.FromRgb(0xDD, 0xDD, 0xDA), 90)
                : new LinearGradientBrush(Color.FromRgb(0x3A, 0x3F, 0x4A), Color.FromRgb(0x15, 0x17, 0x1C), 90);
            dc.DrawRectangle(bg, null, new Rect(0, 0, W, H));
        }
        var bitmap = new RenderTargetBitmap(W * 2, H * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Render(island);
        bitmap.Freeze();
        c.Changed -= null;
        island.Controller = null;
        return bitmap;
    }

    private static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
