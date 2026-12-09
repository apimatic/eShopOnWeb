using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record TimeSpanDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public static class StudioRules
{
    /// <summary>Classes a shopper can attend: not cancelled, shown to clients, bookable online, with room, not started.</summary>
    public static bool IsOfferedToShoppers(Class c, DateTime nowWall)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true) return false;
        if (c.Active == false) return false;
        if (c.IsAvailable == false) return false;
        if ((c.WebCapacity ?? 0) <= 0) return false;
        if ((c.WebBooked ?? 0) >= c.WebCapacity) return false;
        if (c.MaxCapacity is not null && (c.TotalBooked ?? 0) >= c.MaxCapacity) return false;
        if (StudioTime.Wall(c.StartDateTime.Value) <= nowWall) return false;
        return true;
    }

    /// <summary>Parses the "HH:mm:ss" time-of-day strings Mindbody lists for a session type.</summary>
    public static IReadOnlyList<TimeSpan> ParseTimesOfDay(IEnumerable<string>? raw)
    {
        var result = new SortedSet<TimeSpan>();
        foreach (var s in raw ?? [])
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                result.Add(t);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                result.Add(dt.TimeOfDay);
        }
        return result.ToList();
    }

    /// <summary>Every start time on every day in [from, to], each with the session type's default length.</summary>
    public static IEnumerable<TimeSpanDto> ExpandSlots(StudioTime time, DateOnly from, DateOnly to,
        IReadOnlyList<TimeSpan> timesOfDay, TimeSpan length)
    {
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in timesOfDay)
            {
                var startWall = day.ToDateTime(TimeOnly.MinValue) + t;
                var start = time.Anchor(startWall);
                if (start is null) continue;                       // spring-forward gap: the time does not exist
                var end = start.Value + length;                    // real elapsed length, offset follows the zone
                end = TimeZoneInfo.ConvertTime(end, time.Zone);
                yield return new TimeSpanDto(start.Value, end);
            }
        }
    }
}
