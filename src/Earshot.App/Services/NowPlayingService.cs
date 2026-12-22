using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Earshot.App.Services;

/// <summary>
/// What's playing (title, artist, artwork, position, source app) from the Windows media controls
/// that Spotify, browsers and most players publish. Ebb only ever sends play/pause/skip when
/// the user presses those buttons on the island; it never touches playback on its own.
/// </summary>
public enum RepeatMode { Off, List, Track }

public sealed class NowPlayingService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private Func<IReadOnlyCollection<string>> _preferredApps = () => Array.Empty<string>();
    private int _refreshVersion;
    private bool _disposed;

    // Timeline as last reported, extrapolated while playing.
    private TimeSpan _position, _duration;
    private DateTime _positionAt;

    public string? Title { get; private set; }
    public string? Artist { get; private set; }
    public ImageSource? Artwork { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool HasTrack => !string.IsNullOrWhiteSpace(Title);

    /// <summary>A vivid colour taken from the artwork, for bars and glows. Neutral grey without art.</summary>
    public Color Tint { get; private set; } = DefaultTint;
    public static readonly Color DefaultTint = Color.FromRgb(0xE4, 0xE4, 0xE7);

    /// <summary>The app the track plays in, e.g. "Spotify", and its icon once found.</summary>
    public string SourceName { get; private set; } = "";
    public string SourceProcessName { get; private set; } = "";
    public ImageSource? SourceIcon { get; private set; }

    public bool CanSkip { get; private set; }
    public TimeSpan Duration { get { CatchUpTimeline(); return _duration; } }

    // Players report the timeline often; read it only when something actually shows it.
    private volatile bool _timelineDirty;
    private void CatchUpTimeline()
    {
        if (!_timelineDirty || _demo) return;
        _timelineDirty = false;
        ReadTimeline();
    }

    /// <summary>Playback position now, moving on between the player's own updates.</summary>
    public TimeSpan Position
    {
        get
        {
            CatchUpTimeline();
            var p = _position;
            if (_demo) p += TimeSpan.FromSeconds(Motion.FrameTicker.Now - _demoAt); // the recorder's stepped clock
            else if (IsPlaying && _positionAt != default) p += DateTime.UtcNow - _positionAt;
            if (_duration > TimeSpan.Zero && p > _duration) p = _duration;
            return p < TimeSpan.Zero ? TimeSpan.Zero : p;
        }
    }

    /// <summary>Raised on the UI thread when the track, playback state or source changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts listening. <paramref name="preferredApps"/> returns the enabled music app names.</summary>
    public async void Start(Func<IReadOnlyCollection<string>> preferredApps)
    {
        _preferredApps = preferredApps;
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed) return;
            _manager.SessionsChanged += (_, _) => OnUi(PickSession);
            _manager.CurrentSessionChanged += (_, _) => OnUi(PickSession);
            PickSession();
        }
        catch (Exception)
        {
            // Media controls unavailable (older Windows, policy): the island simply shows no track.
        }
    }

    public Task TogglePlayPauseAsync() => Send(s => s.TryTogglePlayPauseAsync().AsTask());
    public Task NextAsync() => Send(s => s.TrySkipNextAsync().AsTask());
    public Task PreviousAsync() => Send(s => s.TrySkipPreviousAsync().AsTask());

    /// <summary>The player supports shuffle / repeat / seeking (many do not; the controls hide then).</summary>
    public bool CanShuffle { get; private set; }
    public bool CanRepeat { get; private set; }
    public bool CanSeek { get; private set; }
    public bool Shuffle { get; private set; }
    public RepeatMode Repeat { get; private set; }

    public Task ToggleShuffleAsync()
    {
        if (_demo) { Shuffle = !Shuffle; Changed?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
        bool next = !Shuffle;
        return Send(s => s.TryChangeShuffleActiveAsync(next).AsTask());
    }

    /// <summary>Off → whole list → this track → off.</summary>
    public Task CycleRepeatAsync()
    {
        var next = Repeat switch { RepeatMode.Off => RepeatMode.List, RepeatMode.List => RepeatMode.Track, _ => RepeatMode.Off };
        if (_demo) { Repeat = next; Changed?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
        var mode = next switch
        {
            RepeatMode.List => Windows.Media.MediaPlaybackAutoRepeatMode.List,
            RepeatMode.Track => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
            _ => Windows.Media.MediaPlaybackAutoRepeatMode.None,
        };
        return Send(s => s.TryChangeAutoRepeatModeAsync(mode).AsTask());
    }

    /// <summary>Jumps to <paramref name="fraction"/> (0..1) of the track.</summary>
    public Task SeekAsync(double fraction)
    {
        if (Duration <= TimeSpan.Zero) return Task.CompletedTask;
        var target = TimeSpan.FromTicks((long)(_duration.Ticks * Math.Clamp(fraction, 0, 1)));
        // Move the bar at once; the player confirms through its timeline event.
        _position = target;
        _positionAt = DateTime.UtcNow;
        Changed?.Invoke(this, EventArgs.Empty);
        if (_demo) return Task.CompletedTask;
        return Send(s =>
        {
            var start = s.GetTimelineProperties()?.StartTime ?? TimeSpan.Zero;
            return s.TryChangePlaybackPositionAsync((start + target).Ticks).AsTask();
        });
    }

    private bool _demo;

    /// <summary>
    /// Test hook (--demo-music): shows a made-up track with generated artwork instead of the real
    /// media sessions, so the island can be checked without playing anything. Controls do nothing.
    /// </summary>
    public void StartDemo()
    {
        _demo = true;
        _refreshVersion++; // anything still loading from the real player is dropped
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0xFF, 0x8A, 0x3D), Color.FromRgb(0xE2, 0x3B, 0x5C), 90), null, new Rect(0, 0, 160, 160));
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xD8, 0x8A)), null, new Point(80, 92), 38, 38);
            var hills = new StreamGeometry();
            using (var g = hills.Open())
            {
                g.BeginFigure(new Point(0, 160), true, true);
                g.LineTo(new Point(0, 118), true, false);
                g.LineTo(new Point(48, 96), true, false);
                g.LineTo(new Point(92, 124), true, false);
                g.LineTo(new Point(126, 102), true, false);
                g.LineTo(new Point(160, 120), true, false);
                g.LineTo(new Point(160, 160), true, false);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x2A, 0x1B, 0x3D)), null, hills);
        }
        var art = new RenderTargetBitmap(160, 160, 96, 96, PixelFormats.Pbgra32);
        art.Render(visual);
        art.Freeze();
        Title = "Midnight Drive";
        Artist = "Neon Harbor";
        Artwork = art;
        Tint = Vivid(art);
        IsPlaying = true;
        CanSkip = CanShuffle = CanRepeat = CanSeek = true;
        Repeat = RepeatMode.List;
        SourceName = "Spotify";
        SourceIcon = Icons.BrandIcons.Tile(new[] { "spotify" });
        _duration = TimeSpan.FromSeconds(215);
        _position = TimeSpan.FromSeconds(85);
        // Test hook for the demo video: EBB_DEMO_TRACK="title|artist|cover.png|seconds|position".
        if (Environment.GetEnvironmentVariable("EBB_DEMO_TRACK")?.Split('|') is [var title, var artist, var cover, var length, var at])
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;
            image.UriSource = new Uri(Path.GetFullPath(cover));
            image.EndInit();
            image.Freeze();
            Title = title;
            Artist = artist;
            Artwork = image;
            Tint = Vivid(image);
            _duration = TimeSpan.FromSeconds(double.Parse(length, System.Globalization.CultureInfo.InvariantCulture));
            _position = TimeSpan.FromSeconds(double.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
        }
        _positionAt = DateTime.UtcNow;
        _demoAt = Motion.FrameTicker.Now;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private double _demoAt;

    private async Task Send(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action)
    {
        if (_demo) return;
        if (_session is not { } s) return;
        try { await action(s); }
        catch (Exception) { }
    }

    private void PickSession()
    {
        if (_manager is null || _disposed || _demo) return;
        GlobalSystemMediaTransportControlsSession? best = null;
        try
        {
            var preferred = _preferredApps();
            var sessions = _manager.GetSessions();
            bool Matches(GlobalSystemMediaTransportControlsSession s) =>
                preferred.Any(p => s.SourceAppUserModelId.Contains(p.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)
                                   || s.SourceAppUserModelId.Contains(p, StringComparison.OrdinalIgnoreCase));
            bool Playing(GlobalSystemMediaTransportControlsSession s) =>
                s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            best = sessions.FirstOrDefault(s => Matches(s) && Playing(s))
                   ?? sessions.FirstOrDefault(Playing)
                   ?? sessions.FirstOrDefault(Matches)
                   ?? _manager.GetCurrentSession();
        }
        catch (Exception) { }

        bool sourceChanged = !ReferenceEquals(best, _session);
        if (sourceChanged)
        {
            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnMediaChanged;
                _session.PlaybackInfoChanged -= OnPlaybackChanged;
                _session.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            _session = best;
            if (_session is not null)
            {
                _session.MediaPropertiesChanged += OnMediaChanged;
                _session.PlaybackInfoChanged += OnPlaybackChanged;
                _session.TimelinePropertiesChanged += OnTimelineChanged;
                ResolveSource(_session.SourceAppUserModelId);
            }
            ReadTimeline();
        }
        Refresh();
        if (sourceChanged) Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => OnUi(Refresh);
    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => OnUi(() => { ReadTimeline(); Refresh(); });
    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e) => _timelineDirty = true;

    private void ReadTimeline()
    {
        try
        {
            var t = _session?.GetTimelineProperties();
            if (t is null) { _position = _duration = TimeSpan.Zero; _positionAt = default; return; }
            _duration = t.EndTime - t.StartTime;
            _position = t.Position - t.StartTime;
            // LastUpdatedTime says when Position was true; players that never set it report year 1.
            var stamp = t.LastUpdatedTime.UtcDateTime;
            _positionAt = stamp.Year > 2000 && stamp <= DateTime.UtcNow ? stamp : DateTime.UtcNow;
        }
        catch (Exception) { }
    }

    private async void Refresh()
    {
        int version = ++_refreshVersion;
        if (_demo) return;
        var session = _session;
        if (session is null)
        {
            Set(null, null, null, false);
            return;
        }

        try
        {
            var info = session.GetPlaybackInfo();
            bool playing = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            CanSkip = info?.Controls?.IsNextEnabled ?? false;
            CanShuffle = info?.Controls?.IsShuffleEnabled ?? false;
            CanRepeat = info?.Controls?.IsRepeatEnabled ?? false;
            CanSeek = info?.Controls?.IsPlaybackPositionEnabled ?? false;
            Shuffle = info?.IsShuffleActive ?? false;
            Repeat = info?.AutoRepeatMode switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.List => RepeatMode.List,
                Windows.Media.MediaPlaybackAutoRepeatMode.Track => RepeatMode.Track,
                _ => RepeatMode.Off,
            };
            var props = await session.TryGetMediaPropertiesAsync();
            if (version != _refreshVersion || _disposed || _demo) return;

            string? title = props?.Title;
            string? artist = string.IsNullOrWhiteSpace(props?.Artist) ? props?.AlbumArtist : props?.Artist;
            ImageSource? art = Artwork;
            if (title != Title || artist != Artist)
            {
                art = await LoadArtworkAsync(props?.Thumbnail);
                if (version != _refreshVersion || _disposed || _demo) return;
                Tint = art is BitmapSource b ? Vivid(b) : DefaultTint;
            }
            Set(title, artist, art, playing);
        }
        catch (Exception)
        {
            // Sessions can vanish mid-call when an app closes.
        }
    }

    // ---------------------------------------------------------------- source app

    private void ResolveSource(string aumid)
    {
        // "Spotify.exe", "chrome", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic"
        string exe = aumid;
        int bang = exe.LastIndexOf('!');
        if (bang >= 0) exe = exe[(bang + 1)..];
        exe = Path.GetFileNameWithoutExtension(exe.Split('\\').Last());
        if (exe.Contains('.')) exe = exe.Split('.').Last();

        SourceName = Friendly(aumid, exe);
        SourceProcessName = exe;
        SourceIcon = Icons.BrandIcons.Tile(BrandKeys(aumid, exe));
        // A Store app's own logo is the fallback only: the shell lookup costs ~8 MB private, ~34 MB working set.
        var real = AppIconService.Request(new[] { exe }, icon =>
        {
            SourceIcon = icon;
            Changed?.Invoke(this, EventArgs.Empty);
        }, bang >= 0 ? () => _ = LoadPackageLogoAsync(aumid) : null);
        if (real is not null) SourceIcon = real;
    }

    private async Task LoadPackageLogoAsync(string aumid)
    {
        try
        {
            var (name, logo) = await Task.Run(() => StoreApp.Read(aumid));
            if (_disposed) return;
            if (!string.IsNullOrWhiteSpace(name)) SourceName = name;
            if (logo is not null) SourceIcon = logo;
            if (name is not null || logo is not null) Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception) { }
    }

    private static string Friendly(string aumid, string exe)
    {
        string a = aumid.ToLowerInvariant();
        if (a.Contains("spotify")) return "Spotify";
        if (a.Contains("zunemusic")) return "Media Player";
        if (a.Contains("applemusic") || a.Contains("itunes")) return "Apple Music";
        if (a.Contains("chrome")) return "Chrome";
        if (a.Contains("msedge")) return "Edge";
        if (a.Contains("firefox")) return "Firefox";
        if (a.Contains("brave")) return "Brave";
        if (a.Contains("opera")) return "Opera";
        if (a.Contains("tidal")) return "TIDAL";
        if (a.Contains("deezer")) return "Deezer";
        if (a.Contains("discord")) return "Discord";
        if (a.Contains("vlc")) return "VLC";
        return exe.Length > 0 ? char.ToUpperInvariant(exe[0]) + exe[1..] : "Media";
    }

    private static IEnumerable<string> BrandKeys(string aumid, string exe)
    {
        yield return exe;
        string a = aumid.ToLowerInvariant();
        foreach (var k in new[] { "spotify", "applemusic", "tidal", "deezer", "chrome", "msedge", "firefox", "brave", "opera", "discord", "vlc", "soundcloud" })
            if (a.Contains(k)) yield return k;
    }

    // ---------------------------------------------------------------- artwork

    private static async Task<ImageSource?> LoadArtworkAsync(IRandomAccessStreamReference? reference, int decode = 160)
    {
        if (reference is null) return null;
        try
        {
            using var stream = await reference.OpenReadAsync();
            var buffer = new MemoryStream(StoreApp.ReadAll(stream));
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decode; // shown at 24-64 px
            image.StreamSource = buffer;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The artwork's most characteristic vivid colour, brightened enough to read on black.</summary>
    internal static Color Vivid(BitmapSource art)
    {
        try
        {
            var small = new FormatConvertedBitmap(new TransformedBitmap(art, new ScaleTransform(24.0 / art.PixelWidth, 24.0 / art.PixelHeight)), PixelFormats.Bgra32, null, 0);
            int w = small.PixelWidth, h = small.PixelHeight;
            var px = new byte[w * h * 4];
            small.CopyPixels(px, w * 4, 0);

            // Weight hue buckets by saturation x brightness so a small vivid area beats a large grey one.
            var weight = new double[24];
            var r = new double[24]; var g = new double[24]; var b = new double[24];
            for (int i = 0; i < px.Length; i += 4)
            {
                double B = px[i] / 255.0, G = px[i + 1] / 255.0, R = px[i + 2] / 255.0;
                double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B));
                double sat = max <= 0 ? 0 : (max - min) / max;
                if (max < 0.18 || sat < 0.22) continue;
                double hue = Hue(R, G, B, max, min);
                int bucket = (int)(hue / 15) % 24;
                double wgt = sat * sat * max;
                weight[bucket] += wgt; r[bucket] += R * wgt; g[bucket] += G * wgt; b[bucket] += B * wgt;
            }
            int best = 0;
            for (int i = 1; i < 24; i++) if (weight[i] > weight[best]) best = i;
            if (weight[best] < 0.6) return DefaultTint;

            double rr = r[best] / weight[best], gg = g[best] / weight[best], bb = b[best] / weight[best];
            // Lift to a readable brightness on black without washing it out.
            double peak = Math.Max(rr, Math.Max(gg, bb));
            double lift = peak < 0.85 ? 0.85 / peak : 1;
            return Color.FromRgb(To(rr * lift), To(gg * lift), To(bb * lift));
        }
        catch (Exception)
        {
            return DefaultTint;
        }

        static byte To(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
        static double Hue(double R, double G, double B, double max, double min)
        {
            double d = max - min;
            if (d <= 0) return 0;
            double h = max == R ? (G - B) / d % 6 : max == G ? (B - R) / d + 2 : (R - G) / d + 4;
            h *= 60;
            return h < 0 ? h + 360 : h;
        }
    }

    private void Set(string? title, string? artist, ImageSource? art, bool playing)
    {
        if (title == Title && artist == Artist && ReferenceEquals(art, Artwork) && playing == IsPlaying) return;
        Title = title;
        Artist = artist;
        Artwork = art;
        IsPlaying = playing;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void OnUi(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);

    public void Dispose()
    {
        _disposed = true;
        if (_session is not null)
        {
            _session.MediaPropertiesChanged -= OnMediaChanged;
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
        }
    }
}
