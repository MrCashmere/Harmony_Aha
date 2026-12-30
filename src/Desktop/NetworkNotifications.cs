using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace CommShare.Desktop;

internal enum SharingTrigger { Manual, Automatic, Offline, Retry }

[Flags]
internal enum NetworkNotice { None = 0, Connected = 1, Fallback = 2, CheckPhoneWifi = 4 }

// A route request isn't a switch. Announce only a confirmed phone exit, once
// per outage, even if the engine reports an intermediate mixed/unknown route.
internal sealed class NetworkNoticeTracker
{
    private bool announced, expectingWifi, pendingConnection, phoneWifiAnnounced;

    internal void Begin(SharingTrigger trigger)
    {
        pendingConnection = trigger != SharingTrigger.Manual;
        if (trigger == SharingTrigger.Manual) phoneWifiAnnounced = false;
        if (trigger != SharingTrigger.Retry) expectingWifi = trigger == SharingTrigger.Offline;
        if (trigger is SharingTrigger.Automatic or SharingTrigger.Manual) announced = false;
    }

    internal NetworkNotice Ready(string? network, string preference, string? reason)
    {
        phoneWifiAnnounced = false;
        var notice = pendingConnection ? NetworkNotice.Connected : NetworkNotice.None;
        pendingConnection = false;
        return Switched(network, preference, reason) ? notice | NetworkNotice.Fallback : notice;
    }

    internal bool ShouldNotifyPhoneWifi()
    {
        // A failed direct join can schedule two more automatic attempts.
        if (phoneWifiAnnounced) return false;
        phoneWifiAnnounced = true;
        return true;
    }

    private bool Switched(string? network, string preference, string? reason)
    {
        if (preference != "auto")
        {
            expectingWifi = network == "wifi";
            return false;
        }
        if (network == "wifi")
        {
            expectingWifi = true;
            if (reason == "wifi-online") announced = false;
            return false;
        }
        if (announced || network != "phone" ||
            !(reason == "wifi-limited" || (reason == "no-default" && expectingWifi))) return false;
        announced = true;
        return true;
    }
}

internal static class NetworkNotifications
{
    internal const string AppId = "CommShare.Desktop";
    internal const string Connected = "通信共享已连接，电脑将获得移动网络上网能力";
    internal const string Fallback = "当前 Wi-Fi 不可用，已自动切换到手机通信共享";
    internal const string PhoneWifiHint = "请检查手机 Wi-Fi 是否已开启";
    private static ToastNotifier? notifier;
    private static Color registeredInk;

    internal static Color NotificationInk => SystemInformation.HighContrast ? SystemColors.WindowText :
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 1) is 0 ? Color.White : Color.FromArgb(25, 25, 25);

    internal static void Show(NetworkNotice notice, NotifyIcon tray, Action open, string directory)
    {
        try
        {
            var ink = NotificationInk;
            if (notifier == null || registeredInk != ink)
            {
                notifier = CreateNotifier(AppId, directory, ink);
                registeredInk = ink;
            }
            // Windows applies the user's notification settings on Show. The
            // first Setting read for a new portable app can return E_NOTFOUND.
            var toast = CreateToast(notice);
            toast.Activated += (_, _) => open();
            notifier.Show(toast);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
            InvalidOperationException or System.Security.SecurityException or ExternalException or ArgumentException)
        {
            // A portable installation can run without permission to register
            // its own notification source. Keep the existing native tray path.
            tray.ShowBalloonTip(5000, "通信共享", string.Join(Environment.NewLine, Lines(notice)), ToolTipIcon.None);
        }
    }

    internal static Bitmap NotificationIcon(Color ink)
    {
        using var glyph = SignalArtwork.LoadGlyph("communicationsharing.png");
        var icon = new Bitmap(glyph, 64, 64);
        // Resample alpha first so filtering cannot brighten a dark symbol.
        for (int y = 0; y < icon.Height; y++)
        for (int x = 0; x < icon.Width; x++)
            icon.SetPixel(x, y, Color.FromArgb(icon.GetPixel(x, y).A, ink));
        return icon;
    }

    internal static ToastNotifier CreateNotifier(string appId, string directory, Color ink)
    {
        Directory.CreateDirectory(directory);
        // Windows caches the notification source by URI, including the old blue tile.
        string image = Path.Combine(directory, $"notification-{ink.ToArgb():X8}.png");
        using (var pixels = NotificationIcon(ink))
            pixels.Save(image, System.Drawing.Imaging.ImageFormat.Png);
        using var registration = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + appId);
        registration.SetValue("DisplayName", "通信共享");
        registration.SetValue("IconUri", image);
        return ToastNotificationManager.CreateToastNotifier(appId);
    }

    private static IEnumerable<string> Lines(NetworkNotice notice)
    {
        if (notice.HasFlag(NetworkNotice.Connected)) yield return Connected;
        if (notice.HasFlag(NetworkNotice.Fallback)) yield return Fallback;
        if (notice.HasFlag(NetworkNotice.CheckPhoneWifi)) yield return "连接失败，" + PhoneWifiHint;
    }

    internal static ToastNotification CreateToast(NetworkNotice notice)
    {
        var xml = new XmlDocument();
        var text = string.Concat(Lines(notice).Select(line => $"<text>{line}</text>"));
        xml.LoadXml($"<toast><visual><binding template=\"ToastGeneric\">{text}</binding></visual></toast>");
        return new ToastNotification(xml)
        {
            Tag = notice.HasFlag(NetworkNotice.CheckPhoneWifi) ? "phone-wifi" :
                notice.HasFlag(NetworkNotice.Fallback) ? "wifi-fallback" : "connected",
            Group = "network", ExpirationTime = DateTimeOffset.Now.AddMinutes(15)
        };
    }
}
