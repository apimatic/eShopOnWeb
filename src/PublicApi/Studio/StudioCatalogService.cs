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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Read-only studio features: classes, session times and trainers.</summary>
public class StudioCatalogService
{
    public const int MaxSlotDays = 366;

    private readonly MindbodyGateway _gw;
    private readonly StudioSiteContext _site;
    private readonly TimeProvider _time;

    public StudioCatalogService(MindbodyGateway gw, StudioSiteContext site, TimeProvider time)
    {
        _gw = gw;
        _site = site;
        _time = time;
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    public async Task<ListClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, Guid correlationId, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var start = from ?? await TodayAsync(ct);
        var end = to ?? start.AddDays(7);
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");

        var now = _time.GetUtcNow();
        var (classes, complete, total) = await StudioSiteContext.WalkAsync(async offset =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = StudioSiteContext.DayMarker(start, zone),
                RequestEndDateTime = StudioSiteContext.DayMarker(end.AddDays(1), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = StudioSiteContext.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse);
        });

        var rangeStart = StudioSiteContext.AtSite(start.ToDateTime(TimeOnly.MinValue), zone);
        var rangeEnd = StudioSiteContext.AtSite(end.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);

        var result = new ListClassesResponse(correlationId) { IsComplete = complete, TotalAvailable = total };
        foreach (var c in classes)
        {
            if (!IsBookableByShoppers(c) || c.StartDateTime is null || c.EndDateTime is null || c.Id is null)
                continue;
            var s = StudioSiteContext.AtSite(c.StartDateTime.Value, zone);
            var e = StudioSiteContext.AtSite(c.EndDateTime.Value, zone);
            if (s < rangeStart || s >= rangeEnd || e <= now)
                continue;
            result.Classes.Add(ToDto(c, s, e));
        }
        result.Classes = result.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return result;
    }

    /// <summary>The classes a shopper may see and attend.</summary>
    public static bool IsBookableByShoppers(Class c) =>
        c.Active == true && c.IsCanceled != true && c.IsAvailable == true;

    public static ClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = start,
        EndTime = end,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        InstructorName = c.Staff?.Name ?? c.Staff?.DisplayName,
        MaxCapacity = c.MaxCapacity,
        SpotsLeft = c.MaxCapacity is { } max && c.TotalBooked is { } booked ? Math.Max(0, max - booked) : null,
    };

    public async Task<ListSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId, CancellationToken ct)
    {
        if (to < from)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The date range may span at most {MaxSlotDays} days.");

        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var length = sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength : sessionType.StaffTimeLength is > 0 ? sessionType.StaffTimeLength : null;
        if (length is null)
            throw StudioException.Unprocessable("The session type has no duration set up in the studio, so its times cannot be listed.");

        var zone = await _site.GetZoneAsync(ct);
        var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, _gw.SiteHeader, ct), ct);

        var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var starts = new List<TimeOnly>();
        foreach (var text in times)
        {
            if (!TryParseTimeOfDay(text, out var tod))
                throw StudioException.Unavailable("The studio returned a session time that could not be understood.");
            starts.Add(tod);
        }
        starts = starts.Distinct().OrderBy(t => t).ToList();

        var response = new ListSlotsResponse(correlationId) { SessionTypeId = sessionTypeId, SessionTypeName = sessionType.Name };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in starts)
            {
                var wall = day.ToDateTime(tod);
                if (zone.IsInvalidTime(wall))
                    continue; // this wall-clock time does not exist on a daylight-saving gap day
                var start = StudioSiteContext.AtSite(wall, zone);
                response.Slots.Add(new SlotDto { StartTime = start, EndTime = start.AddMinutes(length.Value) });
            }
        }
        return response;
    }

    public async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _site.GetSessionTypesAsync(ct);
        var st = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (st is null)
            throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        if (st.Type is null || !st.Type.Is("Appointment"))
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session type.");
        return st;
    }

    private static bool TryParseTimeOfDay(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return true;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            time = TimeOnly.FromDateTime(dt);
            return true;
        }
        return false;
    }

    public async Task<ListTrainersResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var byId = new Dictionary<long, Staff>();
        var complete = true;
        foreach (var filter in new[] { "AppointmentInstructor", "ClassInstructor" })
        {
            var (items, done, _) = await StudioSiteContext.WalkAsync(async offset =>
            {
                var r = await _gw.ReadAsync(token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestFilters = [filter],
                    RequestIncludeInactive = true,
                    RequestLimit = StudioSiteContext.PageSize,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse);
            });
            complete &= done;
            foreach (var s in items)
                if (s.Id is { } id)
                    byId.TryAdd(id, s);
        }

        var response = new ListTrainersResponse(correlationId) { IsComplete = complete };
        foreach (var s in byId.Values.OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id))
        {
            response.Trainers.Add(new TrainerDto
            {
                Id = s.Id!.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Active = s.Active,
                IsAppointmentInstructor = s.AppointmentInstructor,
                IsClassInstructor = s.ClassTeacher,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
            });
        }

        return response;
    }
}
