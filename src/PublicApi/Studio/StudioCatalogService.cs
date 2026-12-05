using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(
    int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName, int? SpotsLeft);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Name, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? ClassTeacher, bool? AppointmentInstructor);

/// <summary>Reads: classes, session times and trainers.</summary>
public class StudioCatalogService
{
    public const int MaxClassDays = 92;
    public const int MaxSlotDays = 366;

    private readonly MindbodyGateway _mb;
    private readonly SiteClock _clock;

    public StudioCatalogService(MindbodyGateway mb, SiteClock clock)
    {
        _mb = mb;
        _clock = clock;
    }

    public static DateOnly ParseDate(string? value, string name)
    {
        if (!DateOnly.TryParseExact(value?.Trim(), ["yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new StudioException(400, $"{name} must be a date written yyyy-MM-dd.");
        return d;
    }

    // ---------- classes ----------

    /// <summary>Whether a shopper can attend the class: it is shown online, not cancelled, not started, open and not full.</summary>
    public static bool ShopperCanAttend(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.Active != true || c.IsCanceled == true) return false;
        var start = SiteClock.FromSiteLocalClock(zone, c.StartDateTime);
        if (start is null || start <= now) return false;
        if (c.WebCapacity is not > 0) return false;
        if (c.WebBooked is { } wb && wb >= c.WebCapacity) return false;
        if (c.MaxCapacity is { } mc && c.TotalBooked is { } tb && tb >= mc) return false;
        var window = c.BookingWindow;
        if (window?.StartDateTime is not null && SiteClock.FromSiteLocalClock(zone, window.StartDateTime) > now) return false;
        if (window?.EndDateTime is not null && SiteClock.FromSiteLocalClock(zone, window.EndDateTime) < now) return false;
        return true;
    }

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var start = SiteClock.FromSiteLocalClock(zone, c.StartDateTime)!.Value;
        var end = SiteClock.FromSiteLocalClock(zone, c.EndDateTime) ?? start;
        var left = c.WebCapacity is { } wc ? Math.Max(0, wc - (c.WebBooked ?? 0)) : (int?)null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, SiteClock.Format(zone, start),
            SiteClock.Format(zone, end), c.Location?.Id, c.Location?.Name, left);
    }

    public async Task<(IReadOnlyList<StudioClassDto> Classes, bool Truncated, DateOnly From, DateOnly To)> ListClassesAsync(
        string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        DateOnly f, t;
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to)) { f = today; t = today.AddDays(7); }
        else
        {
            f = string.IsNullOrWhiteSpace(from) ? ParseDate(to, "to") : ParseDate(from, "from");
            t = string.IsNullOrWhiteSpace(to) ? f.AddDays(7) : ParseDate(to, "to");
        }
        if (t < f) throw new StudioException(400, "to must not be before from.");
        if (t.DayNumber - f.DayNumber + 1 > MaxClassDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassDays} days.");

        var (items, truncated) = await _mb.GetClassesAsync(SiteClock.StartOfDay(zone, f), SiteClock.StartOfDay(zone, t), null, ct);
        var now = _clock.UtcNow;
        var classes = items
            .Where(c => ShopperCanAttend(c, zone, now))
            .Where(c =>
            {
                var d = SiteClock.SiteDate(zone, SiteClock.FromSiteLocalClock(zone, c.StartDateTime)!.Value);
                return d >= f && d <= t;
            })
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .OrderBy(c => SiteClock.FromSiteLocalClock(zone, c.StartDateTime))
            .Select(c => ToDto(c, zone))
            .ToList();
        return (classes, truncated, f, t);
    }

    /// <summary>A class in the timetable by id; null when there is none upcoming.</summary>
    public async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (items, _) = await _mb.GetClassesAsync(
            SiteClock.StartOfDay(zone, today), SiteClock.StartOfDay(zone, today.AddDays(400)), [classId], ct);
        return items.FirstOrDefault(c => c.Id == classId);
    }

    // ---------- session times ----------

    public async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated) = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(s => s.Id == sessionTypeId && s.Type is { } t && t == "Appointment");
        if (type is null)
        {
            if (truncated) throw new StudioException(503, "The session types could not be checked; try again.");
            throw new StudioException(400, "sessionTypeId is not a one-to-one session type the studio offers online.");
        }
        return type;
    }

    public static int LengthOf(SessionType type)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is not > 0)
            throw new StudioException(409, "The session type has no length, so session end times are not known.");
        return minutes.Value;
    }

    public async Task<(IReadOnlyList<StudioSlotDto> Slots, int SessionTypeId)> ListSlotsAsync(
        string? sessionType, string? from, string? to, CancellationToken ct)
    {
        if (!int.TryParse(sessionType, NumberStyles.None, CultureInfo.InvariantCulture, out var typeId))
            throw new StudioException(400, "sessionTypeId is required and must be a number.");
        var f = ParseDate(from, "from");
        var t = ParseDate(to, "to");
        if (t < f) throw new StudioException(400, "to must not be before from.");
        if (t.DayNumber - f.DayNumber + 1 > MaxSlotDays)
            throw new StudioException(400, $"The range may cover at most {MaxSlotDays} days.");

        var type = await RequireSessionTypeAsync(typeId, ct);
        var length = LengthOf(type);
        var zone = await _clock.GetZoneAsync(ct);

        // The times a session can start (business-hour start times), whether or not a trainer is free.
        var times = new List<TimeOnly>();
        foreach (var text in await _mb.GetActiveSessionTimesAsync(typeId, ct))
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            times.Add(time);
        }
        times.Sort();

        var slots = new List<StudioSlotDto>();
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var clock = day.ToDateTime(time);
                if (!SiteClock.Exists(zone, clock)) continue; // a clock time that does not exist on a DST change day
                var start = SiteClock.ClockToInstant(zone, clock);
                slots.Add(new StudioSlotDto(SiteClock.Format(zone, start), SiteClock.Format(zone, start.AddMinutes(length))));
            }
        }
        return (slots, typeId);
    }

    // ---------- trainers ----------

    public async Task<(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated)> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _mb.GetStaffAsync(ct);
        var trainers = staff
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Name, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return (trainers, truncated);
    }
}
