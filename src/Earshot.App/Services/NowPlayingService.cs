using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Earshot.App.Services;

/// <summary>
/// Reads what's playing (title, artist, artwork) from the Windows media controls that Spotify and
/// most players publish. Read-only: Earshot never starts, stops or skips anything.
/// </summary>
public sealed class NowPlayingService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private Func<IReadOnlyCollection<string>> _preferredApps = () => Array.Empty<string>();
    private int _refreshVersion;
    private bool _disposed;

    public string? Title { get; private set; }
    public string? Artist { get; private set; }
    public ImageSource? Artwork { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool HasTrack => !string.IsNullOrWhiteSpace(Title);

    /// <summary>Raised on the UI thread when the track or playback state changes.</summary>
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

    private void PickSession()
    {
        if (_manager is null || _disposed) return;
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
                   ?? sessions.FirstOrDefault(Matches)
                   ?? sessions.FirstOrDefault(Playing)
                   ?? _manager.GetCurrentSession();
        }
        catch (Exception) { }

        if (!ReferenceEquals(best, _session))
        {
            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnMediaChanged;
                _session.PlaybackInfoChanged -= OnPlaybackChanged;
            }
            _session = best;
            if (_session is not null)
            {
                _session.MediaPropertiesChanged += OnMediaChanged;
                _session.PlaybackInfoChanged += OnPlaybackChanged;
            }
        }
        Refresh();
    }

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => OnUi(Refresh);
    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => OnUi(Refresh);

    private async void Refresh()
    {
        int version = ++_refreshVersion;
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
            var props = await session.TryGetMediaPropertiesAsync();
            if (version != _refreshVersion || _disposed) return;

            string? title = props?.Title;
            string? artist = string.IsNullOrWhiteSpace(props?.Artist) ? props?.AlbumArtist : props?.Artist;
            ImageSource? art = Artwork;
            if (title != Title || artist != Artist) art = await LoadArtworkAsync(props?.Thumbnail);
            if (version != _refreshVersion || _disposed) return;
            Set(title, artist, art, playing);
        }
        catch (Exception)
        {
            // Sessions can vanish mid-call when an app closes.
        }
    }

    private static async Task<ImageSource?> LoadArtworkAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null) return null;
        try
        {
            using var stream = await reference.OpenReadAsync();
            using var source = stream.AsStreamForRead();
            var buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            buffer.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 128; // small: it's shown at 40-56 px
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
        }
    }
}
