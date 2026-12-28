using System.Globalization;

namespace MailClient.ViewModels.Compose;

public sealed record SendTime(string Name, DateTimeOffset Time)
{
    public string Text => $"{Name}（{SendTimes.Describe(Time)}）";
}

public static class SendTimes
{
    private static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");

    public static string Describe(DateTimeOffset time) => time.ToLocalTime().ToString("M/d(ddd) H:mm", Japanese);

    // now: local.
    public static IReadOnlyList<SendTime> Suggest(DateTime now)
    {
        static SendTime At(string name, DateTime time) => new(name, new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local)));

        var morning = now.Date.AddHours(8);
        List<SendTime> times = [At("1時間後", now.AddHours(1).AddSeconds(-now.Second))];
        if (now < morning.AddHours(-1))
            times.Add(At("今日の朝", morning));
        times.Add(At("明日の朝", morning.AddDays(1)));
        var untilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (untilMonday != 1)
            times.Add(At("月曜の朝", morning.AddDays(untilMonday == 0 ? 7 : untilMonday)));
        return times;
    }
}
