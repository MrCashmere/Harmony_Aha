using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;

namespace CommShare.Receiver;

[Service(Name = "dev.commshare.receiver.SharingService", Permission = "android.permission.BIND_VPN_SERVICE",
    Exported = true, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
[IntentFilter(["android.net.VpnService"])]
[MetaData("android.net.VpnService.SUPPORTS_ALWAYS_ON", Value = "false")]
public sealed class SharingService : VpnService
{
    private const string Channel = "sharing";
    private const string End = "dev.commshare.receiver.END";
    private Session? active;
    private string? lastStage;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == End)
        {
            active?.Stop();
            if (active == null) StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        var job = Session.Current;
        if (job == null)
        {
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        if (!job.Begin()) return StartCommandResult.NotSticky;
        active = job;
        try
        {
            using var channel = new NotificationChannel(Channel, "共享连接", NotificationImportance.Low);
            Manager.CreateNotificationChannel(channel);
            StartForeground(104, NotificationFor("starting"), ForegroundService.TypeConnectedDevice);
            Session.Changed += Update;
            _ = ExecuteAsync(job);
        }
        catch (Exception)
        {
            active = null;
            job.Finish(new("service", Error:true));
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    private async Task ExecuteAsync(Session job)
    {
        Snapshot result;
        try { result = await Task.Run(() => job.RunAsync(this)); }
        catch (Exception) { result = new("service", Error:true); }
        Session.Changed -= Update;
        active = null;
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
        job.Finish(result);
    }

    private NotificationManager Manager => (NotificationManager)GetSystemService(NotificationService)!;

    private void Update()
    {
        var state = Session.State;
        if (!state.Busy || lastStage == state.Stage) return;
        lastStage = state.Stage;
        try { Manager.Notify(104, NotificationFor(state.Stage)); }
        catch (Exception) { /* notification permissions may have changed */ }
    }

    private Notification NotificationFor(string stage)
    {
        var flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop);
        using var stop = new Intent(this, typeof(SharingService));
        stop.SetAction(End);
        var show = PendingIntent.GetActivity(this, 0, open, flags);
        var end = PendingIntent.GetService(this, 1, stop, flags);
        using var builder = new Notification.Builder(this, Channel);
        builder.SetContentTitle("通信共享接收端");
        builder.SetContentText(Wording.Label(stage));
        builder.SetSmallIcon(Resource.Drawable.ic_status);
        builder.SetContentIntent(show);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetCategory(Notification.CategoryService);
        builder.SetVisibility(NotificationVisibility.Private);
        using var action = new Notification.Action.Builder((Android.Graphics.Drawables.Icon?)null, "停止", end);
        builder.AddAction(action.Build());
        return builder.Build();
    }

    public override void OnRevoke()
    {
        active?.Stop();
        base.OnRevoke();
    }

    public override void OnDestroy()
    {
        Session.Changed -= Update;
        active?.Stop();
        base.OnDestroy();
    }
}
