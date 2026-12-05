using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    /// <summary>What a shopper waits for at most: every call, claim wait and reconciliation lives inside it.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private const int MaxClassDays = 366;
    private const int MaxSlotDays = 3660;
    private const int MaxSlots = 200_000;
    private const int PageSize = 100;
    private const int MaxPages = 50;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioClients _clients;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, SiteClock clock, StudioClients clients, CatalogContext db,
        UserManager<ApplicationUser> users, TimeProvider time, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _clients = clients;
        _db = db;
        _users = users;
        _time = time;
        _logger = logger;
    }

    /// <summary>Runs one request inside the total budget, linked to the caller's own cancellation.</summary>
    public async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(409, "in_progress", "The studio took too long to answer; the request is still being processed. Try again in a moment.");
        }
    }

    // ---- shared reads -----------------------------------------------------------------------------------------------

    private static async Task<(List<T> Items, bool Truncated)> PageAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(PageSize, offset);
            var n = items?.Count ?? 0;
            if (n > 0) all.AddRange(items!);
            offset += n;
            if (n == 0 || (total is not null && offset >= total) || (total is null && n < PageSize)) return (all, false);
        }
        return (all, true);
    }

    private static bool IsFull(Class c, bool online)
        => (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity)
           || (online && c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity);

    /// <summary>What a shopper may attend: not cancelled, active, available, open for online booking, not over.</summary>
    private static bool IsAttendable(Class c, DateTime nowWall)
        => c.Id is not null
           && c.IsCanceled != true
           && c.Active != false
           && c.IsAvailable != false
           && c.WebCapacity != 0
           && c.StartDateTime is not null
           && SiteClock.Wall(c.StartDateTime.Value) > nowWall
           && (!IsFull(c, true) || c.IsWaitlistAvailable == true);

    private async Task<(List<Class> Classes, bool Truncated)> ReadClassesAsync(
        DateOnly from, DateOnly to, bool shopperView, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var result = new List<Class>();
        var truncated = false;
        var zone = await _clock.GetZoneAsync(ct);
        // 31-day windows keep every call inside any date-range limit Mindbody may apply.
        for (var start = from; start <= to; start = start.AddDays(31))
        {
            var end = start.AddDays(30) < to ? start.AddDays(30) : to;
            var (items, cut) = await PageAsync<Class>(async (limit, offset) =>
            {
                var response = await _gateway.ReadAsync((site, token) => _gateway.Api.ClassApi.GetClasses(
                    new GetClassesOperationRequest
                    {
                        SiteId = site,
                        Authorization = token,
                        RequestStartDateTime = SiteClock.DayParam(start, zone),
                        RequestEndDateTime = SiteClock.DayParam(end, zone),
                        RequestHideCanceledClasses = shopperView ? true : null,
                        RequestSchedulingWindow = shopperView ? true : null,
                        RequestClassIds = ids,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, cancellationToken: ct), ct);
                return (response.Classes, response.PaginationResponse?.TotalResults);
            });
            result.AddRange(items);
            truncated |= cut;
        }
        return (result, truncated);
    }

    private static DateOnly ParseDay(string? value, DateOnly fallback, TimeZoneInfo zone, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
        throw new StudioException(400, "invalid_date", $"'{name}' must be a date such as 2026-12-31.");
    }

    // ---- 1. classes -------------------------------------------------------------------------------------------------

    public async Task<ClassListResult> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var nowWall = await _clock.NowAsync(ct);
        var today = DateOnly.FromDateTime(nowWall);
        var fromDay = ParseDay(from, today, zone, "from");
        var toDay = ParseDay(to, fromDay.AddDays(7), zone, "to");
        if (toDay < fromDay) throw new StudioException(400, "invalid_range", "'from' must not be after 'to'.");
        if (toDay.DayNumber - fromDay.DayNumber >= MaxClassDays)
            throw new StudioException(400, "range_too_long", $"The range may span at most {MaxClassDays} days.");

        var (classes, truncated) = await ReadClassesAsync(fromDay, toDay, true, null, ct);
        var items = classes
            .Where(c => IsAttendable(c, nowWall))
            .Select(c => (Class: c, Start: SiteClock.Wall(c.StartDateTime!.Value)))
            .Where(x => DateOnly.FromDateTime(x.Start) >= fromDay && DateOnly.FromDateTime(x.Start) <= toDay)
            .OrderBy(x => x.Start).ThenBy(x => x.Class.Id)
            .DistinctBy(x => x.Class.Id)
            .Select(x => ToItem(x.Class, zone))
            .ToList();
        return new ClassListResult(fromDay.ToString("yyyy-MM-dd"), toDay.ToString("yyyy-MM-dd"), items, truncated,
            truncated ? "The studio has more classes in this range than could be read; narrow the dates." : null);
    }

    private static ClassItem ToItem(Class c, TimeZoneInfo zone)
    {
        var start = SiteClock.Wall(c.StartDateTime!.Value);
        var end = c.EndDateTime is { } e ? SiteClock.Wall(e) : start;
        return new ClassItem(c.Id!.Value, c.ClassDescription?.Name, SiteClock.Format(start, zone), SiteClock.Format(end, zone),
            c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, IsFull(c, true), c.IsWaitlistAvailable == true);
    }

    // ---- 2. session times -------------------------------------------------------------------------------------------

    private async Task<SessionType> RequireSessionTypeAsync(int id, CancellationToken ct)
    {
        var (types, truncated) = await PageAsync<SessionType>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                    { SiteId = site, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset },
                cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var type = types.FirstOrDefault(t => t.Id == id);
        if (type is null && truncated)
            throw new StudioException(424, "studio_incomplete", "The studio's session types could not be read completely.");
        if (type is null || !(type.Type?.Value is "Appointment" or "All"))
            throw new StudioException(404, "session_type_not_found", "That is not a one-to-one session type the studio offers online.");
        return type;
    }

    public async Task<SlotListResult> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "missing_session_type", "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw new StudioException(400, "missing_dates", "'from' and 'to' are required.");
        var zone = await _clock.GetZoneAsync(ct);
        var fromDay = ParseDay(from, default, zone, "from");
        var toDay = ParseDay(to, default, zone, "to");
        if (toDay < fromDay) throw new StudioException(400, "invalid_range", "'from' must not be after 'to'.");
        if (toDay.DayNumber - fromDay.DayNumber >= MaxSlotDays)
            throw new StudioException(400, "range_too_long", $"The range may span at most {MaxSlotDays} days.");

        var type = await RequireSessionTypeAsync(sessionTypeId.Value, ct);
        if (type.DefaultTimeLength is not > 0)
            throw new StudioException(422, "session_type_has_no_length", "That session type has no fixed length, so it has no session times.");
        var grid = await ReadGridAsync(type.Id!.Value, ct);

        var items = new List<SlotItem>();
        var truncated = false;
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength.Value);
        for (var day = fromDay; day <= toDay && !truncated; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var start = day.ToDateTime(time);
                if (zone.IsInvalidTime(start)) continue; // does not exist on a daylight-saving change day
                if (items.Count >= MaxSlots) { truncated = true; break; }
                items.Add(new SlotItem(SiteClock.Format(start, zone), SiteClock.Format(start + length, zone)));
            }
        }
        return new SlotListResult(type.Id!.Value, type.Name, type.DefaultTimeLength.Value, fromDay.ToString("yyyy-MM-dd"),
            toDay.ToString("yyyy-MM-dd"), items, truncated, truncated ? $"Stopped after {MaxSlots} session times; narrow the dates." : null);
    }

    /// <summary>The times of day a session of this type can start (not tied to any trainer or any date).</summary>
    private async Task<List<TimeOnly>> ReadGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((site, token) => _gateway.Api.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
                { SiteId = site, Authorization = token, RequestSessionTypeIds = [sessionTypeId], RequestLimit = 1000 },
            cancellationToken: ct), ct);
        // the per-session-type list is complete; the merged list is paged
        var strings = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? response.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) times.Add(TimeOnly.FromDateTime(dto.DateTime));
            else _logger.LogWarning("Skipping an unreadable session time from the studio");
        }
        return times.ToList();
    }

    // ---- 5. trainers ------------------------------------------------------------------------------------------------

    public async Task<TrainerListResult> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await PageAsync<Staff>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.StaffApi.GetStaff(
                new GetStaffOperationRequest { SiteId = site, Authorization = token, RequestLimit = limit, RequestOffset = offset },
                cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var items = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new TrainerItem(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.WorkPhone,
                s.MobilePhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active,
                s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new TrainerListResult(items, truncated, truncated ? "More staff exist than could be read." : null);
    }

    // ---- identity ---------------------------------------------------------------------------------------------------

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(404, "shopper_not_found", "No such shopper.");
    }
}
