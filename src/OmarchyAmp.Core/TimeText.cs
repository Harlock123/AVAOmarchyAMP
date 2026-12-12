namespace OmarchyAmp.Core;

public static class TimeText
{
    /// <summary>"3:07", "1:02:03", or "-3:07" for remaining time.</summary>
    public static string Format(TimeSpan time, bool negative = false)
    {
        var t = time < TimeSpan.Zero ? TimeSpan.Zero : time;
        var text = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        return negative ? "-" + text : text;
    }
}
