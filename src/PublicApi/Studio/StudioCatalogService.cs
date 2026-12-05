using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads of the studio's schedule: site clock, classes, session start times, trainers.</summary>
public sealed class StudioCatalogService
{
    public const int PageSize = 500;
    public const int MaxPages = 20;
    public const int MaxSlotDays = 1100;

    private static readonly SemaphoreSlim ZoneLock = new(1, 1);
    private static TimeZoneInfo? _zone;
    private static string? _zoneSite;
    private static DateTime _zoneRead;

    private readonly MindbodyGateway _mb;

    public StudioCatalogService(MindbodyGateway mb) => _mb = mb;

    // ---- time -------------------------------------------------------------------------------------------------

    /// <summary>The studio's own time zone, from the site record (never the server's or the shopper's).</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _zoneSite == _mb.SiteId && DateTime.UtcNow - _zoneRead < TimeSpan.FromHours(6))
            return _zone;

        await ZoneLock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _zoneSite == _mb.SiteId && DateTime.UtcNow - _zoneRead < TimeSpan.FromHours(6))
                return _zone;

            var siteId = int.Parse(_mb.SiteId, CultureInfo.InvariantCulture);
            var response = await _mb.ReadAsync("GetSites", (token, c) => _mb.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = [siteId],
                // This request record has no site member, but the staff token is issued for one site and is refused
                // without the site header, so it is added to this call.
            }, new RequestOptions { Headers = [new HeaderParam("siteId", _mb.SiteId)] }, c), ct);

            var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not say which time zone it is in.");

            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(HttpStatusCode.BadGateway, $"The studio's time zone '{id}' is not known to the app.", ex);
            }
            _zoneSite = _mb.SiteId;
            _zoneRead = DateTime.UtcNow;
            return _zone;
        }
        finally
        {
            ZoneLock.Release();
        }
    }

    /// <summary>
    /// The studio sends schedule times as site-local wall-clock text without an offset; the SDK stamps those as UTC,
    /// so only the wall-clock part is meaningful. Rebuild the real instant from it and the site zone.
    /// </summary>
    public static DateTimeOffset ToSiteTime(DateTimeOffset sdkValue, TimeZoneInfo zone) => ToSiteTime(sdkValue.DateTime, zone);

    public static DateTimeOffset ToSiteTime(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// A calendar date as a query value. The SDK always writes a date-time as UTC, and the studio converts it to its own
    /// clock, so midnight would land on the previous day. Local noon keeps the same calendar date whichever way the
    /// studio reads it.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly date, TimeZoneInfo zone) => ToSiteTime(date.ToDateTime(new TimeOnly(12, 0)), zone);

    // ---- classes ----------------------------------------------------------------------------------------------

    public async Task<ClassPage> GetClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var start = from ?? today;
        var end = to ?? start.AddDays(7);
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var (classes, truncated) = await ReadClassesAsync(start, end, null, hideCancelled: true, ct);
        var items = classes
            .Where(IsAttendable)
            .Select(c => ToDto(c, zone))
            .Where(c => DateOnly.FromDateTime(c.StartTime!.Value.DateTime) >= start && DateOnly.FromDateTime(c.StartTime!.Value.DateTime) <= end)
            .OrderBy(c => c.StartTime!.Value.UtcDateTime)
            .ToList();
        return new ClassPage(items, truncated);
    }

    /// <summary>What shoppers can attend: not cancelled, active, and open to online booking.</summary>
    public static bool IsAttendable(Class c) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable == true && c.StartDateTime is not null && c.EndDateTime is not null;

    public async Task<(List<Class> Classes, bool Truncated)> ReadClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, bool hideCancelled, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var all = new List<Class>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var response = await _mb.ReadAsync("GetClasses", (token, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestStartDateTime = DateParam(from, zone),
                RequestEndDateTime = DateParam(to, zone),
                RequestClassIds = classIds,
                RequestHideCanceledClasses = hideCancelled,
                RequestSchedulingWindow = hideCancelled,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct);

            var got = response.Classes ?? [];
            all.AddRange(got);
            var total = response.PaginationResponse?.TotalResults ?? 0;
            if (got.Count == 0 || offset + got.Count >= total) return (all, false);
        }
        return (all, true);
    }

    public static ClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id ?? 0,
        Name = c.ClassDescription?.Name,
        StartTime = c.StartDateTime is { } s ? ToSiteTime(s, zone) : null,
        EndTime = c.EndDateTime is { } e ? ToSiteTime(e, zone) : null,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Instructor = c.Staff?.Name,
        MaxCapacity = c.MaxCapacity,
        TotalBooked = c.TotalBooked,
    };

    // ---- session times ----------------------------------------------------------------------------------------

    public async Task<SlotPage> GetSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxSlotDays)
            throw StudioException.BadRequest($"Ask for at most {MaxSlotDays} days at a time.");

        var zone = await GetSiteZoneAsync(ct);
        var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
        var minutes = SessionMinutes(type);
        var times = await GetGridAsync(sessionTypeId, ct);

        var slots = new List<SlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var start = ToSiteTime(day.ToDateTime(TimeOnly.FromTimeSpan(time)), zone);
                slots.Add(new SlotDto { StartTime = start, EndTime = start.AddMinutes(minutes) });
            }
        }
        return new SlotPage(sessionTypeId, type.Name, slots);
    }

    public async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.ReadAsync("GetSessionTypes", (token, c) => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestOnlineOnly = true,
            RequestLimit = 1000,
            RequestOffset = 0,
        }, cancellationToken: c), ct);

        var found = response.SessionTypes?.FirstOrDefault(t => t.Id == sessionTypeId);
        if (found is null)
        {
            var total = response.PaginationResponse?.TotalResults ?? 0;
            if (total > (response.SessionTypes?.Count ?? 0))
                throw StudioException.Unprocessable("The studio's session types could not be listed in full, so the session type could not be checked.");
            throw StudioException.NotFound($"The studio does not offer session type {sessionTypeId}.");
        }
        if (found.Type?.ToString() != "Appointment")
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session type.");
        return found;
    }

    public static int SessionMinutes(SessionType type)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is null or <= 0)
            throw StudioException.Unprocessable($"Session type {type.Id} has no set length, so its end time is not known.");
        return minutes.Value;
    }

    /// <summary>The times of day a session of this type can start, whether or not any trainer is free.</summary>
    public async Task<List<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.ReadAsync("GetActiveSessionTimes", (token, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: c), ct);

        // The per-type list is not paged, so it cannot be cut short.
        var entry = response.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId);
        var result = new List<TimeSpan>();
        foreach (var text in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                result.Add(t);
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                result.Add(dt.TimeOfDay);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ---- trainers ---------------------------------------------------------------------------------------------

    public async Task<TrainerPage> GetTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var all = new List<Staff>();
        var truncated = true;
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var response = await _mb.ReadAsync("GetStaff", (token, c) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestIncludeInactive = includeInactive,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct);

            var got = response.StaffMembers ?? [];
            all.AddRange(got);
            var total = response.PaginationResponse?.TotalResults ?? 0;
            if (got.Count == 0 || offset + got.Count >= total) { truncated = false; break; }
        }

        var trainers = all.Select(s => new TrainerDto
        {
            Id = s.Id ?? 0,
            FirstName = s.FirstName,
            LastName = s.LastName,
            Name = s.Name,
            DisplayName = s.DisplayName,
            Email = s.Email,
            MobilePhone = s.MobilePhone,
            HomePhone = s.HomePhone,
            WorkPhone = s.WorkPhone,
            Address = s.Address,
            City = s.City,
            State = s.State,
            PostalCode = s.PostalCode,
            Country = s.Country,
            Active = s.Active ?? false,
            IsTrainer = s.AppointmentInstructor == true || s.ClassTeacher == true || s.ClassAssistant == true || s.ClassAssistant2 == true,
        }).ToList();
        return new TrainerPage(trainers, truncated);
    }
}

public sealed record ClassPage(IReadOnlyList<ClassDto> Classes, bool Truncated);
public sealed record SlotPage(int SessionTypeId, string? SessionTypeName, IReadOnlyList<SlotDto> Slots);
public sealed record TrainerPage(IReadOnlyList<TrainerDto> Trainers, bool Truncated);

public sealed class ClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Instructor { get; set; }
    public int? MaxCapacity { get; set; }
    public int? TotalBooked { get; set; }
}

public sealed class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class TrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public bool Active { get; set; }
    public bool IsTrainer { get; set; }
}
