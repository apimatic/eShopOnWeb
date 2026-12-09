using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody sends class and session times as the studio's wall clock with no offset ("2026-12-09T09:15:00"),
/// which the SDK reads into a DateTimeOffset carrying the offset of the machine the app runs on. That offset
/// is meaningless: only the clock reading is real. Everything leaving the app carries the studio's own UTC
/// offset for that instant, so it is right whatever machine or season the app runs in.
/// </summary>
public static class StudioTime
{
    /// <summary>The studio wall clock Mindbody meant, as a time with the studio's offset for that moment.</summary>
    public static DateTimeOffset FromStudioClock(DateTimeOffset readFromWire, TimeZoneInfo studio)
    {
        var wall = DateTime.SpecifyKind(readFromWire.DateTime, DateTimeKind.Unspecified);
        return AtStudio(wall, studio);
    }

    /// <summary>A studio wall-clock reading as an instant with the studio offset. A clock time that does not exist (spring forward) moves ahead by the gap.</summary>
    public static DateTimeOffset AtStudio(DateTime wall, TimeZoneInfo studio)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (studio.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, studio.GetUtcOffset(wall));
    }

    public static bool ExistsAtStudio(DateTime wall, TimeZoneInfo studio) =>
        !studio.IsInvalidTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified));

    public static DateOnly TodayAtStudio(DateTimeOffset utcNow, TimeZoneInfo studio) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, studio).DateTime);

    /// <summary>The studio wall clock of an instant.</summary>
    public static DateTime StudioClock(DateTimeOffset instant, TimeZoneInfo studio) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, studio).DateTime, DateTimeKind.Unspecified);

    /// <summary>
    /// How a studio wall-clock reading is written into a Mindbody request. Mindbody converts what it is sent
    /// to the studio's clock, so the reading carries the studio's own offset for that moment.
    /// </summary>
    public static DateTimeOffset ToWire(DateTime studioWall, TimeZoneInfo studio) => AtStudio(studioWall, studio);

    /// <summary>
    /// A calendar date for a "date only" parameter. Sent as noon, studio time, so that the date survives
    /// whichever way (studio clock or UTC) Mindbody reads it.
    /// </summary>
    public static DateTimeOffset ToWire(DateOnly day, TimeZoneInfo studio) =>
        AtStudio(day.ToDateTime(new TimeOnly(12, 0)), studio);
}
