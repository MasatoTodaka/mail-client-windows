namespace MailClient.ViewModels.Compose;

public static class OutgoingText
{
    public static string Subject(string subject) => string.IsNullOrWhiteSpace(subject) ? "(件名なし)" : subject;
    public static string Recipients(string to) => string.IsNullOrWhiteSpace(to) ? "(宛先なし)" : $"宛先: {to}";
    public static string Saved(DateTimeOffset at) => $"保存: {at.ToLocalTime():yyyy/MM/dd HH:mm}";
}
