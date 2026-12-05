using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every public method runs under the call budget and answers a <see cref="StudioException"/> on refusal.</summary>
public partial class StudioService
{
    private const int MaxRangeDays = 31;
    private const int LookupHorizonDays = 120;
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollBudget = TimeSpan.FromSeconds(35);

    private readonly MindbodyGateway _gateway;
    private readonly StudioClock _clock;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(
        MindbodyGateway gateway,
        StudioClock clock,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private string Site => _gateway.SiteId;

    /// <summary>The one boundary: budget, then SDK failures into the caller's status.</summary>
    public Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
        _gateway.Bounded(async token =>
        {
            try
            {
                return await work(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw _gateway.Translate(ex);
            }
        }, ct);

    // ---------------------------------------------------------------- 1. classes

    public Task<ClassListResult> ListClasses(string? from, string? to, CancellationToken ct) => Run(async token =>
    {
        var givenFrom = from is null ? (DateOnly?)null : ParseDay(from, nameof(from));
        var givenTo = to is null ? (DateOnly?)null : ParseDay(to, nameof(to));
        if (givenFrom is not null && givenTo is not null) ValidateRange(givenFrom.Value, givenTo.Value);
        var zone = await _clock.ZoneAsync(token);
        var today = StudioClock.Today(zone);
        DateOnly start, end;
        if (givenFrom is null && givenTo is null)
        {
            start = today;
            end = today.AddDays(7);
        }
        else
        {
            start = givenFrom ?? today;
            end = givenTo ?? start;
        }

        ValidateRange(start, end);
        var (classes, complete) = await _gateway.WithStaffToken(
            t => ClassesAsync(t, start.AddDays(-1), end.AddDays(1), null, true, token), token);
        var now = StudioClock.Now(zone);
        var list = new List<ClassDto>();
        foreach (var c in classes)
        {
            if (!TryAnchor(c, zone, out var s, out var e)) continue;
            var day = StudioClock.DayOf(s);
            if (day < start || day > end) continue;
            if (!CanAttend(c, e, now)) continue;
            list.Add(ToDto(c, s, e));
        }

        return new ClassListResult(list.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(), complete);
    }, ct);

    private static bool CanAttend(Class c, DateTimeOffset siteEnd, DateTimeOffset now) =>
        c.Id is not null
        && c.Active != false
        && c.IsCanceled != true
        && c.ClassDescription?.Active != false
        && c.IsAvailable != false
        && siteEnd > now;

    private static bool TryAnchor(Class c, TimeZoneInfo zone, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.StartDateTime is null || c.EndDateTime is null) return false;
        start = StudioClock.ToSite(c.StartDateTime.Value, zone);
        end = StudioClock.ToSite(c.EndDateTime.Value, zone);
        return true;
    }

    private static ClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e) => new(
        c.Id!.Value,
        c.ClassDescription?.Name ?? "Class",
        c.Location?.Id,
        c.Location?.Name,
        s,
        e,
        c.MaxCapacity is null ? null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)),
        c.Staff?.DisplayName ?? c.Staff?.Name);

    private async Task<(List<Class> Items, bool Complete)> ClassesAsync(
        string token, DateOnly start, DateOnly end, IReadOnlyList<int>? ids, bool? schedulingWindow, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var from = StudioClock.AtSite(start, TimeSpan.FromHours(12), zone);
        var to = StudioClock.AtSite(end, TimeSpan.FromHours(12), zone);
        return await MindbodyGateway.WalkAsync<Class>(async (limit, offset) =>
        {
            var r = await _gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    SiteId = Site,
                    Authorization = token,
                    RequestStartDateTime = from,
                    RequestEndDateTime = to,
                    RequestClassIds = ids,
                    RequestSchedulingWindow = schedulingWindow,
                    RequestLimit = limit,
                    RequestOffset = offset,
                },
                null,
                ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    // ---------------------------------------------------------------- 2. session times

    public Task<SlotListResult> ListSlots(int sessionTypeId, string? from, string? to, CancellationToken ct) => Run(async token =>
    {
        if (sessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (from is null || to is null) throw StudioException.BadRequest("from and to dates are required.");
        var start = ParseDay(from, nameof(from));
        var end = ParseDay(to, nameof(to));
        ValidateRange(start, end);
        var zone = await _clock.ZoneAsync(token);
        var (sessionTypes, stComplete) = await _gateway.WithStaffToken(t => SessionTypesAsync(t, token), token);
        var sessionType = sessionTypes.FirstOrDefault(s => s.Id == sessionTypeId);
        if (sessionType is null)
        {
            if (!stComplete) throw StudioException.Unavailable("The studio's session types could not be read in full. Try again.");
            throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        }

        var times = await _gateway.WithStaffToken(t => ActiveTimesAsync(t, sessionTypeId, token), token);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);
        var slots = new List<SlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var s = StudioClock.AtSite(day, tod, zone);
                slots.Add(new SlotDto(s, s.Add(length)));
            }
        }

        return new SlotListResult(sessionTypeId, slots);
    }, ct);

    private async Task<List<TimeSpan>> ActiveTimesAsync(string token, int sessionTypeId, CancellationToken ct)
    {
        var strings = new List<string>();
        var r = await _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            },
            null,
            ct);
        var perType = r.SessionTypeActiveSessionTimes?.Where(x => x.SessionTypeId == sessionTypeId).SelectMany(x => x.ActiveSessionTimes ?? []).ToList();
        if (perType is { Count: > 0 })
        {
            strings.AddRange(perType);
        }
        else
        {
            // the unpaged per-type list was empty: fall back to the paged flat list, walked to its end
            var (items, complete) = await MindbodyGateway.WalkAsync<string>(async (limit, offset) =>
            {
                var p = await _gateway.Client.AppointmentApi.GetActiveSessionTimes(
                    new GetActiveSessionTimesOperationRequest
                    {
                        SiteId = Site,
                        Authorization = token,
                        RequestSessionTypeIds = [sessionTypeId],
                        RequestLimit = limit,
                        RequestOffset = offset,
                    },
                    null,
                    ct);
                return (p.ActiveSessionTimes, p.PaginationResponse?.TotalResults);
            });
            if (!complete) throw StudioException.Unavailable("The session times could not be read in full. Try again.");
            strings.AddRange(items);
        }

        return strings
            .Select(s => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? (TimeSpan?)d.TimeOfDay : null)
            .Where(t => t is not null)
            .Select(t => t!.Value)
            .Distinct()
            .OrderBy(t => t)
            .ToList();
    }

    private async Task<(List<SessionType> Items, bool Complete)> SessionTypesAsync(string token, CancellationToken ct) =>
        await MindbodyGateway.WalkAsync<SessionType>(async (limit, offset) =>
        {
            var r = await _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = Site,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                },
                null,
                ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- 5. trainers

    public Task<TrainerListResult> ListTrainers(CancellationToken ct) => Run(async token =>
    {
        var (staff, complete) = await _gateway.WithStaffToken(
            t => MindbodyGateway.WalkAsync<Staff>(async (limit, offset) =>
            {
                var r = await _gateway.Client.StaffApi.GetStaff(
                    new GetStaffOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    },
                    null,
                    token);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }),
            token);
        var trainers = staff.Select(s => new TrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        return new TrainerListResult(trainers, complete);
    }, ct);

    // ---------------------------------------------------------------- helpers

    private static DateOnly ParseDay(string value, string name)
    {
        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (text.Length > 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        throw StudioException.BadRequest($"'{name}' must be a date like 2026-01-31.");
    }

    private static void ValidateRange(DateOnly start, DateOnly end)
    {
        if (start > end) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (end.DayNumber - start.DayNumber >= MaxRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");
    }

    private async Task<ApplicationUser> ResolveUser(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(HttpStatusCode.Unauthorized, "Sign in to use studio bookings.");
        var user = await _users.FindByNameAsync(name);
        return user ?? throw new StudioException(HttpStatusCode.Unauthorized, "Your account was not found.");
    }

    private static string DeterministicClientId(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-studio-client:" + userId));
        return "es" + Convert.ToHexString(hash)[..20].ToLowerInvariant();
    }
}
