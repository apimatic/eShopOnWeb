using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public partial class StudioService
{
    private const int MaxClassRangeDays = 62;
    private const int MaxSlotRangeDays = 31;

    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;

    public StudioService(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings,
        ILogger<StudioService> logger, AppIdentityDbContext db, UserManager<ApplicationUser> users)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
        _logger = logger;
        _db = db;
        _users = users;
    }

    private static DateTimeOffset DateParam(DateTime date) => new(date.Date.AddHours(12), TimeSpan.Zero);

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, not started, with room left.</summary>
    /// <remarks>
    /// The studio sends class times as the site's local clock reading with no offset, and the SDK stamps them
    /// with whatever offset suits it, so only the clock reading (<c>.DateTime</c>) is trusted here.
    /// </remarks>
    private static bool Attendable(Class c, DateTime siteNow) =>
        c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue
        && c.Active != false && c.IsCanceled != true && c.IsAvailable != false
        && c.StartDateTime.Value.DateTime > siteNow
        && !(c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity)
        && !(c.WebCapacity.HasValue && c.WebBooked.HasValue && c.WebBooked >= c.WebCapacity);

    private static StudioClassDto ToDto(Class c, Func<DateTime, TimeSpan> zone) => new(
        c.Id!.Value, c.ClassDescription?.Name, At(zone, c.StartDateTime!.Value.DateTime), At(zone, c.EndDateTime!.Value.DateTime),
        c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name,
        c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null);

    public async Task<StudioClassListResponse> ListClassesAsync(DateTime? from, DateTime? to, CancellationToken caller)
    {
        using var cts = Begin(caller);
        var ct = cts.Token;
        var siteToday = (await SiteNowAsync(ct)).Date;
        var start = (from ?? siteToday).Date;
        var end = (to ?? (from.HasValue ? start.AddDays(7) : siteToday.AddDays(7))).Date;
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        if ((end - start).TotalDays > MaxClassRangeDays)
        {
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");
        }

        var (classes, partial) = await ReadAll<Class>(async (limit, offset) =>
        {
            var r = await Call(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                RequestStartDateTime = DateParam(start),
                RequestEndDateTime = DateParam(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, ct), ct);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var zone = await SiteOffsetAsync(ct);
        var now = await SiteNowAsync(ct);
        var list = classes
            .Where(c => Attendable(c, now))
            // the studio filters by date only and in its own way; keep exactly the requested site days
            .Where(c => c.StartDateTime!.Value.DateTime.Date >= start && c.StartDateTime.Value.DateTime.Date <= end)
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, zone))
            .ToList();
        if (partial)
        {
            _logger.LogWarning("Class list cut short at {Count} classes", classes.Count);
        }

        return new StudioClassListResponse(list, partial);
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateTime? from, DateTime? to, CancellationToken caller)
    {
        if (sessionTypeId is null)
        {
            throw new StudioException(400, "'sessionTypeId' is required.");
        }

        if (from is null || to is null)
        {
            throw new StudioException(400, "'from' and 'to' are required.");
        }

        var start = from.Value.Date;
        var end = to.Value.Date;
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        if ((end - start).TotalDays > MaxSlotRangeDays)
        {
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");
        }

        using var cts = Begin(caller);
        var ct = cts.Token;
        var type = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
        {
            throw new StudioException(404, "The studio does not offer that session type.");
        }

        if (type.DefaultTimeLength is not > 0)
        {
            throw new StudioException(422, "That session type has no set length, so its times cannot be listed.");
        }

        var (times, partial) = await ActiveTimesAsync(sessionTypeId.Value, ct);

        var zone = await SiteOffsetAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in times.Distinct().OrderBy(x => x))
            {
                var local = day + t;
                var startAt = At(zone, local);
                if (startAt <= now)
                {
                    continue;
                }

                slots.Add(new StudioSlotDto(startAt, At(zone, local.AddMinutes(type.DefaultTimeLength!.Value))));
            }
        }

        return new StudioSlotListResponse(sessionTypeId.Value, slots, partial);
    }

    /// <summary>Start increments the studio gives a session type (not trainer availability).</summary>
    private async Task<(List<TimeSpan> times, bool partial)> ActiveTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await Call(t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLimit = PageSize,
        }, null, ct), ct);

        var texts = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? response.ActiveSessionTimes;
        var partial = response.SessionTypeActiveSessionTimes is null
                      && response.PaginationResponse?.TotalResults > (texts?.Count ?? 0);
        var times = new List<TimeSpan>();
        foreach (var text in texts ?? [])
        {
            if (TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
            {
                times.Add(t);
            }
            else
            {
                _logger.LogWarning("Unreadable session time {Time}", text);
            }
        }

        return (times, partial);
    }

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken caller)
    {
        using var cts = Begin(caller);
        var ct = cts.Token;
        var (staff, partial) = await ReadAll<Staff>(async (limit, offset) =>
        {
            var r = await Call(t => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, null, ct), ct);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);

        var trainers = staff.Where(s => s.Id.HasValue).Select(s => new StudioTrainerDto(
            s.Id!.Value, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new StudioTrainerListResponse(trainers, partial);
    }
}
