using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Caches the studio's time zone (re-read hourly: the app runs for weeks).</summary>
public sealed class SiteInfoCache
{
    private readonly MindbodyGateway _gw;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _tz;
    private DateTimeOffset _loaded;

    public SiteInfoCache(MindbodyGateway gw) { _gw = gw; }

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        if (_tz != null && DateTimeOffset.UtcNow - _loaded < TimeSpan.FromHours(1)) return _tz;
        await _gate.WaitAsync(ct);
        try
        {
            if (_tz != null && DateTimeOffset.UtcNow - _loaded < TimeSpan.FromHours(1)) return _tz;
            // GetSites is site-agnostic (the SDK sends no SiteId header for it) and Mindbody refuses a staff token
            // without one, so the call carries the API key only: the blank Authorization header is removed.
            var res = await CallSitesAsync(ct);
            var site = res.Sites?.FirstOrDefault();
            var tz = Resolve(site?.TimeZone);
            if (tz == null)
                throw new StudioException(503, "The studio's time zone could not be determined.");
            _tz = tz;
            _loaded = DateTimeOffset.UtcNow;
            return tz;
        }
        finally { _gate.Release(); }
    }

    private async Task<GetSitesResponse> CallSitesAsync(CancellationToken ct)
    {
        try
        {
            return await _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest(),
                new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)] }, ct);
        }
        catch (MindbodyPublicApi.Core.Exceptions.SdkException ex)
        {
            throw new StudioException(503, "The studio's time zone could not be determined.", ex);
        }
    }

    private static TimeZoneInfo? Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        return null;
    }
}

public class StudioService
{
    private const int PageSize = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DoneClaimLife = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PendingClaimLife = TimeSpan.FromSeconds(30);
    private const int MaxRangeDays = 31;

    private readonly MindbodyGateway _gw;
    private readonly SiteInfoCache _site;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, SiteInfoCache site, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _site = site;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary

    /// <summary>One total budget for the whole handler; every failure becomes a status plus a reason.</summary>
    public async Task<IResult> RunAsync(Func<CancellationToken, Task<IResult>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (StudioException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Fail(503, "The studio service took too long to answer; try again.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody returned a body that could not be read.");
            return Fail(503, "The studio service returned a response that could not be processed.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Unexpected SDK failure.");
            return Fail(503, "The studio service is not available right now.");
        }
    }

    public static IResult Fail(int status, string reason) =>
        Results.Json(new { status, reason }, statusCode: status);

    private static IResult Ok(object body) => Results.Ok(body);

    // ---------------------------------------------------------------- time helpers

