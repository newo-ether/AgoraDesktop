namespace Agora.Storage;

public static class NotificationPreferences
{
    public const string Replies = "notifyReplies";
    public const string Tasks = "notifyTasks";
    public const bool EnabledByDefault = true;

    public static SettingToggle ReplyNotifications(this DesktopSettingsStore store) => new(store, Replies, EnabledByDefault);
    public static SettingToggle TaskNotifications(this DesktopSettingsStore store) => new(store, Tasks, EnabledByDefault);
}
