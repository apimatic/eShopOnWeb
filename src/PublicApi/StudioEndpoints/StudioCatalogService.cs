using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using M = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, long? TrainerId, string? TrainerName, int? SpotsLeft);

public record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active, string? Bio, string? ImageUrl);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, int TotalResults, bool Truncated);

/// <summary>The read side: classes, session times and trainers.</summary>
public class StudioCatalogService
{
    public const int DefaultDays = 7;
    public const int MaxSlotDays = 3660;

    private readonly StudioGateway _gw;

    public StudioCatalogService(StudioGateway gateway)
    {
        _gw = gateway;
    }

    // ---- classes -------------------------------------------------------------------------------------------------

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var today = await _gw.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? start.AddDays(DefaultDays);
        if (end < start) throw new StudioException(HttpStatusCode.BadRequest, "'to' must not be before 'from'.");

        var zone = await _gw.GetZoneAsync(ct);
        var page = await _gw.ReadPagesAsync<M.Class>((offset, limit, c) => FetchClassesAsync(start, end, offset, limit, c), ct);

        var list = page.Items
            .Where(IsAttendable)
            .Select(c => new
            {
                Class = c,
                Start = StudioGateway.ToSiteTime(c.StartDateTime!.Value, zone),
                End = StudioGateway.ToSiteTime(c.EndDateTime ?? c.StartDateTime!.Value, zone),
            })
            .Where(x => DateOnly.FromDateTime(x.Start.DateTime) >= start && DateOnly.FromDateTime(x.Start.DateTime) <= end)
            .OrderBy(x => x.Start)
            .Select(x => new StudioClassDto(
                x.Class.Id!.Value,
                x.Class.ClassDescription?.Name,
                x.Class.ClassDescription?.Description,
                x.Start, x.End,
                x.Class.Location?.Id, x.Class.Location?.Name,
                x.Class.Staff?.Id, x.Class.Staff?.DisplayName ?? x.Class.Staff?.Name,
                x.Class.MaxCapacity is int max ? Math.Max(0, max - (x.Class.TotalBooked ?? 0)) : null))
            .ToList();
        return new StudioClassListResponse(start, end, list, page.Truncated);
    }

    /// <summary>A class a shopper can attend: scheduled, shown to shoppers, bookable, and with a place left.</summary>
    public static bool IsAttendable(M.Class c) =>
        c.Id is not null && c.StartDateTime is not null
        && c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && !(c.MaxCapacity is int max && (c.TotalBooked ?? 0) >= max);

    private async Task<(IReadOnlyList<M.Class>?, int?)> FetchClassesAsync(DateOnly start, DateOnly end, int offset, int limit, CancellationToken ct)
    {
        var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            RequestStartDateTime = StudioGateway.DateWire(start),
            RequestEndDateTime = StudioGateway.DateWire(end, endOfDay: true),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = true,
            RequestLimit = limit,
            RequestOffset = offset,
        }, StudioGateway.Anon, ct);
        return (r.Classes, r.PaginationResponse?.TotalResults);
    }

    /// <summary>The class with this id, if the studio's timetable (today and the next year) lists it.</summary>
    public async Task<M.Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var today = await _gw.TodayAsync(ct);
        var r = await _gw.RunAsync(c => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = StudioGateway.DateWire(today.AddDays(-1)),
            RequestEndDateTime = StudioGateway.DateWire(today.AddDays(366), endOfDay: true),
            RequestSchedulingWindow = true,
            RequestLimit = 10,
        }, StudioGateway.Anon, c), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ---- session types and slots ---------------------------------------------------------------------------------

    public async Task<IReadOnlyList<M.SessionType>> ListSessionTypesAsync(CancellationToken ct)
    {
        var page = await _gw.ReadPagesAsync<M.SessionType>(async (offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, StudioGateway.Anon, c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct, maxPages: 20);
        if (page.Truncated)
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "Could not verify the session type against the studio's list.");
        return page.Items;
    }

    public async Task<M.SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var st = (await ListSessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (st is null) throw new StudioException(HttpStatusCode.NotFound, $"The studio offers no session type {sessionTypeId}.");
        if (st.Type is not null && !st.Type.Is("Appointment"))
            throw new StudioException(HttpStatusCode.BadRequest, $"Session type {sessionTypeId} is not a one-to-one session.");
        return st;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(HttpStatusCode.BadRequest, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSlotDays)
            throw new StudioException(HttpStatusCode.BadRequest, $"The range may span at most {MaxSlotDays} days.");

        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var zone = await _gw.GetZoneAsync(ct);

        // The studio answers with the times of day a session may start; the same grid applies to every day.
        var resp = await _gw.RunAsync(c => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = StudioGateway.PageSize,
        }, StudioGateway.Anon, c), ct);

        var raw = resp.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? resp.ActiveSessionTimes;
        var times = (raw ?? Array.Empty<string>())
            .Select(ParseTimeOfDay).Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
            foreach (var t in times)
            {
                var local = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                if (zone.IsInvalidTime(local)) continue;   // the clock skips this time on a DST change
                var start = new DateTimeOffset(local, zone.GetUtcOffset(local));
                slots.Add(new StudioSlotDto(start, start.Add(length)));
            }
        return new StudioSlotListResponse(sessionTypeId, from, to, slots);
    }

    private static TimeSpan? ParseTimeOfDay(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.DateTime.TimeOfDay;
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) return ts;
        return null;
    }

    // ---- trainers ------------------------------------------------------------------------------------------------

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var page = await _gw.ReadPagesAsync<M.Staff>(async (offset, limit, c) =>
        {
            // The staff token is what makes the studio return every contact detail.
            var r = await _gw.RunStaffAsync((token, cc) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        var trainers = page.Items.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
            s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.Bio,
            s.ImageUrl)).ToList();
        return new StudioTrainerListResponse(trainers, page.TotalResults, page.Truncated);
    }
}
