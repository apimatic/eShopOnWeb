using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, bool IsWaitlistAvailable);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsComplete, int? NextOffset, int? TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool Active,
    bool IsAppointmentInstructor, bool IsClassTeacher, bool IsClassAssistant);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int? NextOffset, int? TotalResults);

/// <summary>The read features: classes, session times and trainers.</summary>
public class StudioQueryService
{
    private const int MaxRangeDays = 92;

    private readonly MindbodyGateway _gateway;
    private readonly StudioCatalog _catalog;
    private readonly StudioClientService _clients;

    public StudioQueryService(MindbodyGateway gateway, StudioCatalog catalog, StudioClientService clients)
    {
        _gateway = gateway;
        _catalog = catalog;
        _clients = clients;
    }

    /// <summary>Reads a calendar date; an ISO date-time keeps the date it was written with.</summary>
    public static DateTime? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.DateTime.Date;
        }

        throw new StudioException(400, "invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }

    public async Task<StudioClassListDto> ListClassesAsync(string userName, string? from, string? to, CancellationToken ct)
    {
        var facts = await _catalog.GetAsync(ct);
        var today = SiteClock.Today(facts.Zone);
        var fromDate = ParseDate(from, "from") ?? today;
        var toDate = ParseDate(to, "to") ?? fromDate.AddDays(7);
        if (from is null && to is not null)
        {
            fromDate = today;
        }

        CheckRange(fromDate, toDate);

        var studioClient = await _clients.FindAsync(userName, ct);
        var page = await FetchClassesAsync(facts.Zone, fromDate, toDate, studioClient?.MindbodyClientId, null, 20, ct);
        var now = DateTimeOffset.UtcNow;
        var classes = new List<StudioClassDto>();
        foreach (var c in page.Items)
        {
            var times = IsAttendable(c) ? ToTimes(facts.Zone, c) : null;
            if (times is null || times.Value.Start <= now)
            {
                continue;
            }

            var (start, end) = times.Value;
            var day = start.Date;
            if (day < fromDate || day > toDate)
            {
                continue;
            }

            classes.Add(ToDto(c, start, end));
        }

        return new StudioClassListDto(classes.OrderBy(c => c.StartTime).ToList(), page.IsComplete, page.NextOffset, page.TotalResults);
    }

    /// <summary>The classes a shopper can attend: not canceled, shown to clients, with room.</summary>
    public static bool IsAttendable(Class c) =>
        c.Id.HasValue
        && c.IsCanceled != true
        && c.Active == true
        && c.IsAvailable != false
        && !(c.MaxCapacity > 0 && c.TotalBooked >= c.MaxCapacity)
        && !(c.WebCapacity > 0 && c.WebBooked >= c.WebCapacity);

    public static (DateTimeOffset Start, DateTimeOffset End)? ToTimes(TimeZoneInfo zone, Class c)
    {
        if (c.StartDateTime is null || c.EndDateTime is null)
        {
            return null;
        }

        // Mindbody gives the studio's wall-clock time; only that part is trusted, the offset is the studio's own for that date.
        var start = SiteClock.FromSiteLocal(zone, c.StartDateTime.Value.DateTime);
        var end = SiteClock.FromSiteLocal(zone, c.EndDateTime.Value.DateTime);
        return start is null || end is null ? null : (start.Value, end.Value);
    }

    public static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) =>
        new(c.Id!.Value, c.ClassDescription?.Name, start, end, c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, c.IsWaitlistAvailable == true);

    public Task<PagedResult<Class>> FetchClassesAsync(TimeZoneInfo zone, DateTime fromDate, DateTime toDate, string? viewingClientId,
        IReadOnlyList<int>? classIds, int maxPages, CancellationToken ct) =>
        _gateway.ReadPagesAsync(
            (token, limit, offset, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestStartDateTime = SiteClock.DateStart(zone, fromDate),
                RequestEndDateTime = SiteClock.DateStart(zone, toDate),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = viewingClientId,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Classes, r => r.PaginationResponse, maxPages, ct);

    public async Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
        {
            throw new StudioException(400, "session_type_required", "sessionTypeId is required.");
        }

        var fromDate = ParseDate(from, "from") ?? throw new StudioException(400, "from_required", "'from' is required.");
        var toDate = ParseDate(to, "to") ?? throw new StudioException(400, "to_required", "'to' is required.");
        CheckRange(fromDate, toDate);

        var facts = await _catalog.GetAsync(ct);
        var type = _catalog.RequireAppointmentSessionType(facts, sessionTypeId.Value);
        if (type.DefaultLengthMinutes is not > 0)
        {
            throw new StudioException(422, "session_length_unknown", "This session type has no set length, so no times can be offered.");
        }

        var response = await _gateway.RunAsync((token, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId.Value],
            }, cancellationToken: c), false, ct);

        // The per-type list is the full, unpaged set; the merged list is paged.
        var times = response.SessionTypeActiveSessionTimes?
            .Where(t => t.SessionTypeId == sessionTypeId.Value)
            .SelectMany(t => t.ActiveSessionTimes ?? [])
            .Select(ParseTimeOfDay)
            .Where(t => t is not null)
            .Select(t => t!.Value)
            .Distinct()
            .OrderBy(t => t)
            .ToList() ?? [];

        var now = DateTimeOffset.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var start = SiteClock.FromSiteLocal(facts.Zone, day + time.ToTimeSpan());
                if (start is null || start.Value <= now)
                {
                    continue;
                }

                var end = SiteClock.ToSite(facts.Zone, start.Value.AddMinutes(type.DefaultLengthMinutes.Value));
                slots.Add(new StudioSlotDto(start.Value, end));
            }
        }

        return new StudioSlotListDto(sessionTypeId.Value, slots);
    }

    public static TimeOnly? ParseTimeOfDay(string? text)
    {
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var t))
        {
            return t;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
            ? TimeOnly.FromDateTime(dto.DateTime)
            : null;
    }

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var page = await _gateway.ReadPagesAsync(
            (token, limit, offset, c) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.StaffMembers, r => r.PaginationResponse, 20, ct);

        var trainers = page.Items
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true || s.ClassAssistant == true || s.ClassAssistant2 == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.Active == true, s.AppointmentInstructor == true, s.ClassTeacher == true,
                s.ClassAssistant == true || s.ClassAssistant2 == true))
            .ToList();
        return new StudioTrainerListDto(trainers, page.IsComplete, page.NextOffset, page.TotalResults);
    }

    private static void CheckRange(DateTime from, DateTime to)
    {
        if (to < from)
        {
            throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        }

        if ((to - from).TotalDays > MaxRangeDays)
        {
            throw new StudioException(400, "range_too_long", $"The range may span at most {MaxRangeDays} days.");
        }
    }
}
