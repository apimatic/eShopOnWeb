using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using R = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Everything the studio endpoints do with Mindbody. This file holds the plumbing (deadline, error mapping,
/// site clock, cached studio lists) and the read features; bookings are in StudioService.Booking.cs.
/// </summary>
public partial class StudioService
{
    /// <summary>The whole budget for one request; below the mobile app's own timeout.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ListCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxRangeDays = 62;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly CatalogContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;
    private readonly UserManager<ApplicationUser> _users;

    public StudioService(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings,
        CatalogContext db, IMemoryCache cache, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _db = db;
        _cache = cache;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>One total deadline for the whole request, linked to the caller going away.</summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(503, "The studio did not answer in time; please retry.");
        }
    }

    /// <summary>
    /// Calls the SDK with the staff token. Reads are retried by the SDK; writes are never resent by it
    /// (<paramref name="write"/>), and a write whose outcome is unknown is surfaced for reconciliation.
    /// </summary>
    private async Task<T> Sdk<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, write ? NoRetry : null, ct);
            }
            catch (ApiException ex) when (attempt == 0 && (int)ex.StatusCode == 401)
            {
                // The studio did not accept the staff token (the request was not processed): refresh and go again.
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Refusal(ex);
            }
            catch (ResponseDeserializationException ex)
            {
                if (write && (int)ex.StatusCode is >= 200 and < 300) throw new StudioOutcomeUnknownException(ex);
                _logger.LogError("Unreadable studio response (HTTP {Status}) for {Target}", (int)ex.StatusCode, ex.TargetType.Name);
                throw new StudioException(503, "The studio returned an answer we could not process.", ex);
            }
            catch (ApiException ex)
            {
                throw new StudioException(503, "The studio could not process the request.", ex);
            }
            catch (SdkConnectionException ex)
            {
                if (write) throw new StudioOutcomeUnknownException(ex);
                _logger.LogWarning("Studio unreachable: {Error}", ex.GetType().Name);
                throw new StudioException(503, "The studio is temporarily unreachable; please retry.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError("Studio credentials rejected or missing");
                throw new StudioException(503, "The studio service is temporarily unavailable.", ex);
            }
        }
    }

    private StudioException Refusal(ApiException<RawError> ex)
    {
        var status = (int)ex.StatusCode;
        string? code = null, reason = null;
        try
        {
            var body = ex.Error.ReadAsJson<ApiErrorResponseModel>();
            reason = body?.Error?.Message;
            code = body?.Error?.Code;
        }
        catch (Exception)
        {
            // not JSON; keep the generic reason
        }

        _logger.LogWarning("Studio refused {Method} ({Status} {Code})", ex.Method, status, code);

        if (status is 401 or 403 or 429 or >= 500)
        {
            return new StudioException(503, "The studio service is temporarily unavailable.", ex);
        }

        reason = string.IsNullOrWhiteSpace(reason) ? "The studio refused the request." : reason;
        if (reason.Contains("pricing option", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("payment", StringComparison.OrdinalIgnoreCase))
        {
            return new StudioException(402, "Payment required: " + reason, ex);
        }

        return new StudioException(status is 404 ? 404 : status is 409 ? 409 : 400, reason, ex);
    }

    private string SiteId => _settings.SiteId!;

    // ---------------------------------------------------------------- site clock

    private async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:tz", out TimeZoneInfo? cached) && cached != null) return cached;

        var sites = await Sdk((token, opts, c) => _client.SiteApi.GetSites(
            new R.SiteApi.GetSitesOperationRequest { Authorization = token },
            new RequestOptions { Headers = [new HeaderParam("SiteId", SiteId)], MaxRetries = opts?.MaxRetries },
            c), ct);

        var id = sites.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo? zone = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }

        if (zone == null)
        {
            throw new StudioException(503, "The studio time zone is not available.");
        }

        _cache.Set("studio:tz", zone, ListCacheTtl);
        return zone;
    }

    /// <summary>
    /// Mindbody states class and availability times as the studio local wall clock; the SDK attaches an
    /// offset of its own to them, so only the wall-clock part is trusted and the studio's real offset is applied.
    /// </summary>
    private static DateTimeOffset AtStudio(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTime StudioNow(TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    /// <summary>
    /// A calendar day sent to Mindbody. The SDK always writes a DateTimeOffset as a UTC instant and Mindbody
    /// reads that instant in the studio zone, so the instant sent is the studio local midnight of the day.
    /// </summary>
    private static DateTimeOffset Day(TimeZoneInfo zone, DateOnly d) => AtStudio(zone, d.ToDateTime(TimeOnly.MinValue));

    /// <summary>
    /// A studio wall-clock time sent in a request body. The SDK writes the value as UTC, and Mindbody reads the
    /// digits of a body date-time as studio local time (verified in the sandbox: a booking sent as the true
    /// instant landed at the wrong hour), so the digits must be the wall clock itself.
    /// </summary>
    private static DateTimeOffset WallOnWire(TimeZoneInfo zone, DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    // ---------------------------------------------------------------- cached studio lists

    private async Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:sessiontypes", out IReadOnlyList<SessionType>? cached) && cached != null) return cached;

        var all = new List<SessionType>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(503, "The studio session types could not be read in full.");
            var offset = page * PageSize;
            var r = await Sdk((token, opts, c) => _client.SiteApi.GetSessionTypes(new R.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset
            }, opts, c), ct);
            var items = r.SessionTypes ?? [];
            all.AddRange(items);
            if (items.Count == 0 || LastPage(r.PaginationResponse, offset, items.Count)) break;
        }

        _cache.Set("studio:sessiontypes", (IReadOnlyList<SessionType>)all, ListCacheTtl);
        return all;
    }

    private async Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:locations", out IReadOnlyList<Location>? cached) && cached != null) return cached;

        var all = new List<Location>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw new StudioException(503, "The studio locations could not be read in full.");
            var offset = page * PageSize;
            var r = await Sdk((token, opts, c) => _client.SiteApi.GetLocations(new R.SiteApi.GetLocationsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset
            }, opts, c), ct);
            var items = r.Locations ?? [];
            all.AddRange(items);
            if (items.Count == 0 || LastPage(r.PaginationResponse, offset, items.Count)) break;
        }

        _cache.Set("studio:locations", (IReadOnlyList<Location>)all, ListCacheTtl);
        return all;
    }

    private async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out IReadOnlyList<string>? cached) && cached != null) return cached;

        var r = await Sdk((token, opts, c) => _client.ClientApi.GetClientReferralTypes(
            new R.ClientApi.GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, opts, c), ct);
        IReadOnlyList<string> list = r.ReferralTypes ?? [];
        _cache.Set("studio:referrals", list, ListCacheTtl);
        return list;
    }

    private static bool LastPage(PaginationResponse? p, int offset, int count) =>
        p?.TotalResults is int total ? offset + count >= total : count < PageSize;

    private static (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, DateTime studioNow, bool requireBoth)
    {
        if (requireBoth && (from == null || to == null))
            throw new StudioException(400, "Both 'from' and 'to' dates are required.");
        var f = from ?? DateOnly.FromDateTime(studioNow);
        var t = to ?? (from == null ? f.AddDays(7) : f);
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may span at most {MaxRangeDays} days.");
        return (f, t);
    }

    // ---------------------------------------------------------------- feature 1: classes

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var now = StudioNow(zone);
            var (f, t) = Range(from, to, now, requireBoth: false);
            var result = new StudioClassListResponse(Guid.NewGuid());

            var seen = new HashSet<int>();
            for (var page = 0; ; page++)
            {
                if (page >= MaxPages) { result.IsComplete = false; break; }
                var offset = page * PageSize;
                var r = await Sdk((token, opts, c) => _client.ClassApi.GetClasses(new R.ClassApi.GetClassesOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    RequestStartDateTime = Day(zone, f),
                    RequestEndDateTime = Day(zone, t.AddDays(1)),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset
                }, opts, c), ct);

                var items = r.Classes ?? [];
                result.TotalResults = r.PaginationResponse?.TotalResults;
                foreach (var k in items)
                {
                    if (k.Id is not int id || k.StartDateTime is null || k.EndDateTime is null) continue;
                    if (k.Active != true || k.IsCanceled == true || k.ClassDescription?.Active == false) continue;
                    // full and no waiting list: nobody can take a place in it
                    if (k.IsAvailable == false && k.IsWaitlistAvailable != true) continue;
                    var start = k.StartDateTime.Value.DateTime;
                    var end = k.EndDateTime.Value.DateTime;
                    var day = DateOnly.FromDateTime(start);
                    if (day < f || day > t || end <= now) continue;
                    if (!seen.Add(id)) continue;
                    result.Classes.Add(new StudioClassDto
                    {
                        Id = id,
                        Name = k.ClassDescription?.Name,
                        Description = k.ClassDescription?.Description,
                        StartTime = AtStudio(zone, start),
                        EndTime = AtStudio(zone, end),
                        LocationId = k.Location?.Id,
                        LocationName = k.Location?.Name,
                        TrainerName = k.Staff?.DisplayName ?? k.Staff?.Name,
                        MaxCapacity = k.MaxCapacity,
                        TotalBooked = k.TotalBooked,
                        IsWaitlistAvailable = k.IsWaitlistAvailable
                    });
                }

                if (items.Count == 0 || LastPage(r.PaginationResponse, offset, items.Count)) break;
            }

            result.Classes = result.Classes.OrderBy(c => c.StartTime).ToList();
            return result;
        }, requestAborted);

    // ---------------------------------------------------------------- feature 2: session times

    public Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var (f, t) = Range(from, to, StudioNow(zone), requireBoth: true);
            var type = await AppointmentTypeAsync(sessionTypeId, ct);
            var length = SessionLength(type);
            var starts = await GridAsync(sessionTypeId, ct);

            var result = new StudioSlotListResponse(Guid.NewGuid()) { SessionTypeId = sessionTypeId, SessionTypeName = type.Name };
            for (var d = f; d <= t; d = d.AddDays(1))
            {
                foreach (var s in starts)
                {
                    var wall = d.ToDateTime(s);
                    if (zone.IsInvalidTime(wall)) continue; // does not exist on a daylight-saving gap day
                    result.Slots.Add(new StudioSlotDto
                    {
                        StartTime = AtStudio(zone, wall),
                        EndTime = AtStudio(zone, wall.AddMinutes(length))
                    });
                }
            }

            return result;
        }, requestAborted);

    private async Task<SessionType> AppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await SessionTypesAsync(ct);
        var type = types.FirstOrDefault(s => s.Id == sessionTypeId && s.Type != null && s.Type.Is("Appointment"));
        return type ?? throw new StudioException(404, $"Session type {sessionTypeId} is not offered.");
    }

    private static int SessionLength(SessionType type)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is not > 0) throw new StudioException(409, $"Session type {type.Id} has no session length.");
        return minutes.Value;
    }

    /// <summary>The times of day a session of this type can start (not trainer availability).</summary>
    private async Task<IReadOnlyList<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Sdk((token, opts, c) => _client.AppointmentApi.GetActiveSessionTimes(
            new R.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId]
            }, opts, c), ct);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw ?? [])
        {
            if (TimeOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var t)) times.Add(t);
        }

        return times.ToList();
    }

    // ---------------------------------------------------------------- feature 5: trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            var result = new StudioTrainerListResponse(Guid.NewGuid());
            for (var page = 0; ; page++)
            {
                if (page >= MaxPages) { result.IsComplete = false; break; }
                var offset = page * PageSize;
                var r = await Sdk((token, opts, c) => _client.StaffApi.GetStaff(new R.StaffApi.GetStaffOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    RequestIncludeInactive = includeInactive ? true : null,
                    RequestLimit = PageSize,
                    RequestOffset = offset
                }, opts, c), ct);

                var items = r.StaffMembers ?? [];
                result.TotalResults = r.PaginationResponse?.TotalResults;
                foreach (var s in items.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true))
                {
                    result.Trainers.Add(new StudioTrainerDto
                    {
                        Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName ?? s.Name,
                        Bio = s.Bio, Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
                        Email = s.Email, MobilePhone = s.MobilePhone, HomePhone = s.HomePhone, WorkPhone = s.WorkPhone,
                        Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country
                    });
                }

                if (items.Count == 0 || LastPage(r.PaginationResponse, offset, items.Count)) break;
            }

            return result;
        }, requestAborted);
}