    private static DateTimeOffset AtSite(DateTimeOffset wire, TimeZoneInfo tz)
    {
        // Mindbody returns the studio's wall clock; the SDK attaches an arbitrary offset to it.
        var wall = DateTime.SpecifyKind(wire.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    private static DateTime Wall(DateTimeOffset wire) => DateTime.SpecifyKind(wire.DateTime, DateTimeKind.Unspecified);

    /// <summary>
    /// Request date-times: the SDK always writes a UTC instant and Mindbody reads it back in the studio's zone,
    /// so the instant of the studio's wall clock is sent (otherwise the date lands a day early).
    /// </summary>
    private static DateTimeOffset DateArg(DateTime wall, TimeZoneInfo tz)
    {
        var w = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(w, tz.GetUtcOffset(w));
    }

    private static DateOnly TodayAt(TimeZoneInfo tz) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);

    // ---------------------------------------------------------------- 1. classes

    private async Task<(List<Class> Items, bool Truncated)> FetchClassesAsync(
        DateTime from, DateTime to, IReadOnlyList<int>? ids, bool hideCanceled, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var items = new List<Class>();
        for (var page = 0; page < 20; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestStartDateTime = DateArg(from, tz),
                RequestEndDateTime = DateArg(to, tz),
                RequestClassIds = ids,
                RequestHideCanceledClasses = hideCanceled ? true : null,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var got = res.Classes ?? [];
            items.AddRange(got);
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value))
                return (items, false);
        }
        return (items, true);
    }

    private static bool ShopperCanAttend(Class c, DateTimeOffset startAtSite)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (startAtSite <= DateTimeOffset.UtcNow) return false;
        if (c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value) return false;
        if (c.WebCapacity.HasValue && (c.WebBooked ?? 0) >= c.WebCapacity.Value) return false;
        return true;
    }

    public Task<IResult> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) => RunAsync(async token =>
    {
        var tz = await _site.GetTimeZoneAsync(token);
        var start = from ?? TodayAt(tz);
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : start.AddDays(7));
        if (to == null && from != null) end = start.AddDays(7);
        if (end < start) return Fail(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays) return Fail(400, $"The range may cover at most {MaxRangeDays} days.");

        var (classes, truncated) = await FetchClassesAsync(start.ToDateTime(TimeOnly.MinValue), end.ToDateTime(TimeOnly.MinValue), null, true, token);
        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (c.StartDateTime == null || c.EndDateTime == null) continue;
            var s = AtSite(c.StartDateTime.Value, tz);
            var e = AtSite(c.EndDateTime.Value, tz);
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end) continue;
            if (!ShopperCanAttend(c, s)) continue;
            var trainer = c.Staff == null ? null : (c.Staff.DisplayName ?? c.Staff.Name ?? $"{c.Staff.FirstName} {c.Staff.LastName}".Trim());
            int? left = c.MaxCapacity.HasValue ? c.MaxCapacity.Value - (c.TotalBooked ?? 0) : null;
            list.Add(new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, s, e, c.Location?.Id, trainer, left));
        }
        list = list.OrderBy(x => x.StartTime).ToList();
        if (truncated) _logger.LogWarning("Class list was cut short at the page cap.");
        return Ok(new StudioClassListDto(list, truncated));
    }, ct);

    // ---------------------------------------------------------------- 2. slots

    private async Task<SessionType> GetAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var got = res.SessionTypes ?? [];
            var hit = got.FirstOrDefault(s => s.Id == id);
            if (hit != null)
            {
                if (hit.Type == null || !hit.Type.Is(Type1.Appointment.Value))
                    throw new StudioException(400, "That session type is not a one-to-one session.");
                return hit;
            }
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value)) break;
        }
        throw new StudioException(404, "Unknown session type.");
    }

    public Task<IResult> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct) => RunAsync(async token =>
    {
        if (sessionTypeId == null) return Fail(400, "sessionTypeId is required.");
        if (from == null || to == null) return Fail(400, "'from' and 'to' dates are required.");
        if (to < from) return Fail(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxRangeDays) return Fail(400, $"The range may cover at most {MaxRangeDays} days.");

        var tz = await _site.GetTimeZoneAsync(token);
        var type = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, token);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;

        var res = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = t,
            RequestSessionTypeIds = new[] { sessionTypeId.Value },
        }, cancellationToken: token), token);

        var raw = res.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeSpan>();
        foreach (var s in raw)
        {
            if (!DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.NoCurrentDateDefault | System.Globalization.DateTimeStyles.AssumeLocal, out var dt)
                && !TimeSpan.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out _))
                throw new StudioException(503, "The studio returned a session time that could not be read.");
            times.Add(DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.NoCurrentDateDefault, out var d2) ? d2.TimeOfDay : TimeSpan.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
        }

        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue) + tod, DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(wall)) continue;
                var start = new DateTimeOffset(wall, tz.GetUtcOffset(wall));
                var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), tz);
                slots.Add(new StudioSlotDto(start, end));
            }
        }
        return Ok(new StudioSlotListDto(sessionTypeId.Value, slots));
    }, ct);

    // ---------------------------------------------------------------- claims

    private async Task<bool> TryClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        try
        {
            _db.StudioBookingClaims.Add(new StudioBookingClaim { ClaimKey = key });
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<StudioBookingClaim?> LoadClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key);
    }

    private async Task MarkDoneAsync(string key, string bookingId)
    {
        _db.ChangeTracker.Clear();
        var e = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (e == null) return;
        e.State = "Done";
        e.BookingId = bookingId;
        e.CreatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var e = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (e == null) return;
        _db.StudioBookingClaims.Remove(e);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    /// <summary>
    /// claim -> SDK write -> record. A second caller meeting a claim gets the recorded result (a retry from the
    /// app looks like a success), or waits for / settles an attempt whose outcome is unknown.
    /// <paramref name="find"/> re-reads Mindbody: (true, id) when the write landed, (true, null) when it did not,
    /// (false, _) when the re-read itself failed.
    /// </summary>
    private async Task<string> ClaimedWriteAsync(
        string key, Func<CancellationToken, Task<string>> write, Func<CancellationToken, Task<(bool Ok, string? Id)>> find, CancellationToken ct)
    {
        for (var round = 0; ; round++)
        {
            if (await TryClaimAsync(key)) break;

            var existing = await LoadClaimAsync(key);
            if (existing == null) continue; // released meanwhile
            var age = DateTimeOffset.UtcNow - existing.CreatedAt;
            if (existing.State == "Done")
            {
                if (age < DoneClaimLife && existing.BookingId != null) return existing.BookingId;
                await ReleaseClaimAsync(key);
                continue;
            }

            // Pending: another request is in flight, or an earlier attempt's outcome is unknown.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(300, ct);
                existing = await LoadClaimAsync(key);
                if (existing == null) break;
                if (existing.State == "Done" && existing.BookingId != null) return existing.BookingId;
            }
            if (existing == null) continue;
            var (ok, id) = await find(ct);
            if (ok && id != null)
            {
                await MarkDoneAsync(key, id);
                return id;
            }
            if (ok || DateTimeOffset.UtcNow - existing.CreatedAt > PendingClaimLife)
            {
                await ReleaseClaimAsync(key);
                if (round < 3) continue;
            }
            throw new StudioException(409, "An earlier attempt of this request is still being processed; try again shortly.");
        }

        try
        {
            var id = await write(ct);
            await MarkDoneAsync(key, id);
            return id;
        }
        catch (StudioTransportException)
        {
            // The write may still have landed: settle it now by re-reading.
            var (ok, id) = await find(ReReadToken());
            if (ok && id != null)
            {
                await MarkDoneAsync(key, id);
                return id;
            }
            if (ok) await ReleaseClaimAsync(key); // re-read says it did not happen
            // else: the claim stays Pending (unknown) and the app's retry settles it.
            throw;
        }
        catch (OperationCanceledException)
        {
            // Budget ran out mid-write: outcome unknown, claim stays Pending for the retry to settle.
            throw;
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(key); // Mindbody refused: nothing happened.
            throw;
        }
    }

    private static CancellationToken ReReadToken() => new CancellationTokenSource(TimeSpan.FromSeconds(8)).Token;

    // ---------------------------------------------------------------- studio client

    private static List<string> MissingDetails(NewClientDetails d)
    {
        var m = new List<string>();
        if (d.HomeLocationId == null) m.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) m.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) m.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) m.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) m.Add("postalCode");
        if (d.DateOfBirth == null) m.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) m.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) m.Add("referredBy");
        return m;
    }

    private async Task<string?> FindExistingClientIdAsync(string email, string first, string last, CancellationToken ct)
    {
        var found = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = t,
            RequestSearchText = email,
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct);
        var hit = found.Clients?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
        if (hit?.Id != null) return hit.Id;

        var dups = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = t,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: ct), ct);
        return dups.ClientDuplicates?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<StudioClient?> LoadStudioClientAsync(string user)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == user);
    }

    private async Task SetClientReadyAsync(string user, string clientId)
    {
        _db.ChangeTracker.Clear();
        var e = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == user);
        if (e == null) return;
        e.State = "Ready";
        e.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeleteStudioClientAsync(string user)
    {
        _db.ChangeTracker.Clear();
        var e = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == user);
        if (e == null) return;
        _db.StudioClients.Remove(e);
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task<string> EnsureClientAsync(string user, NewClientDetails? details, CancellationToken ct)
    {
        var row = await LoadStudioClientAsync(user);
        if (row is { State: "Ready", MindbodyClientId: not null }) return row.MindbodyClientId;

        var appUser = await _users.FindByNameAsync(user) ?? throw new StudioException(401, "Unknown user.");
        var email = appUser.Email ?? (user.Contains('@') ? user : null);
        if (string.IsNullOrWhiteSpace(email)) throw new StudioException(409, "Your account has no e-mail address, which the studio needs.");
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(details?.FirstName) ? local : details!.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(details?.LastName) ? "eShop" : details!.LastName!.Trim();

        if (row == null)
        {
            if (details == null || MissingDetails(details) is { Count: > 0 })
            {
                var missing = details == null ? MissingDetails(new NewClientDetails()) : MissingDetails(details);
                throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
            }
            await ValidateNewClientAsync(details, ct);

            _db.ChangeTracker.Clear();
            try
            {
                _db.StudioClients.Add(new StudioClient { UserName = user });
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                row = await LoadStudioClientAsync(user); // somebody else is creating / created it
                if (row is { State: "Ready", MindbodyClientId: not null }) return row.MindbodyClientId;
                for (var i = 0; i < 10 && row is not { State: "Ready" }; i++)
                {
                    await Task.Delay(300, ct);
                    row = await LoadStudioClientAsync(user);
                }
                if (row is { State: "Ready", MindbodyClientId: not null }) return row.MindbodyClientId;
                var settled = await FindExistingClientIdAsync(email, first, last, ct);
                if (settled != null) { await SetClientReadyAsync(user, settled); return settled; }
                throw new StudioException(409, "Your studio account is still being created; try again shortly.");
            }
            return await CreateAtMindbodyAsync(user, email, first, last, details, ct);
        }

        // A row stuck in Creating: an earlier attempt's outcome is unknown. Settle by re-reading.
        var existing = await FindExistingClientIdAsync(email, first, last, ct);
        if (existing != null) { await SetClientReadyAsync(user, existing); return existing; }
        if (details == null || MissingDetails(details) is { Count: > 0 })
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", MissingDetails(details ?? new NewClientDetails())) + ".");
        await ValidateNewClientAsync(details, ct);
        return await CreateAtMindbodyAsync(user, email, first, last, details, ct);
    }

    private async Task ValidateNewClientAsync(NewClientDetails d, CancellationToken ct)
    {
        var locs = await _gw.CallAsync(t => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = t, RequestLimit = PageSize,
        }, cancellationToken: ct), ct);
        if (locs.Locations?.Any(l => l.Id == d.HomeLocationId) != true)
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");

        var refs = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = t,
        }, cancellationToken: ct), ct);
        var allowed = refs.ReferralTypes ?? [];
        if (!allowed.Contains(d.ReferredBy!.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", allowed) + ".");
    }

    private async Task<string> CreateAtMindbodyAsync(string user, string email, string first, string last, NewClientDetails d, CancellationToken ct)
    {
        try
        {
            var siteTz = await _site.GetTimeZoneAsync(ct);
            var existing = await FindExistingClientIdAsync(email, first, last, ct);
            if (existing != null) { await SetClientReadyAsync(user, existing); return existing; }

            var res = await _gw.CallAsync(t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = DateArg(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), siteTz),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.ReferredBy!.Trim(),
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, MindbodyGateway.NoRetry, ct), ct, isRead: false);

            var id = res.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(409, "The studio could not create your account: " + string.Join("; ", (res.Errors ?? []).Select(e => e.ToString())));
            await SetClientReadyAsync(user, id);
            return id;
        }
        catch (StudioTransportException)
        {
            // The client may have been created: settle by looking it up.
            try
            {
                var found = await FindExistingClientIdAsync(email, first, last, ReReadToken());
                if (found != null) { await SetClientReadyAsync(user, found); return found; }
                await DeleteStudioClientAsync(user);
            }
            catch (StudioException) { /* unknown: row stays Creating, the retry settles it */ }
            throw;
        }
        catch (OperationCanceledException) { throw; }
        catch (StudioException)
        {
            await DeleteStudioClientAsync(user);
            throw;
        }
    }

    // ---------------------------------------------------------------- 3a. class booking

    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = TodayAt(tz);
        var (found, _) = await FetchClassesAsync(today.AddDays(-1).ToDateTime(TimeOnly.MinValue), today.AddDays(90).ToDateTime(TimeOnly.MinValue), new[] { classId }, false, ct);
        return found.FirstOrDefault(c => c.Id == classId) ?? throw new StudioException(404, "That class is not in the timetable.");
    }

    public Task<IResult> BookClassAsync(string user, ClassBookingRequest body, CancellationToken ct) => RunAsync(async token =>
    {
        if (body.ClassId == null) return Fail(400, "classId is required.");
        return await BookClassCoreAsync(user, body.ClassId.Value, body, admin: false, token);
    }, ct);

    public Task<IResult> AdminBookClassAsync(AdminClassBookingRequest body, CancellationToken ct) => RunAsync(async token =>
    {
        if (string.IsNullOrWhiteSpace(body.Shopper)) return Fail(400, "shopper is required.");
        if (body.ClassId == null) return Fail(400, "classId is required.");
        var shopper = body.Shopper.Trim();
        var appUser = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (appUser?.UserName == null) return Fail(404, "Unknown shopper.");
        var row = await LoadStudioClientAsync(appUser.UserName);
        if (row is not { State: "Ready", MindbodyClientId: not null })
            return Fail(409, "That shopper has not registered with the studio yet (they do so with their first booking).");
        return await BookClassCoreAsync(appUser.UserName, body.ClassId.Value, null, admin: true, token);
    }, ct);

    private async Task<IResult> BookClassCoreAsync(string user, int classId, NewClientDetails? details, bool admin, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var cls = await FindClassAsync(classId, tz, ct);
        if (cls.StartDateTime == null || cls.EndDateTime == null) throw new StudioException(409, "That class has no schedule.");
        var start = AtSite(cls.StartDateTime.Value, tz);
        var end = AtSite(cls.EndDateTime.Value, tz);

        if (admin)
        {
            if (cls.IsCanceled == true) return Fail(409, "That class is cancelled.");
            if (start <= DateTimeOffset.UtcNow) return Fail(409, "That class has already started.");
            if (cls.MaxCapacity.HasValue && (cls.TotalBooked ?? 0) >= cls.MaxCapacity.Value) return Fail(409, "That class is full.");
        }
        else
        {
            if (cls.IsCanceled == true) return Fail(409, "That class is cancelled.");
            if (!ShopperCanAttend(cls, start)) return Fail(404, "That class is not open for booking.");
        }

        var clientId = await EnsureClientAsync(user, details, ct);

        // Already booked (e.g. a retry after the claim expired): answer with that booking, never book twice.
        try
        {
            var already = (await VisitsAsync(clientId, Wall(cls.StartDateTime.Value).Date, Wall(cls.StartDateTime.Value).Date, ct))
                .FirstOrDefault(x => x.ClassId == classId && x.LateCancelled != true && x.Id != null);
            if (already != null) return Ok(new StudioBookingDto(already.Id!.Value.ToString(), "booked", start, end, classId, null));
        }
        catch (StudioTransportException) { /* fall through: the claim path settles it */ }

        var key = $"class:{user}:{classId}";
        var bookingId = await ClaimedWriteAsync(key,
            async token =>
            {
                var res = await _gw.CallAsync(t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, MindbodyGateway.NoRetry, token), token, isRead: false);
                var visit = res.Visit;
                if (visit?.Id == null) throw new StudioException(409, "The studio did not confirm the booking.");
                if (visit.WaitlistEntryId != null)
                    throw new StudioException(409, "That class is full; the booking would only be a waitlist entry, which is not offered.");
                return visit.Id.Value.ToString();
            },
            async token =>
            {
                try
                {
                    var visits = await VisitsAsync(clientId, start.Date.AddDays(0), start.Date, token);
                    var v = visits.FirstOrDefault(x => x.ClassId == classId && x.LateCancelled != true);
                    return (true, v?.Id?.ToString());
                }
                catch (StudioException) { return (false, null); }
            }, ct);

        _logger.LogInformation("Class {ClassId} booked for {User}: booking {BookingId}.", classId, user, bookingId);
        return Ok(new StudioBookingDto(bookingId, "booked", start, end, classId, null));
    }

    private async Task<List<Visit>> VisitsAsync(string clientId, DateTime from, DateTime to, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var all = new List<Visit>();
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = DateArg(from, tz),
                RequestEndDate = DateArg(to, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var got = res.Visits ?? [];
            all.AddRange(got);
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value)) return all;
        }
        throw new StudioException(503, "Your bookings could not be read completely; try again.");
    }

    // ---------------------------------------------------------------- 3b. appointment booking

    private async Task<List<Appointment>> AppointmentsAsync(string clientId, DateTime from, DateTime to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var all = new List<Appointment>();
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = DateArg(from, tz),
                RequestEndDate = DateArg(to, tz),
                RequestAppointmentIds = ids,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var got = res.Appointments ?? [];
            all.AddRange(got);
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value)) return all;
        }
        throw new StudioException(503, "Your bookings could not be read completely; try again.");
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status != null && (a.Status.Is(Status.Cancelled.Value) || a.Status.Is(Status.LateCancelled.Value));

    public Task<IResult> BookAppointmentAsync(string user, AppointmentBookingRequest body, CancellationToken ct) => RunAsync(async token =>
    {
        if (body.SessionTypeId == null) return Fail(400, "sessionTypeId is required.");
        if (body.StartTime == null) return Fail(400, "startTime is required.");
        var tz = await _site.GetTimeZoneAsync(token);
        var type = await GetAppointmentSessionTypeAsync(body.SessionTypeId.Value, token);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;

        var startUtc = body.StartTime.Value.ToUniversalTime();
        if (startUtc <= DateTimeOffset.UtcNow) return Fail(409, "That time has already passed.");
        var start = TimeZoneInfo.ConvertTime(startUtc, tz);
        var wall = Wall(start);

        // The time must be inside a real availability (and name its trainer and location).
        var match = await FindAvailabilityAsync(type.Id!.Value, wall, body.StaffId, body.LocationId, token);
        if (match == null) return Fail(409, "No trainer is free for that session at that time.");

        var clientId = await EnsureClientAsync(user, body, token);

        var key = $"appt:{user}:{type.Id}:{startUtc:O}";
        var staffId = match.Staff!.Id!.Value;
        var locationId = match.Location!.Id!.Value;
        var bookingId = await ClaimedWriteAsync(key,
            async t2 =>
            {
                var res = await _gw.CallAsync(t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = type.Id,
                        StaffId = staffId,
                        StartDateTime = DateArg(wall, tz),
                    },
                }, MindbodyGateway.NoRetry, t2), t2, isRead: false);
                var id = res.Appointment?.Id;
                if (id == null) throw new StudioException(409, "The studio did not confirm the booking.");
                return id.Value.ToString();
            },
            async t2 =>
            {
                try
                {
                    var list = await AppointmentsAsync(clientId, wall.Date, wall.Date, null, t2);
                    var a = list.FirstOrDefault(x => x.SessionTypeId == type.Id && x.StartDateTime.HasValue
                                                     && Wall(x.StartDateTime.Value) == wall && !IsCancelled(x));
                    return (true, a?.Id?.ToString());
                }
                catch (StudioException) { return (false, null); }
            }, token);

        var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length), tz);
        _logger.LogInformation("Session type {Type} booked for {User} at {Start}: booking {BookingId}.", type.Id, user, start, bookingId);
        return Ok(new StudioBookingDto(bookingId, "booked", start, end, null, type.Id));
    }, ct);

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, DateTime wall, long? staffId, int? locationId, CancellationToken ct)
    {
        var tz = await _site.GetTimeZoneAsync(ct);
        var truncated = false;
        for (var page = 0; page < 5; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = DateArg(wall.Date, tz),
                RequestEndDate = DateArg(wall.Date, tz),
                RequestStaffIds = staffId.HasValue ? new[] { staffId.Value } : null,
                RequestLocationIds = locationId.HasValue ? new[] { locationId.Value } : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            var got = res.Availabilities ?? [];
            var hit = got.FirstOrDefault(a =>
                a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null
                && Wall(a.StartDateTime.Value) <= wall
                && wall <= Wall(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value));
            if (hit != null) return hit;
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value)) return null;
            truncated = true;
        }
        if (truncated) throw new StudioException(409, "Availability could not be verified; narrow the request with staffId or locationId.");
        return null;
    }

    // ---------------------------------------------------------------- 4. cancel

    public Task<IResult> CancelClassBookingAsync(string user, long bookingId, CancellationToken ct) => RunAsync(async token =>
    {
        var row = await LoadStudioClientAsync(user);
        if (row is not { State: "Ready", MindbodyClientId: not null }) return Fail(404, "Booking not found.");
        var clientId = row.MindbodyClientId;
        var tz = await _site.GetTimeZoneAsync(token);
        var today = TodayAt(tz).ToDateTime(TimeOnly.MinValue);

        var key = $"cancel-class:{user}:{bookingId}";
        var done = await LoadClaimAsync(key);
        if (done is { State: "Done" }) return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));

        var visits = await VisitsAsync(clientId, today.AddDays(-1), today.AddDays(180), token);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId);
        if (visit?.ClassId == null) return Fail(404, "Booking not found.");
        if (visit.LateCancelled == true) return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));
        var classId = visit.ClassId.Value;

        await ClaimedWriteAsync(key,
            async t2 =>
            {
                await _gw.CallAsync(t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId },
                }, MindbodyGateway.NoRetry, t2), t2, isRead: false);
                return "cancelled";
            },
            async t2 =>
            {
                try
                {
                    var v2 = await VisitsAsync(clientId, today.AddDays(-1), today.AddDays(180), t2);
                    var still = v2.Any(v => v.Id == bookingId && v.LateCancelled != true);
                    return (true, still ? null : "cancelled");
                }
                catch (StudioException) { return (false, null); }
            }, token);

        // The place is free again: a later booking of the same class must not be answered from the old claim.
        await ReleaseClaimAsync($"class:{user}:{classId}");
        _logger.LogInformation("Class booking {BookingId} cancelled for {User}.", bookingId, user);
        return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));
    }, ct);

    public Task<IResult> CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct) => RunAsync(async token =>
    {
        var row = await LoadStudioClientAsync(user);
        if (row is not { State: "Ready", MindbodyClientId: not null }) return Fail(404, "Booking not found.");
        var clientId = row.MindbodyClientId;
        var tz = await _site.GetTimeZoneAsync(token);
        var today = TodayAt(tz).ToDateTime(TimeOnly.MinValue);

        var key = $"cancel-appt:{user}:{bookingId}";
        var done = await LoadClaimAsync(key);
        if (done is { State: "Done" }) return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));

        if (bookingId > int.MaxValue || bookingId < 0) return Fail(404, "Booking not found.");
        var list = await AppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(180), new[] { (int)bookingId }, token);
        var appt = list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
        if (appt == null) return Fail(404, "Booking not found.");
        if (IsCancelled(appt)) return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));

        await ClaimedWriteAsync(key,
            async t2 =>
            {
                await _gw.CallAsync(t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, MindbodyGateway.NoRetry, t2), t2, isRead: false);
                return "cancelled";
            },
            async t2 =>
            {
                try
                {
                    var l2 = await AppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(180), new[] { (int)bookingId }, t2);
                    var a = l2.FirstOrDefault(x => x.Id == bookingId);
                    return (true, a == null || IsCancelled(a) ? "cancelled" : null);
                }
                catch (StudioException) { return (false, null); }
            }, token);

        if (appt.SessionTypeId != null && appt.StartDateTime != null)
        {
            var startUtc = AtSite(appt.StartDateTime.Value, tz).ToUniversalTime();
            await ReleaseClaimAsync($"appt:{user}:{appt.SessionTypeId}:{startUtc:O}");
        }
        _logger.LogInformation("Appointment {BookingId} cancelled for {User}.", bookingId, user);
        return Ok(new StudioCancelDto(bookingId.ToString(), "cancelled"));
    }, ct);

    // ---------------------------------------------------------------- 5. trainers

    public Task<IResult> ListTrainersAsync(CancellationToken ct) => RunAsync(async token =>
    {
        var all = new List<Staff>();
        var truncated = true;
        for (var page = 0; page < 50; page++)
        {
            var offset = page * PageSize;
            var res = await _gw.CallAsync(t => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: token), token);
            var got = res.StaffMembers ?? [];
            all.AddRange(got);
            var total = res.PaginationResponse?.TotalResults;
            if (got.Count < PageSize || (total.HasValue && offset + got.Count >= total.Value)) { truncated = false; break; }
        }
        var list = all.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName,
            string.IsNullOrWhiteSpace(s.DisplayName) ? $"{s.FirstName} {s.LastName}".Trim() : s.DisplayName,
            s.Active, s.ClassTeacher, s.AppointmentInstructor,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country)).ToList();
        if (truncated) _logger.LogWarning("Trainer list was cut short at the page cap.");
        return Ok(new StudioTrainerListDto(list, truncated));
    }, ct);
}
