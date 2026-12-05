using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace DITAP.Services;

public sealed record NotificationItem(string AppName, string Title, string Body);

/// <summary>
/// Перехват системных уведомлений Windows через UserNotificationListener.
///
/// ВАЖНО: Windows отдаёт чужие уведомления только приложениям с «идентичностью пакета»
/// (MSIX или sparse package) и capability userNotificationListener. При обычном запуске
/// exe доступ будет запрещён — островок продолжит работать, а уведомления можно
/// показывать вручную через IslandWindow.ShowNotification(). Как упаковать — в README.
/// </summary>
public sealed class NotificationService
{
    private readonly HashSet<uint> _seen = new();
    private UserNotificationListener? _listener;
    private Timer? _poll;
    private int _polling;

    public string Status { get; private set; } = "Ещё не инициализировано";
    public event Action<NotificationItem>? Received;

    public async Task InitAsync()
    {
        try
        {
            if (!ApiInformation.IsTypePresent("Windows.UI.Notifications.Management.UserNotificationListener"))
            {
                Status = "Эта версия Windows не поддерживает чтение уведомлений.";
                return;
            }

            _listener = UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                Status = $"Доступ к уведомлениям: {access}. Включите «Доступ к уведомлениям» в параметрах конфиденциальности Windows.";
                return;
            }

            // Старые уведомления не показываем — запоминаем их как «уже виденные»
            foreach (var n in await _listener.GetNotificationsAsync(NotificationKinds.Toast))
                _seen.Add(n.Id);

            // Событие NotificationChanged не работает у desktop-приложений, поэтому опрашиваем
            _poll = new Timer(_ => _ = PollAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
            Status = "Уведомления подключены ✔";
        }
        catch (Exception ex)
        {
            Status = "Чтение уведомлений недоступно: приложению нужна идентичность пакета (MSIX / sparse package).\n\n" +
                     $"Техническая причина: {ex.Message}";
        }
    }

    private async Task PollAsync()
    {
        if (_listener == null || Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var list = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var current = new HashSet<uint>(list.Select(n => n.Id));

            foreach (var n in list)
            {
                if (!_seen.Add(n.Id)) continue;
                var item = Parse(n);
                if (item != null) Received?.Invoke(item);
            }

            _seen.IntersectWith(current); // забываем закрытые
        }
        catch { /* пропускаем тик */ }
        finally { Interlocked.Exchange(ref _polling, 0); }
    }

    private static NotificationItem? Parse(UserNotification n)
    {
        string app = "";
        try { app = n.AppInfo.DisplayInfo.DisplayName; } catch { }

        var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
        var texts = binding?.GetTextElements().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        if (texts == null || texts.Count == 0) return null;

        return new NotificationItem(app, texts[0], string.Join(" · ", texts.Skip(1)));
    }

    public void Stop() => _poll?.Dispose();
}
