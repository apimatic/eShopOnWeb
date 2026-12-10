using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features. Reads (classes, session times, trainers) live here; bookings and cancellations are in
/// <c>StudioService.Bookings.cs</c>.
/// </summary>
public sealed partial class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 30;
    private const int MaxSlots = 5000;
    private static readonly TimeSpan PendingTakeover = TimeSpan.FromMinutes(2);

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, SiteClock clock, AppIdentityDbContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    /// <summary>
    /// The time one request may spend on Mindbody (<see cref="Work"/>), and a longer one for settling an
    /// unknown outcome afterwards (<see cref="Settle"/>). Both end if the caller goes away.
    /// </summary>
    public sealed class Deadlines : IDisposable
    {
        private readonly CancellationTokenSource _work;
        private readonly CancellationTokenSource _settle;

        private Deadlines(CancellationToken caller)
        {
            _work = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _work.CancelAfter(TimeSpan.FromSeconds(20));
            _settle = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _settle.CancelAfter(TimeSpan.FromSeconds(35));
        }

        public static Deadlines Start(CancellationToken caller) => new(caller);
        public CancellationToken Work => _work.Token;
        public CancellationToken Settle => _settle.Token;

        public void Dispose()
        {
            _work.Dispose();
            _settle.Dispose();
        }
    }

    // ------------------------------------------------------------------ users

    public async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user could not be found.");
    }

    // ---------------------------------------------------------------- classes

    public async Task<StudioClassListResponse> ListClassesAsync(ApplicationUser user, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        using var d = Deadlines.Start(ct);
        var zone = await _clock.ZoneAsync(d.Work);
        var today = DateOnly.FromDateTime(SiteClock.SiteToday(zone));
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");

        var mapping = await _db.StudioClientMappings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == user.Id && m.State == StudioStates.Linked, d.Settle);
        var clientId = mapping?.MindbodyClientId;

        var (classes, complete) = await Walk<MindbodyPublicApi.Models.Class>((offset, limit) => FetchClasses(start, end, clientId, offset, limit, zone, d.Work), d.Work);

        var nowSite = SiteClock.ToSite(DateTimeOffset.UtcNow, zone);
        var windowStart = SiteClock.FromSiteWallClock(start.ToDateTime(TimeOnly.MinValue), zone);
        var windowEnd = SiteClock.FromSiteWallClock(end.ToDateTime(TimeOnly.MinValue), zone).AddDays(1);

        var items = classes
            .Where(c => c.StartDateTime is not null && c.EndDateTime is not null)
            .Select(c => (Class: c, Start: SiteClock.FromSiteWallClock(c.StartDateTime!.Value.DateTime, zone)))
            .Where(x => x.Start >= windowStart && x.Start < windowEnd && AttendableReason(x.Class, x.Start, nowSite) is null)
            .OrderBy(x => x.Start)
            .Select(x => ToClassDto(x.Class, zone))
            .ToList();

        return new StudioClassListResponse(start, end, items, Truncated: !complete);
    }

    private async Task<(IReadOnlyList<MindbodyPublicApi.Models.Class>?, PaginationResponse?)> FetchClasses(DateOnly start, DateOnly end, string? clientId, int offset, int limit, TimeZoneInfo zone, CancellationToken ct)
    {
        var response = await _gateway.Read(call => call.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestStartDateTime = Day(start, zone),
                RequestEndDateTime = Day(end, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, call.Options, call.Ct), ct);
        return (response.Classes, response.PaginationResponse);
    }

    /// <summary>Why a shopper cannot attend a class; null when they can.</summary>
    internal static string? AttendableReason(MindbodyPublicApi.Models.Class c, DateTimeOffset start, DateTimeOffset nowSite)
    {
        if (c.IsCanceled == true) return "That class has been cancelled.";
        if (c.Active == false) return "That class is not open for booking.";
        if (c.WebCapacity == 0) return "That class cannot be booked online.";
        if (start <= nowSite) return "That class has already started.";
        if (IsFull(c)) return "That class is full.";
        return null;
    }

    private static bool IsFull(MindbodyPublicApi.Models.Class c) =>
        (c.MaxCapacity is int max && (c.TotalBooked ?? 0) >= max)
        || (c.WebCapacity is int web && (c.WebBooked ?? 0) >= web);

    private static StudioClassDto ToClassDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone)
    {
        var start = SiteClock.FromSiteWallClock(c.StartDateTime!.Value.DateTime, zone);
        var end = SiteClock.FromSiteWallClock(c.EndDateTime!.Value.DateTime, zone);
        int? left = c.WebCapacity is int web ? Math.Max(0, web - (c.WebBooked ?? 0)) : null;
        var trainer = c.Staff;
        return new StudioClassDto(
            c.Id ?? 0,
            c.ClassDescription?.Name,
            c.ClassDescription?.Description,
            start,
            end,
            c.Location?.Id,
            c.Location?.Name,
            trainer?.Id,
            trainer?.DisplayName ?? trainer?.Name,
            left,
            c.IsWaitlistAvailable == true);
    }

    /// <summary>Finds one class in the timetable by id.</summary>
    private async Task<MindbodyPublicApi.Models.Class?> FindClassAsync(int classId, int pastDays, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(SiteClock.SiteToday(zone));
        var response = await _gateway.Read(call => call.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestClassIds = [classId],
                RequestStartDateTime = Day(today.AddDays(-pastDays), zone),
                RequestEndDateTime = Day(today.AddDays(366), zone),
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
            }, call.Options, call.Ct), ct);
        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ---------------------------------------------------------------- session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' are required (yyyy-MM-dd).");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");

        using var d = Deadlines.Start(ct);
        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, d.Work);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : throw new StudioException(422, "That session type has no set length, so its end times cannot be given.");
        var zone = await _clock.ZoneAsync(d.Work);
        var grid = await StartGridAsync(sessionTypeId.Value, d.Work);

        var slots = new List<StudioSlotDto>();
        DateOnly? nextFrom = null;
        var day = from.Value;
        while (day <= to.Value)
        {
            if (slots.Count > 0 && slots.Count + grid.Count > MaxSlots)
            {
                nextFrom = day;
                break;
            }
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                if (zone.IsInvalidTime(wall)) continue; // skipped by a clock change
                var start = SiteClock.FromSiteWallClock(wall, zone);
                slots.Add(new StudioSlotDto(start, SiteClock.ToSite(start.AddMinutes(length), zone)));
            }
            if (day == DateOnly.MaxValue) break;
            day = day.AddDays(1);
        }

        return new StudioSlotListResponse(sessionTypeId.Value, from.Value, to.Value, slots, nextFrom is not null, nextFrom);
    }

    /// <summary>The one-to-one session type, which must be one the studio offers.</summary>
    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, complete) = await Walk<SessionType>(async (offset, limit) =>
        {
            var response = await _gateway.Read(call => call.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = call.SiteId,
                    Authorization = call.Token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, call.Options, call.Ct), ct);
            return (response.SessionTypes, response.PaginationResponse);
        }, ct);

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
        {
            if (!complete) throw new StudioException(503, "The studio's session types could not be read in full; try again.");
            throw new StudioException(404, "The studio does not offer that session type.");
        }
        if (type.Type != Type1.Appointment)
            throw new StudioException(422, "That session type is not a one-to-one session.");
        return type;
    }

    /// <summary>The times of day a session of this type can start, whether or not a trainer is free.</summary>
    private async Task<IReadOnlyList<TimeSpan>> StartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var first = await _gateway.Read(call => call.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = call.SiteId,
                Authorization = call.Token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLimit = PageSize,
            }, call.Options, call.Ct), ct);

        IReadOnlyList<string>? raw = first.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (raw is null)
        {
            var (all, complete) = await Walk<string>(async (offset, limit) =>
            {
                var page = await _gateway.Read(call => call.Client.AppointmentApi.GetActiveSessionTimes(
                    new GetActiveSessionTimesOperationRequest
                    {
                        SiteId = call.SiteId,
                        Authorization = call.Token,
                        RequestSessionTypeIds = [sessionTypeId],
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, call.Options, call.Ct), ct);
                return (page.ActiveSessionTimes, page.PaginationResponse);
            }, ct);
            if (!complete) throw new StudioException(503, "The studio's session times could not be read in full; try again.");
            raw = all;
        }

        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                times.Add(t);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(dt.TimeOfDay);
            else
                _logger.LogWarning("Unreadable session time from the studio system was skipped.");
        }
        return times.ToList();
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        using var d = Deadlines.Start(ct);
        var (staff, complete) = await Walk<Staff>(async (offset, limit) =>
        {
            var response = await _gateway.Read(call => call.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest
                {
                    SiteId = call.SiteId,
                    Authorization = call.Token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, call.Options, call.Ct), d.Work);
            return (response.StaffMembers, response.PaginationResponse);
        }, d.Work, maxPages: 60);

        var trainers = staff
            .Where(s => s.Id is not null && s.Active != false && (s.AppointmentInstructor == true || s.ClassTeacher == true))
            .Select(s => new StudioTrainerDto(s.Id!.Value, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country))
            .OrderBy(t => t.LastName).ThenBy(t => t.FirstName)
            .ToList();
        return new StudioTrainerListResponse(trainers, complete ? trainers.Count : null, Truncated: !complete);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A calendar date as the studio's midnight. Mindbody reads a date carrying an offset in the site's zone, so a UTC midnight would name the previous day.</summary>
    internal static DateTimeOffset Day(DateOnly date, TimeZoneInfo zone) => SiteClock.FromSiteWallClock(date.ToDateTime(TimeOnly.MinValue), zone);

    /// <summary>Reads every page of a Mindbody list; <c>complete</c> is false when the page cap stopped the walk.</summary>
    private static async Task<(List<T> Items, bool Complete)> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct, int maxPages = MaxPages)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, pagination) = await fetch(offset, PageSize);
            var got = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += got;
            if (got == 0) return (all, true);
            if (pagination?.TotalResults is int total) { if (offset >= total) return (all, true); }
            else if (got < PageSize) return (all, true);
        }
        return (all, false);
    }
}
