using System;
using System.IO;
using System.Security.Cryptography;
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

    public MediaState State { get; private set; } = MediaState.Empty;

    /// <summary>Вызывается из фонового потока — подписчик сам переходит в UI-поток.</summary>
    public event Action? Changed;

    public async Task InitAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => AttachCurrentSession();
            // закрыли вкладку/плеер — CurrentSessionChanged приходит не всегда, а SessionsChanged — да
            _manager.SessionsChanged += (_, _) => AttachCurrentSession();
            AttachCurrentSession();

            // страховка: раз в 2 с сверяемся с системой (некоторые браузеры не шлют ни одного события)
            _watchdog = new Timer(_ => Watchdog(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Media init failed: {ex}");
        }
    }

    private Timer? _watchdog;
    private readonly object _attachLock = new();

    private void Watchdog()
    {
        try
        {
            var mgr = _manager;
            if (mgr == null) return;

            var current = mgr.GetCurrentSession();
            bool anySession = mgr.GetSessions().Count > 0;

            if (current == null || !anySession)
            {
                if (State.HasSession) AttachCurrentSession(); // сессии больше нет — очистить островок
                return;
            }

            if (_session == null || current.SourceAppUserModelId != _session.SourceAppUserModelId)
                AttachCurrentSession();          // текущим стало другое приложение
            else
                _ = RefreshAsync(reloadArt: false); // перечитать статус (вдруг уже закрыто/остановлено)
        }
        catch
        {
            // сессия умерла вместе с приложением/вкладкой
            if (State.HasSession) SetEmpty();
        }
    }

    private void SetEmpty()
    {
        State = MediaState.Empty;
        _artHash = "";
        Changed?.Invoke();
    }

    private void AttachCurrentSession()
    {
        lock (_attachLock) AttachCurrentSessionCore();
    }

    private void AttachCurrentSessionCore()
    {
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
            _session.TimelinePropertiesChanged -= OnPlaybackChanged;
        }

        try { _session = _manager?.GetCurrentSession(); }
        catch { _session = null; }
        _artHash = "";

        if (_session == null)
        {
            SetEmpty();
            return;
        }

        _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        _session.PlaybackInfoChanged += OnPlaybackChanged;
        _session.TimelinePropertiesChanged += OnPlaybackChanged;
        RefreshWithArtRetries();
    }

    // Название/исполнитель/обложка поменялись — перечитываем и картинку
    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, object args) => RefreshWithArtRetries();

    // Пауза/позиция — обложку не трогаем
    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, object args) => _ = RefreshAsync(reloadArt: false);

    /// <summary>
    /// Браузеры и многие плееры сначала присылают новое название, а обложку подгружают позже
    /// и не всегда сообщают об этом отдельным событием. Поэтому после смены свойств
    /// перечитываем картинку сразу и ещё дважды с задержкой.
    /// </summary>
    private void RefreshWithArtRetries()
    {
        int gen = Interlocked.Increment(ref _artGeneration);
        _ = RefreshAsync(reloadArt: true);
        _ = Task.Run(async () =>
        {
            foreach (int delay in new[] { 1200, 3500 })
            {
                await Task.Delay(delay);
                if (gen != _artGeneration) return; // уже пришло новое событие — оно само всё перечитает
                await RefreshAsync(reloadArt: true);
            }
        });
    }

    private int _artGeneration;
    private string _artHash = "";
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private async Task RefreshAsync(bool reloadArt)
    {
        var session = _session;
        if (session == null) return;

        await _refreshLock.WaitAsync(); // обновления по очереди — без гонок между событиями
        try
        {
            if (session != _session) return;

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            // закрытая/остановленная сессия = ничего не играет
            var status = playback?.PlaybackStatus;
            if (status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
                       or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped
                || (status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    && string.IsNullOrWhiteSpace(props?.Title) && string.IsNullOrWhiteSpace(props?.Artist)))
            {
                if (State.HasSession) SetEmpty();
                return;
            }

            string title = props?.Title ?? "";
            string artist = props?.Artist ?? "";
            bool trackChanged = title != State.Title || artist != State.Artist || !State.HasSession;

            BitmapSource? art = State.Artwork;
            Color accent = State.Accent;

            if (reloadArt || trackChanged)
            {
                var (bmp, hash) = await LoadThumbnailAsync(props);
                if (bmp != null)
                {
                    if (hash != _artHash) // та же картинка — не пересоздаём (без мерцания)
                    {
                        _artHash = hash;
                        art = bmp;
                        accent = ComputeAccent(bmp);
                    }
                }
                else if (trackChanged)
                {
                    // у нового трека пока нет обложки — показываем заглушку, а не старую картинку
                    _artHash = "";
                    art = null;
                    accent = Colors.White;
                }
            }

            var next = new MediaState(
                HasSession: true,
                IsPlaying: playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Title: title,
                Artist: artist,
                AppName: FriendlyAppName(session.SourceAppUserModelId),
                Artwork: art,
                Accent: accent,
                Position: timeline?.Position ?? TimeSpan.Zero,
                Duration: timeline != null ? timeline.EndTime - timeline.StartTime : TimeSpan.Zero,
                PositionUpdatedAt: timeline?.LastUpdatedTime ?? DateTimeOffset.Now);

            if (next == State) return; // ничего не изменилось (частый случай при проверке раз в 2 с)
            State = next;
            Changed?.Invoke();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // объект сессии уже уничтожен (вкладку/плеер закрыли)
            if (State.HasSession) SetEmpty();
        }
        catch (Exception ex)
        {
            // Некоторые приложения отдают ошибки при смене трека — подождём следующего события/повтора
            System.Diagnostics.Debug.WriteLine($"Media refresh failed: {ex.Message}");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static async Task<(BitmapSource? Bitmap, string Hash)> LoadThumbnailAsync(GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        if (props?.Thumbnail == null) return (null, "");
        try
        {
            using var ras = await props.Thumbnail.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            if (ms.Length == 0) return (null, "");

            string hash = Convert.ToHexString(SHA1.HashData(ms.ToArray()));
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 160;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze(); // можно передавать между потоками
            return (bmp, hash);
        }
        catch
        {
            return (null, "");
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
