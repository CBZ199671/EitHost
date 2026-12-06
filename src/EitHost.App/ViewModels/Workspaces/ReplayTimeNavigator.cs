using System.Globalization;
using EitHost.Core.Storage.Frames;

namespace EitHost.App.ViewModels.Workspaces;

internal static class ReplayTimeNavigator
{
    private static readonly string[] FullDateTimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "yyyy/MM/dd HH:mm:ss.FFFFFFF",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy/MM/dd HH:mm"
    ];

    private static readonly string[] OffsetDateTimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF zzz",
        "yyyy-MM-dd HH:mm:ss zzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz"
    ];

    private static readonly string[] TimeOnlyFormats =
    [
        "HH:mm:ss.FFFFFFF",
        "HH:mm:ss",
        "HH:mm"
    ];

    internal static bool TryParseLocalTime(
        string? text,
        DateTimeOffset referenceFrameTime,
        out DateTimeOffset target)
    {
        var input = text?.Trim();
        if (input?.StartsWith("采集时间：", StringComparison.Ordinal) == true)
        {
            input = input["采集时间：".Length..].Trim();
        }

        if (DateTimeOffset.TryParseExact(
                input,
                OffsetDateTimeFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out target))
        {
            return true;
        }

        if (DateTime.TryParseExact(
                input,
                FullDateTimeFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var fullDateTime))
        {
            target = new DateTimeOffset(fullDateTime, TimeZoneInfo.Local.GetUtcOffset(fullDateTime));
            return true;
        }

        if (DateTime.TryParseExact(
                input,
                TimeOnlyFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var timeOnly))
        {
            var localDateTime = referenceFrameTime.ToLocalTime().Date.Add(timeOnly.TimeOfDay);
            target = new DateTimeOffset(localDateTime, TimeZoneInfo.Local.GetUtcOffset(localDateTime));
            return true;
        }

        target = default;
        return false;
    }

    internal static int FindNearestFrameIndex(
        IReadOnlyList<ImagingFrameIndexEntry> frames,
        DateTimeOffset target)
    {
        if (frames.Count == 0)
        {
            return -1;
        }

        var bestIndex = 0;
        var bestDistance = Math.Abs(frames[0].CapturedAt.UtcTicks - target.UtcTicks);
        for (var index = 1; index < frames.Count; index++)
        {
            var distance = Math.Abs(frames[index].CapturedAt.UtcTicks - target.UtcTicks);
            if (distance < bestDistance ||
                distance == bestDistance && frames[index].CapturedAt < frames[bestIndex].CapturedAt)
            {
                bestIndex = index;
                bestDistance = distance;
            }
        }

        return bestIndex;
    }

    internal static int FindFrameIndexByBlock(
        IReadOnlyList<ImagingFrameIndexEntry> frames,
        int blockNumber)
    {
        for (var index = 0; index < frames.Count; index++)
        {
            if (frames[index].BlockNumber == blockNumber)
            {
                return index;
            }
        }

        return -1;
    }
}
