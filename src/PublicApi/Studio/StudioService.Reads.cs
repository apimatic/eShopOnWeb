using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private const int MaxRangeDays = 62;

    // ---- time helpers -------------------------------------------------------------------------

    /// <summary>
    /// Mindbody reports class and availability times as the studio's wall clock with no offset. The SDK reads an
    /// offset-less value as if it were in this host's zone, so only the wall-clock part is trustworthy: take it and
    /// attach the studio zone's offset for that moment.
    /// </summary>
    internal static DateTimeOffset AtSite(DateTimeOffset reported, TimeZoneInfo zone) => AtSite(reported.DateTime, zone);

    internal static DateTimeOffset AtSite(DateTime wallClock, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateOnly SiteToday(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    private static (DateOnly From, DateOnly To) ResolveRange(DateOnly? from, DateOnly? to, TimeZoneInfo zone)
    {
        var f = from ?? SiteToday(zone);
        var t = to ?? f.AddDays(7);
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
        return (f, t);
    }

    // ---- 1. classes ---------------------------------------------------------------------------

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            var zone = await _gateway.GetSiteZoneAsync(ct);
            var (f, t) = ResolveRange(from, to, zone);

            var (classes, truncated) = await _gateway.ReadAllAsync<Class>(async (token, offset, limit) =>
            {
                var r = await _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestStartDateTime = AtSite(f.ToDateTime(TimeOnly.MinValue), zone),
                    RequestEndDateTime = AtSite(t.ToDateTime(new TimeOnly(23, 59, 59)), zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            }, ct);

            var now = DateTimeOffset.UtcNow;
            var list = new List<StudioClassDto>();
            foreach (var c in classes)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                // Shoppers only see classes they can attend: shown to clients, not canceled, not over.
                if (c.Active != true || c.IsCanceled == true) continue;
                var start = AtSite(c.StartDateTime.Value, zone);
                var end = AtSite(c.EndDateTime.Value, zone);
                var day = DateOnly.FromDateTime(start.DateTime);
                if (day < f || day > t || end <= now) continue;
                list.Add(ToDto(c, start, end));
            }
            list.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
            return new StudioClassListResponse(f, t, list, truncated);
        });

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end)
    {
        int? spots = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null;
        // Only the trainer's name is shown to shoppers, never their contact details.
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
            c.Location?.Id, c.Location?.Name, trainer, start, end, spots);
    }

    // ---- 2. session times ---------------------------------------------------------------------

    public Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
            if (from is null || to is null) throw new StudioException(400, "'from' and 'to' are required.");
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.Value.DayNumber - from.Value.DayNumber > MaxRangeDays)
                throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");

            var zone = await _gateway.GetSiteZoneAsync(ct);
            var sessionType = await FindSessionTypeAsync(sessionTypeId.Value, ct);
            var length = sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60;

            var times = await GetStartTimesAsync(sessionTypeId.Value, ct);

            var slots = new List<StudioSlotDto>();
            for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            {
                foreach (var time in times)
                {
                    var wall = day.ToDateTime(time);
                    // A wall-clock time skipped by the spring-forward change does not exist: no slot there.
                    if (zone.IsInvalidTime(wall)) continue;
                    var start = AtSite(wall, zone);
                    slots.Add(new StudioSlotDto(start, start.AddMinutes(length)));
                }
            }
            return new StudioSlotListResponse(sessionTypeId.Value, sessionType.Name, slots);
        });

    /// <summary>The session type, only when it is an appointment (one-to-one) type.</summary>
    private async Task<SessionType> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated) = await _gateway.ReadAllAsync<SessionType>(async (token, offset, limit) =>
        {
            var r = await _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

        var found = types.FirstOrDefault(s => s.Id == sessionTypeId && s.Type == MindbodyPublicApi.Models.Enums.Type1.Appointment);
        if (found is null)
        {
            if (truncated) throw new StudioException(503, "The studio's session types could not be read in full; try again.");
            throw new StudioException(404, $"Session type {sessionTypeId} is not offered for booking.");
        }
        return found;
    }

    /// <summary>Times of day a session of this type can start, whether or not a trainer is free.</summary>
    private async Task<List<TimeOnly>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.CallAsync(token => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        // The per-session-type list is complete; the top-level merged list is paged and is not used.
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(e => e.SessionTypeId == sessionTypeId);
        var result = new List<TimeOnly>();
        foreach (var s in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) result.Add(t);
            else _logger.LogWarning("Ignoring unreadable session time {Value}", s);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ---- 5. trainers --------------------------------------------------------------------------

    public Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            var (staff, truncated) = await _gateway.ReadAllAsync<Staff>(async (token, offset, limit) =>
            {
                var r = await _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestIncludeInactive = includeInactive,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }, ct);

            var trainers = staff
                .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
                .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.MobilePhone,
                    s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
                    s.ClassTeacher, s.AppointmentInstructor))
                .ToList();
            return new StudioTrainerListResponse(trainers, truncated);
        });
}
