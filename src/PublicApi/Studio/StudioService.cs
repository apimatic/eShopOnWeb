using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings on top of Mindbody. Every public method is bounded by one total budget so the mobile app,
/// which resends when it gets no answer in time, always gets an answer.
/// </summary>
public partial class StudioService
{
    /// <summary>Total time one request may take.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    /// <summary>Extra time to settle the outcome of a write after the budget ran out.</summary>
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(8);
    /// <summary>A claim older than this whose owner never finished is taken over (the owner died or lost its answer).</summary>
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    /// <summary>How long a request waits for another request's claim on the same thing to finish.</summary>
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(10);

    public const int MaxClassRangeDays = 366;
    public const int MaxSlotRangeDays = 1000;
    private const int ClassWindowDays = 31;
    private const string UNAVAILABLE = "The studio is temporarily unavailable, try again later.";

    private readonly CatalogContext _db;
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly SiteTimeService _time;
    private readonly StudioReferenceData _refs;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StudioService> _logger;
    private CancellationToken _aborted;

    public StudioService(CatalogContext db, MindbodyPublicApiClient client, MindbodyGateway gateway,
        SiteTimeService time, StudioReferenceData refs, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StudioService> logger)
    {
        _db = db;
        _client = client;
        _gateway = gateway;
        _time = time;
        _refs = refs;
        _settings = settings;
        _logger = logger;
    }

    private string Site => _settings.CurrentValue.SiteId!;

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs <paramref name="work"/> inside the total budget and turns provider failures into answers.</summary>
    private async Task<T> Bounded<T>(CancellationToken aborted, Func<CancellationToken, Task<T>> work)
    {
        _aborted = aborted;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (ProviderRefusedException ex)
        {
            throw MapRefusal(ex);
        }
        catch (ProviderUnknownException ex)
        {
            throw StudioFailure.Unavailable(UNAVAILABLE, ex);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            throw StudioFailure.Unavailable("The studio took too long to answer, try again.");
        }
    }

    /// <summary>A provider 4xx nobody remedied: tell the caller why, with the status that says who can fix it.</summary>
    private static StudioFailure MapRefusal(ProviderRefusedException ex)
    {
        var reason = string.IsNullOrWhiteSpace(ex.ProviderMessage) ? "The studio refused the request." : ex.ProviderMessage!.Trim();
        var code = ex.Code ?? string.Empty;
        if (code.Contains("NotFound", StringComparison.OrdinalIgnoreCase) || ex.StatusCode == HttpStatusCode.NotFound)
            return StudioFailure.NotFound(reason);
        return ex.StatusCode switch
        {
            // Our credentials, our permissions or our quota: not something the shopper can fix.
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or (HttpStatusCode)429
                => StudioFailure.Unavailable(UNAVAILABLE, ex),
            HttpStatusCode.Conflict => StudioFailure.Conflict(reason),
            _ => StudioFailure.Invalid(reason),
        };
    }

    private Task<T> Call<T>(Func<string, CancellationToken, Task<T>> op, CancellationToken ct) => _gateway.CallAsync(op, ct);

