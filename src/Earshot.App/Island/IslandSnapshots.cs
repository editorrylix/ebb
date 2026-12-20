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
        // Dragged off the notch: a floating capsule, and docked above the taskbar opening upward.
        withMusic.DuckOverride = null;
        withMusic.Update(waiting, true, false);
        tiles.Add(("Floating", Draw(withMusic, false, false, IslandDock.None), Draw(withMusic, true, true, IslandDock.None)));
        tiles.Add(("Docked at the bottom", Draw(withMusic, false, false, IslandDock.Bottom), Draw(withMusic, true, true, IslandDock.Bottom)));
        tiles.Add(("Docked left, and right expanded", Draw(withMusic, false, false, IslandDock.Left), Draw(withMusic, true, true, IslandDock.Right)));
        silent.DuckOverride = 11;
        silent.Update(listening, true, false);
        Quiet(silent);
        tiles.Add(("Ducking, docked right", Draw(silent, false, false, IslandDock.Right), Draw(silent, false, true, IslandDock.Left)));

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
        SaveLiquid(Path.Combine(folder, "liquid.png"));
    }

    /// <summary>The morph's outline mid-flight, and the dashboard rim at rest and swelling.</summary>
    private static void SaveLiquid(string path)
    {
        const int w = 1240, h = 760;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x34)), null, new Rect(0, 0, w, h));
            var black = Brushes.Black;
            // Morph frames: pill -> window, rippling hardest mid-flight.
            var from = new Rect(0, 0, 190, 38);
            var to = new Rect(0, 0, 360, 240);
            double[] travel = { 0.15, 0.4, 0.65, 0.95 };
            for (int i = 0; i < travel.Length; i++)
            {
                double t = travel[i];
                double rw = from.Width + (to.Width - from.Width) * Math.Min(1, t * 1.1);
                double rh = from.Height + (to.Height - from.Height) * t;
                var r = new Rect(20 + i * 300, 20, Math.Min(rw, 280), rh);
                double radius = 19 + (8 - 19) * Math.Clamp(t * 1.15, 0, 1);
                double amp = 2.8 * Math.Pow(Math.Sin(Math.PI * t), 1.3) * Math.Min(1, Math.Min(r.Width, r.Height) / 60);
                dc.DrawGeometry(black, null, Liquid.Outline(r, radius, amp, 1.7));
            }
            // Rim: at rest (left) and swelled with music in a warm tint (right), on dark and light windows.
            var tint = Color.FromRgb(0xF2, 0x8C, 0x48);
            var dark = new Rect(20, 300, 580, 420);
            var lightRect = new Rect(640, 300, 580, 420);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x09, 0x09, 0x0B)), null, dark, 8, 8);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xF7, 0xF7, 0xF5)), null, lightRect, 8, 8);
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x30, 0x3B, 0x82, 0xF6)), null, Liquid.Rim(dark, 8, 1.0, 0, 0));
            foreach (var frame in new[] { lightRect })
            {
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x24, tint.R, tint.G, tint.B)), null, Liquid.Rim(frame, 8, 8.5, 2.7, -1.1));
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x58, tint.R, tint.G, tint.B)), null, Liquid.Rim(frame, 8, 4.7, 2.2, 1.4));
            }
        }
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        Save(bitmap, path);
    }

    private static void Quiet(IslandController c) => c.Announce("", "", "", Colors.White, -1);

    private static BitmapSource Draw(IslandController c, bool expanded, bool light, IslandDock dock = IslandDock.Top, bool up = false)
    {
        OverlayIsland.ForceExpanded = expanded;
        var island = new OverlayIsland { Controller = c, OverlayMode = "always", Dock = dock, GrowUp = up };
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
