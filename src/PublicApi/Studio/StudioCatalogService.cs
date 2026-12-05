using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads: classes, session start times, session types and trainers.</summary>
public class StudioCatalogService
{
    public const int MaxClassRangeDays = 366;
    public const int MaxSlotRangeDays = 1100;
    private const int DefaultClassDays = 7;

    private readonly StudioGateway _gateway;
    private readonly SiteClock _clock;

    public StudioCatalogService(StudioGateway gateway, SiteClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public static DateTime? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d.ToDateTime(TimeOnly.MinValue);
        // A full ISO date-time is accepted too; the calendar date as written is what counts.
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)) return dto.DateTime.Date;
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    // Visible and bookable by a shopper: not cancelled, active, bookable online (IsAvailable is Mindbody's own verdict
    // and is false for hidden, past and not-yet-open classes) and a class, not an enrollment or other schedule type.
    public static bool IsShopperBookable(MindbodyPublicApi.Models.Class c)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        return IsClassSchedule(c);
    }

    public static bool IsClassSchedule(MindbodyPublicApi.Models.Class c)
    {
        var type = c.ClassDescription?.Program?.ScheduleType;
        return type is null || type == MindbodyPublicApi.Models.Enums.ScheduleType.Class;
    }

    public static StudioClassDto ToDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id ?? 0,
        Name = c.ClassDescription?.Name,
        StartTime = SiteClock.FromWall(zone, c.StartDateTime!.Value),
        EndTime = SiteClock.FromWall(zone, c.EndDateTime ?? c.StartDateTime!.Value),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        MaxCapacity = c.MaxCapacity,
        TotalBooked = c.TotalBooked,
    };

    // ---------------------------------------------------------------- 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = (await _clock.NowAsync(ct)).Date;
        var fromDate = ParseDate(from, "from");
        var toDate = ParseDate(to, "to");
        if (fromDate is null && toDate is null) { fromDate = today; toDate = today.AddDays(DefaultClassDays); }
        else
        {
            fromDate ??= today;
            toDate ??= fromDate.Value.AddDays(DefaultClassDays);
        }
        if (toDate < fromDate) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((toDate.Value - fromDate.Value).TotalDays > MaxClassRangeDays)
            throw StudioException.BadRequest($"The range may not exceed {MaxClassRangeDays} days.");

        var windowStart = fromDate.Value;
        var windowEnd = toDate.Value.AddDays(1);   // exclusive
        // Mindbody compares by date in studio time; ask one day wider each side and trim exactly below.
        var page = await _gateway.ClassesAsync(SiteClock.Offset(zone, windowStart.AddDays(-1)), SiteClock.Offset(zone, windowEnd),
            null, null, staffView: false, schedulingWindow: false, StudioGateway.DefaultMaxPages, ct);

        var now = await _clock.NowAsync(ct);
        var classes = page.Items
            .Where(c => c.StartDateTime is not null && IsShopperBookable(c))
            .Where(c =>
            {
                var start = c.StartDateTime!.Value.DateTime;
                var end = (c.EndDateTime ?? c.StartDateTime!.Value).DateTime;
                return start >= windowStart && start < windowEnd && end > now;
            })
            .OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new StudioClassListResponse { Classes = classes, Truncated = page.Truncated, TotalResults = page.Truncated ? page.Total : classes.Count };
    }

    /// <summary>Finds one class by id anywhere in the timetable (today and the next year).</summary>
    public async Task<MindbodyPublicApi.Models.Class?> FindClassAsync(int classId, bool staffView, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = (await _clock.NowAsync(ct)).Date;
        var page = await _gateway.ClassesAsync(SiteClock.Offset(zone, today.AddDays(-1)), SiteClock.Offset(zone, today.AddDays(MaxClassRangeDays + 30)),
            [classId], null, staffView, schedulingWindow: false, 1, ct);
        return page.Items.FirstOrDefault(c => c.Id == classId);
    }

    // ---------------------------------------------------------------- 2. session times

    /// <summary>The studio one-to-one (appointment) session types.</summary>
    public async Task<SessionType> RequireAppointmentTypeAsync(int? sessionTypeId, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        var types = await _gateway.SessionTypesAsync(onlineOnly: false, ct);
        var type = types.Items.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
        {
            if (types.Truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio session types could not be read completely.");
            throw StudioException.NotFound($"Session type {sessionTypeId} is not offered.");
        }
        if (type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session type.");
        return type;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        var fromDate = ParseDate(from, "from") ?? throw StudioException.BadRequest("'from' is required.");
        var toDate = ParseDate(to, "to") ?? throw StudioException.BadRequest("'to' is required.");
        if (toDate < fromDate) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((toDate - fromDate).TotalDays > MaxSlotRangeDays)
            throw StudioException.BadRequest($"The range may not exceed {MaxSlotRangeDays} days.");

        var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _clock.ZoneAsync(ct);
        var grid = await _gateway.ActiveSessionTimesAsync(type.Id!.Value, ct);
        var times = new List<TimeSpan>();
        foreach (var raw in grid)
        {
            TimeSpan t;
            if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out t))
            {
                if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw new StudioException(HttpStatusCode.BadGateway, "The studio session times could not be read.");
                t = parsed.TimeOfDay;
            }
            times.Add(t);
        }
        times.Sort();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var slots = new List<StudioSlotDto>();
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day + t;
                if (zone.IsInvalidTime(wall)) continue;   // does not exist on a spring-forward day
                var start = SiteClock.Offset(zone, wall);
                slots.Add(new StudioSlotDto
                {
                    SessionTypeId = type.Id.Value,
                    StartTime = start,
                    EndTime = TimeZoneInfo.ConvertTime(start.Add(length), zone),
                });
            }
        }
        return new StudioSlotListResponse { SessionTypeId = type.Id!.Value, SessionTypeName = type.Name, Slots = slots };
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var staff = await _gateway.StaffAsync(includeInactive, ct);
        // Without the right staff permissions Mindbody silently masks everything but names and bios.
        if (staff.Items.Count > 0 && !staff.Items.Any(s => !string.IsNullOrEmpty(s.Email) || !string.IsNullOrEmpty(s.MobilePhone) || !string.IsNullOrEmpty(s.HomePhone) || !string.IsNullOrEmpty(s.WorkPhone) || !string.IsNullOrEmpty(s.Address)))
            throw new StudioException((HttpStatusCode)424, "The studio staff login lacks the permission to read staff contact details.");

        var trainers = staff.Items
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id ?? 0, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName ?? s.Name,
                Email = s.Email, Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Active = s.Active, AppointmentInstructor = s.AppointmentInstructor, ClassTeacher = s.ClassTeacher,
                Bio = s.Bio, ImageUrl = s.ImageUrl,
            }).ToList();
        return new StudioTrainerListResponse { Trainers = trainers, Truncated = staff.Truncated, TotalResults = trainers.Count };
    }
}
