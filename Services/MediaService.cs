using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace DITAP.Services;

public sealed record MediaState(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    string AppName,
    BitmapSource? Artwork,
    Color Accent,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset PositionUpdatedAt)
{
    public static readonly MediaState Empty =
        new(false, false, "", "", "", null, Colors.White, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.Now);

    /// <summary>Система обновляет позицию редко — досчитываем сами.</summary>
    public TimeSpan EstimatedPosition
    {
        get
        {
            var pos = Position;
            if (IsPlaying) pos += DateTimeOffset.Now - PositionUpdatedAt;
            if (Duration > TimeSpan.Zero && pos > Duration) pos = Duration;
            return pos < TimeSpan.Zero ? TimeSpan.Zero : pos;
        }
    }
}

/// <summary>
/// Читает «то, что сейчас играет» через системные медиа-сессии Windows
/// (те же, что показывает плашка громкости): Spotify, Яндекс Музыка, браузеры, плееры и т.д.
/// </summary>
public sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private int _refreshVersion;

    public MediaState State { get; private set; } = MediaState.Empty;

    /// <summary>Вызывается из фонового потока — подписчик сам переходит в UI-поток.</summary>
    public event Action? Changed;

    public async Task InitAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => AttachCurrentSession();
            AttachCurrentSession();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Media init failed: {ex}");
        }
    }

    private void AttachCurrentSession()
    {
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnSessionChanged;
            _session.PlaybackInfoChanged -= OnSessionChanged;
            _session.TimelinePropertiesChanged -= OnSessionChanged;
        }

        _session = _manager?.GetCurrentSession();

        if (_session == null)
        {
            State = MediaState.Empty;
            Changed?.Invoke();
            return;
        }

        _session.MediaPropertiesChanged += OnSessionChanged;
        _session.PlaybackInfoChanged += OnSessionChanged;
        _session.TimelinePropertiesChanged += OnSessionChanged;
        _ = RefreshAsync();
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var session = _session;
        if (session == null) return;
        int version = Interlocked.Increment(ref _refreshVersion);

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            // Обложку перечитываем только если сменился трек
            BitmapSource? art = State.Artwork;
            Color accent = State.Accent;
            bool trackChanged = props?.Title != State.Title || props?.Artist != State.Artist || !State.HasSession;
            if (trackChanged)
            {
                art = await LoadThumbnailAsync(props);
                accent = art != null ? ComputeAccent(art) : Colors.White;
            }

            if (version != _refreshVersion) return; // пришло более свежее обновление

            State = new MediaState(
                HasSession: true,
                IsPlaying: playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Title: props?.Title ?? "",
                Artist: props?.Artist ?? "",
                AppName: FriendlyAppName(session.SourceAppUserModelId),
                Artwork: art,
                Accent: accent,
                Position: timeline?.Position ?? TimeSpan.Zero,
                Duration: timeline != null ? timeline.EndTime - timeline.StartTime : TimeSpan.Zero,
                PositionUpdatedAt: timeline?.LastUpdatedTime ?? DateTimeOffset.Now);

            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            // Некоторые приложения отдают ошибки при смене трека — просто ждём следующего события
            System.Diagnostics.Debug.WriteLine($"Media refresh failed: {ex.Message}");
        }
    }

    private static async Task<BitmapSource?> LoadThumbnailAsync(GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        if (props?.Thumbnail == null) return null;
        try
        {
            using var ras = await props.Thumbnail.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 160;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze(); // можно передавать между потоками
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Средний «живой» цвет обложки — им красятся полоски эквалайзера.</summary>
    private static Color ComputeAccent(BitmapSource src)
    {
        try
        {
            var bmp = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = bmp.PixelWidth, h = bmp.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            bmp.CopyPixels(px, stride, 0);

            double r = 0, g = 0, b = 0, wsum = 0;
            for (int i = 0; i < px.Length; i += 16) // каждый 4-й пиксель — достаточно
            {
                double pb = px[i], pg = px[i + 1], pr = px[i + 2];
                double max = Math.Max(pr, Math.Max(pg, pb)), min = Math.Min(pr, Math.Min(pg, pb));
                double weight = (max - min) / 255.0 + 0.05; // насыщенные пиксели важнее серых
                r += pr * weight; g += pg * weight; b += pb * weight; wsum += weight;
            }
            r /= wsum; g /= wsum; b /= wsum;

            // Поднимаем яркость, чтобы цвет читался на тёмном фоне
            double maxC = Math.Max(r, Math.Max(g, b));
            if (maxC < 200 && maxC > 0)
            {
                double k = 200 / maxC;
                r = Math.Min(255, r * k); g = Math.Min(255, g * k); b = Math.Min(255, b * k);
            }
            return Color.FromRgb((byte)r, (byte)g, (byte)b);
        }
        catch
        {
            return Colors.White;
        }
    }

    private static string FriendlyAppName(string? aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return "";
        var id = aumid.ToLowerInvariant();
        if (id.Contains("spotify")) return "Spotify";
        if (id.Contains("yandex")) return "Яндекс";
        if (id.Contains("msedge")) return "Edge";
        if (id.Contains("chrome")) return "Chrome";
        if (id.Contains("firefox") || id.Contains("308046b0af4a39cb")) return "Firefox";
        if (id.Contains("opera")) return "Opera";
        if (id.Contains("telegram")) return "Telegram";
        if (id.Contains("zunemusic")) return "Медиаплеер";
        if (id.Contains("vlc")) return "VLC";
        if (id.Contains("aimp")) return "AIMP";

        var name = aumid;
        int bang = name.LastIndexOf('!');
        if (bang >= 0) name = name[(bang + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name;
    }

    public Task PlayPauseAsync() => _session?.TryTogglePlayPauseAsync().AsTask() ?? Task.CompletedTask;
    public Task NextAsync() => _session?.TrySkipNextAsync().AsTask() ?? Task.CompletedTask;
    public Task PreviousAsync() => _session?.TrySkipPreviousAsync().AsTask() ?? Task.CompletedTask;
}