    /// <summary>Token for settling a write whose outcome is unknown; survives the main budget running out.</summary>
    private CancellationTokenSource ReconcileSource()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_aborted);
        cts.CancelAfter(ReconcileBudget);
        return cts;
    }

    /// <summary>Re-reads provider state to settle a write. Ok=false when the re-read itself failed.</summary>
    private async Task<(bool Ok, T? Value)> SettleAsync<T>(Func<CancellationToken, Task<T?>> reread) where T : class
    {
        using var cts = ReconcileSource();
        try
        {
            return (true, await reread(cts.Token));
        }
        catch (Exception ex) when (ex is ProviderRefusedException or ProviderUnknownException or StudioFailure or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not settle the outcome of a studio write");
            return (false, null);
        }
    }

    private static string Key(string shopper) => shopper.Trim().ToLowerInvariant();

    private static string Hex(string text, int length)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..length];

    private DateTime NowUtc => _time.UtcNow.UtcDateTime;

    /// <summary>Insert-or-fail: the primary key refuses a second claim. False when someone else holds it.</summary>
    private async Task<bool> TryClaimAsync<T>(T claim, CancellationToken ct) where T : class
    {
        _db.Set<T>().Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseAsync<T>(T claim) where T : class
    {
        // Release even when the request budget is gone; a claim nobody releases blocks the shopper until it goes stale.
        using var cts = ReconcileSource();
        try
        {
            _db.Set<T>().Remove(claim);
            await _db.SaveChangesAsync(cts.Token);
        }
        catch (Exception ex) when (ex is DbUpdateException or OperationCanceledException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release a studio claim");
        }
    }

    private async Task SaveAsync()
    {
        using var cts = ReconcileSource();
        await _db.SaveChangesAsync(cts.Token);
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListDto> ListClassesAsync(string shopper, DateOnly? from, DateOnly? to, CancellationToken aborted)
        => Bounded(aborted, async ct =>
        {
            var zone = await _time.GetZoneAsync(ct);
            var today = _time.Today(zone);
            var fromDay = from ?? (to is null ? today : (to.Value < today ? to.Value : today));
            var toDay = to ?? (from is null ? today.AddDays(7) : from.Value.AddDays(7));
            if (toDay < fromDay)
                throw StudioFailure.Invalid("'to' must not be before 'from'.");
            if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxClassRangeDays)
                throw StudioFailure.Invalid($"The range may cover at most {MaxClassRangeDays} days.");

            var clientId = await FindClientIdAsync(shopper, ct);
            var now = _time.UtcNow;
            var result = new StudioClassListDto { From = fromDay, To = toDay, IsComplete = true };
            var seen = new HashSet<int>();

            for (var windowStart = fromDay; windowStart <= toDay; windowStart = windowStart.AddDays(ClassWindowDays))
            {
                var windowEnd = windowStart.AddDays(ClassWindowDays - 1) < toDay ? windowStart.AddDays(ClassWindowDays - 1) : toDay;
                var page = await Paging.WalkAsync<Class>(async (limit, offset) =>
                {
                    var r = await Call((token, c) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
                    {
                        SiteId = Site,
                        Authorization = token,
                        RequestStartDateTime = SiteTimeService.RequestDate(windowStart),
                        RequestEndDateTime = SiteTimeService.RequestDate(windowEnd),
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestClientId = clientId,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, cancellationToken: c), ct);
                    return (r.Classes, r.PaginationResponse?.TotalResults);
                }, ct);
                if (!page.IsComplete)
                    result.IsComplete = false;

                foreach (var c in page.Items)
                {
                    if (c.Id is not int id || c.StartDateTime is null || c.EndDateTime is null || !seen.Add(id))
                        continue;
                    var start = SiteTimeService.FromSiteLocal(c.StartDateTime.Value, zone);
                    var day = DateOnly.FromDateTime(start.DateTime);
                    if (day < fromDay || day > toDay || start <= now)
                        continue;
                    if (!IsAttendable(c, clientId is not null))
                        continue;
                    result.Classes.Add(ToDto(c, zone));
                }
            }

            result.Classes.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
            return result;
        });

    /// <summary>A class a shopper can attend: shown to clients, not canceled, bookable by this client, not full.</summary>
    private static bool IsAttendable(Class c, bool clientKnown)
        => c.Active == true
           && c.IsCanceled != true
           && (!clientKnown || c.IsAvailable != false)
           && !IsFull(c);

    private static bool IsFull(Class c) => c.MaxCapacity is int max && (c.TotalBooked ?? 0) >= max;

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var start = SiteTimeService.FromSiteLocal(c.StartDateTime!.Value, zone);
        var end = SiteTimeService.FromSiteLocal(c.EndDateTime!.Value, zone);
        return new StudioClassDto
        {
            Id = c.Id!.Value,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = start,
            EndTime = end,
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            TrainerId = c.Staff?.Id,
            TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = c.MaxCapacity is int max ? Math.Max(0, max - (c.TotalBooked ?? 0)) : null,
        };
    }

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken aborted)
        => Bounded(aborted, async ct =>
        {
            if (to < from)
                throw StudioFailure.Invalid("'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
                throw StudioFailure.Invalid($"The range may cover at most {MaxSlotRangeDays} days.");

            var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
            var zone = await _time.GetZoneAsync(ct);
            var grid = await GetStartGridAsync(sessionTypeId, ct);
            var length = SessionLength(type);

            var result = new StudioSlotListDto { SessionTypeId = sessionTypeId, SessionTypeName = type.Name, From = from, To = to };
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var time in grid)
                {
                    var wall = day.ToDateTime(time);
                    if (zone.IsInvalidTime(wall))
                        continue; // does not exist on the day the clocks spring forward
                    var start = SiteTimeService.FromWallClock(wall, zone);
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), zone);
                    result.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = end });
                }
            }
            return result;
        });

    private static int SessionLength(SessionType type)
        => type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value
           : type.StaffTimeLength is > 0 ? type.StaffTimeLength.Value
           : 60;

    /// <summary>The session type must be one the studio offers as a one-to-one session.</summary>
    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _refs.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
            throw StudioFailure.NotFound($"Unknown session type {sessionTypeId}.");
        if (type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
            throw StudioFailure.Invalid($"Session type {sessionTypeId} is not a one-to-one session.");
        return type;
    }

    /// <summary>The time-of-day grid a session of this type can start on, whether or not any trainer is free.</summary>
    private async Task<IReadOnlyList<TimeOnly>> GetStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Call((token, c) => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestSessionTypeIds = new[] { sessionTypeId },
        }, cancellationToken: c), ct);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var grid = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                _logger.LogError("Unreadable session start time from Mindbody: {Value}", text);
                throw StudioFailure.Unavailable(UNAVAILABLE);
            }
            grid.Add(t);
        }
        return grid.ToList();
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken aborted)
        => Bounded(aborted, async ct =>
        {
            var page = await Paging.WalkAsync<Staff>(async (limit, offset) =>
            {
                var r = await Call((token, c) => _client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = Site,
                    Authorization = token, // without the staff token the contact details come back blank
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }, ct);

            return new StudioTrainerListDto
            {
                TotalResults = page.TotalResults,
                IsComplete = page.IsComplete,
                Trainers = page.Items.Select(s => new StudioTrainerDto
                {
                    Id = s.Id,
                    Name = s.Name,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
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
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                    Active = s.Active,
                    ClassTeacher = s.ClassTeacher,
                    AppointmentInstructor = s.AppointmentInstructor,
                }).ToList(),
            };
        });

    // ------------------------------------------------------------------ shared reads

    private async Task<string?> FindClientIdAsync(string shopper, CancellationToken ct)
    {
        var key = Key(shopper);
        var claim = await _db.StudioClientClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperId == key, ct);
        return claim is { State: Microsoft.eShopWeb.ApplicationCore.Entities.Studio.StudioClientClaim.CREATED } ? claim.MindbodyClientId : null;
    }

    /// <summary>One class of the timetable by id, whatever its visibility; null when the timetable has no such class.</summary>
    private async Task<Class?> GetClassAsync(int classId, string? clientId, CancellationToken ct)
    {
        var zone = await _time.GetZoneAsync(ct);
        var today = _time.Today(zone);
        var r = await Call((token, c) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClassIds = new[] { classId },
            // A lookup by id still needs a date window; the class has to be one that has not started yet anyway.
            RequestStartDateTime = SiteTimeService.RequestDate(today.AddDays(-1)),
            RequestEndDateTime = SiteTimeService.RequestDate(today.AddDays(MaxClassRangeDays)),
            RequestClientId = clientId,
            RequestLimit = 10,
        }, cancellationToken: c), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }
}
