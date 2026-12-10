using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Read-only studio features: the class timetable, session start times, trainers.</summary>
public sealed class StudioCatalogService
{
    public const int MaxClassRangeDays = 62;
    public const int MaxSlotRangeDays = 92;
    public const int DefaultSessionMinutes = 60;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;

    public StudioCatalogService(MindbodyGateway gateway, SiteClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public static DateOnly ParseDate(string value, string name)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return DateOnly.FromDateTime(dto.DateTime);
        }
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    public async Task<ListStudioClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetAsync(ct);
        var start = from ?? zone.Today;
        var end = to ?? (from.HasValue ? start.AddDays(7) : zone.Today.AddDays(7));
        if (end < start)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
        {
            throw StudioException.BadRequest($"The range may not be longer than {MaxClassRangeDays} days.");
        }

        var (classes, truncated) = await _gateway.GetClassesAsync(start, end, zone, ct);
        var now = zone.Now;
        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (ClassRules.ShopperRefusal(c, zone) is not null || ClassRules.Window(c, zone) is not { } window)
            {
                continue;
            }
            var staff = c.Staff;
            result.Add(new StudioClassDto(
                c.Id!.Value,
                c.ClassDescription?.Name,
                window.Start,
                window.End,
                c.Location?.Id,
                c.Location?.Name,
                string.IsNullOrWhiteSpace(staff?.DisplayName) ? staff?.FirstName : staff.DisplayName));
        }
        return new ListStudioClassesResponse(result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(), truncated);
    }

    public async Task<ListStudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }
        if (to.DayNumber - from.DayNumber > MaxSlotRangeDays)
        {
            throw StudioException.BadRequest($"The range may not be longer than {MaxSlotRangeDays} days.");
        }

        var sessionType = await FindAppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _clock.GetAsync(ct);
        var grid = ParseGrid(await _gateway.GetSessionTimesAsync(sessionTypeId, ct));
        var length = TimeSpan.FromMinutes(LengthMinutes(sessionType));

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(time);
                if (!zone.IsValid(wall))
                {
                    continue; // the clocks skip this time on this day
                }
                slots.Add(new StudioSlotDto(zone.At(wall), zone.At(wall.Add(length))));
            }
        }
        return new ListStudioSlotsResponse(sessionTypeId, slots, false);
    }

    public async Task<ListTrainersResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _gateway.GetStaffAsync(ct);
        var trainers = staff.Select(s => new TrainerDto(
            s.Id,
            string.IsNullOrWhiteSpace(s.DisplayName) ? $"{s.FirstName} {s.LastName}".Trim() : s.DisplayName,
            s.FirstName, s.LastName, s.Active, s.ClassTeacher, s.AppointmentInstructor,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl)).ToList();
        return new ListTrainersResponse(trainers, truncated);
    }

    /// <summary>The one-to-one session type with this id, among the ones the studio offers online.</summary>
    public async Task<SessionType> FindAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated) = await _gateway.GetSessionTypesAsync(ct);
        var found = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type is not null && t.Type.Is("Appointment"));
        if (found is null)
        {
            if (truncated)
            {
                throw new StudioException(502, "The studio's session types could not be read in full.");
            }
            throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
        }
        return found;
    }

    public static int LengthMinutes(SessionType t) =>
        t.DefaultTimeLength is > 0 ? t.DefaultTimeLength.Value
        : t.StaffTimeLength is > 0 ? t.StaffTimeLength.Value
        : DefaultSessionMinutes;

    public static IReadOnlyList<TimeOnly> ParseGrid(IReadOnlyList<string> raw)
    {
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                times.Add(t);
            }
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            {
                times.Add(TimeOnly.FromDateTime(dt.DateTime));
            }
            else
            {
                throw new StudioException(502, "The studio system returned a session time that could not be read.");
            }
        }
        return times.ToList();
    }
}

/// <summary>Which classes a shopper may attend, and which the front desk may book into.</summary>
public static class ClassRules
{
    public static (DateTimeOffset Start, DateTimeOffset End)? Window(Class c, SiteZone zone)
    {
        if (c.StartDateTime is not { } s || c.EndDateTime is not { } e)
        {
            return null;
        }
        return (zone.FromApi(s), zone.FromApi(e));
    }

    /// <summary>Why a shopper cannot attend this class, or null when they can.</summary>
    public static (int Status, string Reason)? ShopperRefusal(Class c, SiteZone zone)
    {
        if (c.Id is null)
        {
            return (404, "No such class.");
        }
        if (c.IsCanceled == true)
        {
            return (409, "That class has been cancelled.");
        }
        if (c.Active != true)
        {
            return (404, "That class is not open to shoppers.");
        }
        if (Window(c, zone) is not { } w)
        {
            return (404, "No such class.");
        }
        if (w.Start <= zone.Now)
        {
            return (409, "That class has already started.");
        }
        if (c.WebCapacity is null or <= 0)
        {
            return (409, "That class cannot be booked online.");
        }
        if ((c.WebBooked ?? 0) >= c.WebCapacity || (c.MaxCapacity is { } max && (c.TotalBooked ?? 0) >= max))
        {
            return (409, "That class is full.");
        }
        return null;
    }

    /// <summary>Why the front desk cannot place someone in this class, or null when they can (any class of the timetable).</summary>
    public static (int Status, string Reason)? AdminRefusal(Class c, SiteZone zone)
    {
        if (c.Id is null || Window(c, zone) is not { } w)
        {
            return (404, "No such class.");
        }
        if (c.IsCanceled == true)
        {
            return (409, "That class has been cancelled.");
        }
        if (w.Start <= zone.Now)
        {
            return (409, "That class has already started.");
        }
        if (c.MaxCapacity is { } max && (c.TotalBooked ?? 0) >= max)
        {
            return (409, "That class is full.");
        }
        return null;
    }
}
