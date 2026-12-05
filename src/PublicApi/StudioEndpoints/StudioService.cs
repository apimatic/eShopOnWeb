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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features: every call to Mindbody goes through <see cref="MindbodyGateway"/>.</summary>
public class StudioService
{
    private readonly MindbodyGateway _gw;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, CatalogContext db, UserManager<ApplicationUser> users,
        IMemoryCache cache, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _db = db;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    private StudioOptions Opt => _gw.Options;

    // ------------------------------------------------------------------------------------------------
    // One budget per inbound request; Mindbody failures become the caller's 4xx/5xx with a reason.
    // ------------------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(Opt.RequestBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time. Please try again.");
        }
        catch (MindbodyException m)
        {
            throw MapProviderFailure(m);
        }
    }

    private static StudioException MapProviderFailure(MindbodyException m)
    {
        if (m.NoResponse || m.Status is null)
            return new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer. Please try again.", m);
        var status = (int)m.Status.Value;
        // Our credentials or our quota: the caller did nothing wrong and cannot fix it.
        if (status is 401 or 403)
            return new StudioException(HttpStatusCode.BadGateway, "The studio is unavailable.", m);
        if (status == 429)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is busy. Please try again.", m);
        if (status is >= 400 and < 500)
            return new StudioException(m.Status.Value, m.Message, m);
        return new StudioException(HttpStatusCode.BadGateway, "The studio could not process the request.", m);
    }

    // ------------------------------------------------------------------------------------------------
    // Reference data: the site's time zone and the sets the application validates against.
    // ------------------------------------------------------------------------------------------------

    private async Task<T> Cached<T>(string key, Func<Task<T>> create)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null)
            return hit;
        var value = await create();
        _cache.Set(key, value, TimeSpan.FromMinutes(Opt.ReferenceCacheMinutes));
        return value;
    }

    private Task<TimeZoneInfo> SiteZone(CancellationToken ct) => Cached("studio:zone:" + _gw.SiteId, async () =>
    {
        var siteIds = int.TryParse(_gw.SiteId, out var id) ? new[] { id } : null;
        var response = await _gw.CallAsync((token, t) => _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = siteIds,
            // GetSites' request record has no SiteId member, but the studio still has to be named on the call.
        }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", _gw.SiteId) } }, t), ct);
        var zoneId = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(zoneId))
            throw new StudioException(HttpStatusCode.BadGateway, "The studio did not say which time zone it is in.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is not known to this server.", ex);
        }
    });

    /// <summary>Mindbody sends site-local times without an offset: the wall clock is the site's.</summary>
    private static DateTimeOffset AtSite(DateTime wallClock, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The wall clock of a value read from Mindbody (it is the site's, whatever offset the SDK attached).</summary>
    private static DateTimeOffset FromProvider(DateTimeOffset? raw, TimeZoneInfo zone) =>
        AtSite(raw!.Value.DateTime, zone);

    private static DateOnly TodayAtSite(TimeProvider time, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    private static DateTimeOffset DayStart(DateOnly day, TimeZoneInfo zone) => AtSite(day.ToDateTime(TimeOnly.MinValue), zone);

    private async Task<HashSet<int>> LocationIds(CancellationToken ct) => await Cached("studio:locations:" + _gw.SiteId, async () =>
    {
        var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        // A cut-short set would wrongly refuse valid locations: fail instead.
        if (truncated)
            throw new StudioException(HttpStatusCode.BadGateway, "The studio's locations could not be read completely.");
        return items.Where(l => l.Id is not null).Select(l => l.Id!.Value).ToHashSet();
    });

    private sealed record SessionTypeInfo(int Id, string? Name, int Minutes);

    /// <summary>The appointment session types the studio offers online, with the length of a session.</summary>
    private async Task<Dictionary<int, SessionTypeInfo>> OfferedSessionTypes(CancellationToken ct) =>
        await Cached("studio:sessiontypes:" + _gw.SiteId, async () =>
        {
            var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
            {
                var r = await _gw.CallAsync((token, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    Authorization = token, SiteId = _gw.SiteId, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), t);
                return (r.SessionTypes, r.PaginationResponse);
            }, ct);
            if (truncated)
                throw new StudioException(HttpStatusCode.BadGateway, "The studio's session types could not be read completely.");
            return items
                .Where(s => s.Id is not null && s.Type is not null && s.Type == Type1.Appointment
                            && (s.StaffTimeLength ?? s.DefaultTimeLength) is > 0 && s.ResourceRequired != true)
                .ToDictionary(s => s.Id!.Value, s => new SessionTypeInfo(s.Id!.Value, s.Name, (s.StaffTimeLength ?? s.DefaultTimeLength)!.Value));
        });

    // ------------------------------------------------------------------------------------------------
    // Paging: a cap that does not depend on the provider, and the caller is told when the list was cut short.
    // ------------------------------------------------------------------------------------------------

    private async Task<(List<T> Items, int Total, bool Truncated)> PageAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Pagination)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        var total = 0;
        for (var page = 0; page < Opt.MaxPages; page++)
        {
            var (items, pagination) = await fetch(Opt.PageLimit, offset, ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = pagination?.TotalResults ?? all.Count;
            var step = pagination?.PageSize ?? count;
            if (count == 0 || step <= 0)
                return (all, total, false);
            offset += step;
            if (offset >= total)
                return (all, total, false);
        }
        return (all, total, true);
    }

    // ------------------------------------------------------------------------------------------------
    // 1. Classes
    // ------------------------------------------------------------------------------------------------

    private static bool Attendable(Class c, DateTimeOffset now, TimeZoneInfo zone) =>
        c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null
        && c.Active == true && c.IsCanceled != true
        && FromProvider(c.StartDateTime, zone) > now
        && (c.WebCapacity is null || c.WebBooked is null || c.WebBooked < c.WebCapacity || c.IsWaitlistAvailable == true)
        && (c.MaxCapacity is null || c.TotalBooked is null || c.TotalBooked < c.MaxCapacity || c.IsWaitlistAvailable == true);

    private async Task<(List<Class> Classes, bool Truncated)> ReadClasses(DateOnly from, DateOnly to, bool schedulingWindow,
        IReadOnlyList<int>? classIds, TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestStartDateTime = DayStart(from, zone),
                RequestEndDateTime = DayStart(to, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Classes, r.PaginationResponse);
        }, ct);
        // The provider compares dates only: trim by the exact start.
        var first = DayStart(from, zone);
        var end = DayStart(to.AddDays(1), zone);
        return (items.Where(c => c.StartDateTime is not null && FromProvider(c.StartDateTime, zone) >= first
                                 && FromProvider(c.StartDateTime, zone) < end).ToList(), truncated);
    }

    public Task<ListStudioClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, Guid correlationId, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZone(ct);
            var today = TodayAtSite(_gw.Time, zone);
            var start = from ?? today;
            var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
            ValidateRange(start, end);

            var now = _gw.Time.GetUtcNow();
            var (classes, truncated) = await ReadClasses(start, end, true, null, zone, ct);
            var response = new ListStudioClassesResponse(correlationId) { From = start, To = end, IsTruncated = truncated };
            foreach (var c in classes.Where(c => Attendable(c, now, zone)).OrderBy(c => FromProvider(c.StartDateTime, zone)))
            {
                response.Classes.Add(new StudioClassDto
                {
                    Id = c.Id!.Value,
                    Name = c.ClassDescription?.Name,
                    Description = c.ClassDescription?.Description,
                    StartTime = FromProvider(c.StartDateTime, zone),
                    EndTime = FromProvider(c.EndDateTime, zone),
                    LocationId = c.Location?.Id,
                    LocationName = c.Location?.Name,
                    TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
                    MaxCapacity = c.MaxCapacity,
                    TotalBooked = c.TotalBooked,
                    IsWaitlistAvailable = c.IsWaitlistAvailable == true,
                });
            }
            return response;
        });

    private void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= Opt.MaxRangeDays)
            throw StudioException.BadRequest($"A range may cover at most {Opt.MaxRangeDays} days.");
    }

    // ------------------------------------------------------------------------------------------------
    // 2. Session times
    // ------------------------------------------------------------------------------------------------

    public Task<ListStudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            ValidateRange(from, to);
            var zone = await SiteZone(ct);
            var offered = await OfferedSessionTypes(ct);
            if (!offered.TryGetValue(sessionTypeId, out var type))
                throw StudioException.NotFound($"Session type {sessionTypeId} is not offered.");

            var times = await ActiveTimes(sessionTypeId, ct);
            var response = new ListStudioSlotsResponse(correlationId) { SessionTypeId = sessionTypeId, From = from, To = to };
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var time in times)
                {
                    var wall = day.ToDateTime(time);
                    if (zone.IsInvalidTime(wall))
                        continue; // that wall-clock time does not exist on a spring-forward day
                    var start = AtSite(wall, zone);
                    response.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(type.Minutes) });
                }
            }
            return response;
        });

    private async Task<List<TimeOnly>> ActiveTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync((token, t) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
            RequestSessionTypeIds = new[] { sessionTypeId },
        }, cancellationToken: t), ct);
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(e => e.SessionTypeId == sessionTypeId);
        var result = new List<TimeOnly>();
        foreach (var s in entry?.ActiveSessionTimes ?? Array.Empty<string>())
        {
            // Only the time of day counts; the provider ignores the date part.
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                result.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                result.Add(TimeOnly.FromDateTime(dt));
            else
                throw new StudioException(HttpStatusCode.BadGateway, "The studio sent a session time that could not be read.");
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ------------------------------------------------------------------------------------------------
    // 3. Client provisioning: created once from the eShop identity.
    // ------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, Func<StudioClientDetails, bool>> Collected = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FirstName"] = d => !string.IsNullOrWhiteSpace(d.FirstName),
        ["LastName"] = d => !string.IsNullOrWhiteSpace(d.LastName),
        ["Email"] = _ => true,
        ["AddressLine1"] = d => !string.IsNullOrWhiteSpace(d.AddressLine1),
        ["City"] = d => !string.IsNullOrWhiteSpace(d.City),
        ["State"] = d => !string.IsNullOrWhiteSpace(d.State),
        ["PostalCode"] = d => !string.IsNullOrWhiteSpace(d.PostalCode),
        ["BirthDate"] = d => d.BirthDate is not null,
        ["MobilePhone"] = d => !string.IsNullOrWhiteSpace(d.MobilePhone),
        ["ReferredBy"] = d => !string.IsNullOrWhiteSpace(d.ReferredBy),
        ["HomeLocation"] = d => d.HomeLocationId > 0,
    };

    private async Task ValidateDetails(StudioClientDetails? d, CancellationToken ct)
    {
        if (d is null)
            throw StudioException.BadRequest("This is your first booking: the 'client' details are required " +
                "(homeLocationId, firstName, lastName, addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy).");

        var missing = Collected.Where(kv => !kv.Value(d)).Select(kv => char.ToLowerInvariant(kv.Key[0]) + kv.Key[1..]).ToList();
        // the studio's own list may demand more than the seven; none of it may be skipped
        var required = await Cached("studio:required:" + _gw.SiteId, async () =>
            (await _gw.CallAsync((token, t) => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
            }, cancellationToken: t), ct)).RequiredClientFields?.ToList() ?? new List<string>());
        var unsupported = required.Where(f => !Collected.ContainsKey(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.BadRequest("The studio also requires " + string.Join(", ", unsupported) +
                " for new clients, which this application cannot collect. Please contact the studio.");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Missing client details: " + string.Join(", ", missing) + ".");

        if (!(await LocationIds(ct)).Contains(d.HomeLocationId))
            throw StudioException.BadRequest($"Location {d.HomeLocationId} is not a studio location.");

        var referral = await Cached("studio:referral:" + _gw.SiteId, async () =>
            (await _gw.CallAsync((token, t) => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
            }, cancellationToken: t), ct)).ReferralTypes?.ToList() ?? new List<string>());
        if (!referral.Contains(d.ReferredBy!, StringComparer.OrdinalIgnoreCase))
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referral) + ".");
    }

    /// <summary>The studio client of an eShop user; created (once) when the user has none yet.</summary>
    private async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var deadline = _gw.Time.GetUtcNow().AddSeconds(Opt.ClaimWaitSeconds);
        while (true)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { State: StudioClientState.Created, MindbodyClientId: not null })
                return row;

            if (row is { State: StudioClientState.Pending })
            {
                // Another request is creating it right now.
                if (_gw.Time.GetUtcNow() > deadline)
                    throw StudioException.Conflict("Your studio profile is being created. Please try again in a moment.");
                _db.Entry(row).State = EntityState.Detached;
                await Task.Delay(250, ct);
                continue;
            }

            var user = await _users.FindByNameAsync(userName) ?? throw StudioException.NotFound($"There is no shopper '{userName}'.");
            var zone = await SiteZone(ct);

            if (row is null)
            {
                await ValidateDetails(details, ct);
                row = new StudioClient
                {
                    UserName = userName,
                    State = StudioClientState.Pending,
                    FirstName = details!.FirstName!.Trim(),
                    LastName = details.LastName!.Trim(),
                    Email = user.Email,
                    HomeLocationId = details.HomeLocationId,
                };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct); // the claim: the primary key refuses a second one
                }
                catch (Exception ex) when (IsClaimRefusal(ex))
                {
                    _db.Entry(row).State = EntityState.Detached;
                    continue; // somebody else claimed it: load their row
                }
            }
            else
            {
                // State Unknown: a previous attempt may or may not have created the client; find out first.
                row.State = StudioClientState.Pending;
                row.Version = Guid.NewGuid();
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.Entry(row).State = EntityState.Detached; continue; }
            }

            return await CreateClientAsync(row, details, user.Email, zone, ct);
        }
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient row, StudioClientDetails? details, string? email, TimeZoneInfo zone, CancellationToken ct)
    {
        var existing = await FindDuplicate(row, ct);
        if (existing is not null)
            return await Complete(row, existing, ct);

        if (details is null)
        {
            // an earlier attempt of this shopper left the row without outcome and no details came now
            row.State = StudioClientState.Unknown;
            await _db.SaveChangesAsync(ct);
            throw StudioException.BadRequest("Your studio profile could not be confirmed; please send the 'client' details again.");
        }

        try
        {
            var response = await _gw.CallAsync((token, t) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = row.FirstName!,
                    LastName = row.LastName!,
                    Email = email,
                    AddressLine1 = details.AddressLine1,
                    City = details.City,
                    State = details.State,
                    PostalCode = details.PostalCode,
                    BirthDate = AtSite(details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), zone),
                    MobilePhone = details.MobilePhone,
                    ReferredBy = details.ReferredBy,
                    HomeLocation = new Location { Id = details.HomeLocationId },
                },
            }, MindbodyGateway.WriteOptions, t), ct);
            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new MindbodyException("Mindbody created no client.", null, null, null, false, null);
            // Status PartialSuccess still means the client exists.
            _logger.LogInformation("Studio client created for a shopper (status {Status})", response.Status);
            return await Complete(row, id, ct);
        }
        catch (MindbodyException m) when (m.IsRefusal || m.OutcomeUnknown)
        {
            // Refusal remedy (the client already exists) and unknown outcome (the write may have landed): re-read by
            // the reference sent (names and e-mail), on a short grace budget of its own.
            using var grace = Grace(ct);
            var found = await FindDuplicate(row, grace.Token);
            if (found is not null)
                return await Complete(row, found, CancellationToken.None);

            if (m.IsRefusal)
            {
                _db.StudioClients.Remove(row); // release the claim: Mindbody definitely refused
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            else
            {
                row.State = StudioClientState.Unknown;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    private CancellationTokenSource Grace(CancellationToken ct) =>
        CancellationTokenSource.CreateLinkedTokenSource(ct, new CancellationTokenSource(TimeSpan.FromSeconds(8)).Token);

    private async Task<StudioClient> Complete(StudioClient row, string mindbodyId, CancellationToken ct)
    {
        row.MindbodyClientId = mindbodyId;
        row.State = StudioClientState.Created;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>A studio client with exactly this first name, last name and e-mail (Mindbody's own duplicate key).</summary>
    private async Task<string?> FindDuplicate(StudioClient row, CancellationToken ct)
    {
        var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
                RequestFirstName = row.FirstName, RequestLastName = row.LastName, RequestEmail = row.Email,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.ClientDuplicates, r.PaginationResponse);
        }, ct);
        var match = items.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id)
            && string.Equals(d.FirstName, row.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.LastName, row.LastName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.Email, row.Email, StringComparison.OrdinalIgnoreCase));
        // A cut-short search without a match is "unknown", not "none": never create on that.
        if (match is null && truncated)
            throw new MindbodyException("The studio's client list could not be searched completely.", null, null, null, true, null);
        return match?.Id;
    }

    // ------------------------------------------------------------------------------------------------
    // The booking ledger: claim -> Mindbody call -> record the result.
    // ------------------------------------------------------------------------------------------------

    /// <summary>The store refused a second claim of the same key (SQL Server: DbUpdateException; in-memory: its key check).</summary>
    private static bool IsClaimRefusal(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private enum ClaimResult { Owner, AlreadyBooked }

    private async Task<(StudioBooking Row, ClaimResult Result)> ClaimBookingAsync(StudioBooking fresh,
        Func<StudioBooking, CancellationToken, Task<bool>> reconcile, CancellationToken ct)
    {
        var deadline = _gw.Time.GetUtcNow().AddSeconds(Opt.ClaimWaitSeconds);
        while (true)
        {
            _db.StudioBookings.Add(fresh);
            try
            {
                await _db.SaveChangesAsync(ct); // the claim: the primary key refuses a second one
                return (fresh, ClaimResult.Owner);
            }
            catch (Exception ex) when (IsClaimRefusal(ex))
            {
                _db.Entry(fresh).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookings.FirstAsync(b => b.Key == fresh.Key, ct);
            switch (existing.State)
            {
                case StudioBookingState.Booked:
                    return (existing, ClaimResult.AlreadyBooked);

                case StudioBookingState.Cancelled:
                    existing.State = StudioBookingState.Pending;
                    CopyBooking(fresh, existing);
                    try { await _db.SaveChangesAsync(ct); return (existing, ClaimResult.Owner); }
                    catch (DbUpdateConcurrencyException) { _db.Entry(existing).State = EntityState.Detached; continue; }

                case StudioBookingState.Unknown:
                    // A previous attempt left the outcome open: settle it before sending anything.
                    existing.State = StudioBookingState.Pending;
                    existing.Version = Guid.NewGuid();
                    try { await _db.SaveChangesAsync(ct); }
                    catch (DbUpdateConcurrencyException) { _db.Entry(existing).State = EntityState.Detached; continue; }
                    if (await reconcile(existing, ct))
                    {
                        existing.State = StudioBookingState.Booked;
                        await _db.SaveChangesAsync(ct);
                        return (existing, ClaimResult.AlreadyBooked);
                    }
                    CopyBooking(fresh, existing);
                    await _db.SaveChangesAsync(ct);
                    return (existing, ClaimResult.Owner);

                default: // Pending or Cancelling: another request is working on it
                    if (_gw.Time.GetUtcNow() > deadline)
                        throw StudioException.Conflict("This booking is being processed. Please try again in a moment.");
                    _db.Entry(existing).State = EntityState.Detached;
                    await Task.Delay(250, ct);
                    continue;
            }
        }
    }

    private static void CopyBooking(StudioBooking from, StudioBooking to)
    {
        to.State = StudioBookingState.Pending;
        to.UserName = from.UserName;
        to.MindbodyClientId = from.MindbodyClientId;
        to.MindbodyBookingId = null;
        to.ClassId = from.ClassId;
        to.SessionTypeId = from.SessionTypeId;
        to.LocationId = from.LocationId;
        to.StaffId = from.StaffId;
        to.StartTime = from.StartTime;
        to.EndTime = from.EndTime;
        to.Reference = from.Reference;
        to.Version = Guid.NewGuid();
        to.UpdatedUtc = DateTime.UtcNow;
    }

    private async Task Release(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task Mark(StudioBooking row, StudioBookingState state, long? bookingId = null)
    {
        row.State = state;
        if (bookingId is not null) row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static StudioBookingResponse ToResponse(StudioBooking b, Guid correlationId) => new(correlationId)
    {
        BookingId = b.MindbodyBookingId ?? 0,
        Kind = b.Kind == StudioBookingKind.Class ? "class" : "appointment",
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        StaffId = b.StaffId,
        LocationId = b.LocationId,
        StartTime = b.StartTime,
        EndTime = b.EndTime,
        Waitlisted = false,
        Status = "Booked",
    };

    // ------------------------------------------------------------------------------------------------
    // 3/6. Book a class
    // ------------------------------------------------------------------------------------------------

    public Task<StudioBookingResponse> BookClassAsync(string userName, int classId, StudioClientDetails? details, bool admin,
        Guid correlationId, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZone(ct);
            // A retried request is answered with the booking the first one made, before anything else is judged.
            var earlier = await EarlierBooking(userName, c => $"class:{c}:{classId}", ct);
            if (earlier is not null)
                return ToResponse(earlier, correlationId);
            var cls = await FindClass(classId, admin, zone, ct);
            var client = await EnsureClientAsync(userName, details, ct);
            var clientId = client.MindbodyClientId!;

            var fresh = new StudioBooking
            {
                Key = $"class:{clientId}:{classId}",
                UserName = userName,
                Kind = StudioBookingKind.Class,
                MindbodyClientId = clientId,
                ClassId = classId,
                LocationId = cls.Location?.Id,
                StartTime = FromProvider(cls.StartDateTime, zone),
                EndTime = FromProvider(cls.EndDateTime, zone),
            };

            var (row, result) = await ClaimBookingAsync(fresh,
                async (r, t) => await FindVisit(clientId, classId, fresh.StartTime, zone, r, t), ct);
            if (result == ClaimResult.AlreadyBooked)
                return ToResponse(row, correlationId); // a retried booking is answered with the first one

            // Mindbody books the same client into the same class twice: look before writing (the claim is already ours).
            try
            {
                if (await FindVisit(clientId, classId, fresh.StartTime, zone, row, ct))
                {
                    await Mark(row, StudioBookingState.Booked);
                    return ToResponse(row, correlationId);
                }
            }
            catch (Exception)
            {
                await Release(row); // nothing was written
                throw;
            }

            try
            {
                var response = await AddToClass(clientId, classId, ct);
                var visitId = response.Visit?.Id;
                if (visitId is null || response.Visit?.WaitlistEntryId is not null)
                    throw new MindbodyException("Mindbody did not confirm a place in the class.", null, null, null, false, null);
                await Mark(row, StudioBookingState.Booked, visitId);
                return ToResponse(row, correlationId);
            }
            catch (MindbodyException m)
            {
                return await SettleClassBooking(m, row, clientId, classId, zone, correlationId, ct);
            }
        });

    private Task<AddClientToClassResponse> AddToClass(string clientId, int classId, CancellationToken ct) =>
        _gw.CallAsync((token, t) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, MindbodyGateway.WriteOptions, t), ct);

    private async Task<StudioBookingResponse> SettleClassBooking(MindbodyException m, StudioBooking row, string clientId, int classId,
        TimeZoneInfo zone, Guid correlationId, CancellationToken ct)
    {
        var noAnswer = m.OutcomeUnknown;
        if (!noAnswer && !m.IsRefusal)
        {
            await Release(row);
            throw m;
        }

        // The refusal may say "already booked", or the write may have landed: re-read by the class sent.
        try
        {
            using var grace = Grace(ct);
            if (await FindVisit(clientId, classId, row.StartTime, zone, row, grace.Token))
            {
                await Mark(row, StudioBookingState.Booked);
                return ToResponse(row, correlationId);
            }
        }
        catch (MindbodyException)
        {
            // the re-read failed too: the outcome stays unknown (a refusal is still a definite no, below)
            if (noAnswer)
            {
                await Mark(row, StudioBookingState.Unknown);
                throw;
            }
        }

        if (noAnswer)
        {
            await Mark(row, StudioBookingState.Unknown);
            throw new StudioException(HttpStatusCode.ServiceUnavailable,
                "The studio did not confirm the booking. Please try again: it will not be booked twice.", m);
        }
        await Release(row);
        throw m;
    }

    /// <summary>Finds the client's visit in the class; sets the booking id on the row when found.</summary>
    private async Task<bool> FindVisit(string clientId, int classId, DateTimeOffset classStart, TimeZoneInfo zone, StudioBooking row, CancellationToken ct)
    {
        var (visits, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
                RequestClientId = clientId,
                RequestStartDate = DayStart(DateOnly.FromDateTime(classStart.DateTime).AddDays(-1), zone),
                RequestEndDate = DayStart(DateOnly.FromDateTime(classStart.DateTime).AddDays(1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Visits, r.PaginationResponse);
        }, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null);
        if (visit is null && truncated)
            throw new MindbodyException("The client's schedule could not be read completely.", null, null, null, true, null);
        if (visit is null) return false;
        row.MindbodyBookingId = visit.Id;
        return true;
    }

    /// <summary>The class, from the timetable; refuses with a reason when the shopper cannot attend it.</summary>
    private async Task<Class> FindClass(int classId, bool admin, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayAtSite(_gw.Time, zone);
        // shoppers: only what the class list offers (inside the scheduling window); the front desk: the whole timetable
        var (classes, _) = await ReadClasses(today, today.AddDays(Opt.MaxRangeDays), !admin, new[] { classId }, zone, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null || (!admin && cls.Active != true))
            throw StudioException.NotFound($"Class {classId} is not on the timetable.");
        if (cls.IsCanceled == true)
            throw StudioException.Conflict("This class has been cancelled.");
        if (FromProvider(cls.StartDateTime, zone) <= _gw.Time.GetUtcNow())
            throw StudioException.Conflict("This class has already started.");
        if (cls.MaxCapacity is not null && cls.TotalBooked >= cls.MaxCapacity
            || (!admin && cls.WebCapacity is not null && cls.WebBooked >= cls.WebCapacity))
            throw StudioException.Conflict("This class is full.");
        return cls;
    }

    // ------------------------------------------------------------------------------------------------
    // 3. Book a one-to-one session
    // ------------------------------------------------------------------------------------------------

    /// <summary>The booking in the ledger for this shopper and key, when it is already booked.</summary>
    private async Task<StudioBooking?> EarlierBooking(string userName, Func<string, string> key, CancellationToken ct)
    {
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (client?.MindbodyClientId is null)
            return null;
        var k = key(client.MindbodyClientId);
        return await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == k && b.State == StudioBookingState.Booked, ct);
    }

    private static string ReferenceFor(string key) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();

    public Task<StudioBookingResponse> BookAppointmentAsync(string userName, BookAppointmentRequest request, Guid correlationId,
        CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZone(ct);
            var offered = await OfferedSessionTypes(ct);
            if (!offered.TryGetValue(request.SessionTypeId, out var type))
                throw StudioException.NotFound($"Session type {request.SessionTypeId} is not offered.");

            // the start is read as an instant and judged in the studio's own time
            var local = TimeZoneInfo.ConvertTime(request.StartTime, zone);
            var start = AtSite(local.DateTime, zone);
            if (start <= _gw.Time.GetUtcNow())
                throw StudioException.BadRequest("The session must start in the future.");
            if (!(await ActiveTimes(type.Id, ct)).Contains(TimeOnly.FromDateTime(local.DateTime)) || local.Second != 0)
                throw StudioException.BadRequest("That is not a start time this session type offers.");

            var earlier = await EarlierBooking(userName, c => $"appointment:{c}:{type.Id}:{start.UtcTicks}", ct);
            if (earlier is not null)
                return ToResponse(earlier, correlationId);

            var availability = await PickTrainer(type, local.DateTime, request, zone, ct);
            var locationId = availability.Location!.Id!.Value;
            var staffId = availability.Staff!.Id!.Value;

            var client = await EnsureClientAsync(userName, request.Client, ct);
            var clientId = client.MindbodyClientId!;
            var key = $"appointment:{clientId}:{type.Id}:{start.UtcTicks}";
            var fresh = new StudioBooking
            {
                Key = key,
                UserName = userName,
                Kind = StudioBookingKind.Appointment,
                MindbodyClientId = clientId,
                SessionTypeId = type.Id,
                LocationId = locationId,
                StaffId = staffId,
                StartTime = start,
                EndTime = start.AddMinutes(type.Minutes),
                Reference = ReferenceFor(key),
            };

            var (row, result) = await ClaimBookingAsync(fresh,
                async (r, t) => await FindAppointment(clientId, r, zone, t), ct);
            if (result == ClaimResult.AlreadyBooked)
                return ToResponse(row, correlationId);

            try
            {
                if (await FindAppointment(clientId, row, zone, ct))
                {
                    await Mark(row, StudioBookingState.Booked);
                    return ToResponse(row, correlationId);
                }
            }
            catch (Exception)
            {
                await Release(row); // nothing was written
                throw;
            }

            try
            {
                var response = await _gw.CallAsync((token, t) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = type.Id,
                        StaffId = staffId,
                        // AddAppointment reads a numeric offset as clock time of the studio (an instant with "Z" or a real
                        // studio offset is shifted twice): send the studio's wall clock labelled +00:00. Checked on the sandbox.
                        StartDateTime = new DateTimeOffset(start.DateTime, TimeSpan.Zero),
                        PartnerExternalId = row.Reference,
                        SendEmail = false,
                    },
                }, MindbodyGateway.WriteOptions, t), ct);
                var id = response.Appointment?.Id;
                if (id is null)
                    throw new MindbodyException("Mindbody did not confirm the appointment.", null, null, null, false, null);
                await Mark(row, StudioBookingState.Booked, id);
                return ToResponse(row, correlationId);
            }
            catch (MindbodyException m)
            {
                var noAnswer = m.OutcomeUnknown;
                if (!noAnswer && !m.IsRefusal)
                {
                    await Release(row);
                    throw;
                }
                try
                {
                    using var grace = Grace(ct);
                    if (await FindAppointment(clientId, row, zone, grace.Token))
                    {
                        await Mark(row, StudioBookingState.Booked);
                        return ToResponse(row, correlationId);
                    }
                }
                catch (MindbodyException) when (noAnswer)
                {
                    await Mark(row, StudioBookingState.Unknown);
                    throw;
                }
                if (noAnswer)
                {
                    await Mark(row, StudioBookingState.Unknown);
                    throw new StudioException(HttpStatusCode.ServiceUnavailable,
                        "The studio did not confirm the booking. Please try again: it will not be booked twice.", m);
                }
                await Release(row);
                throw;
            }
        });

    private async Task<Availability> PickTrainer(SessionTypeInfo type, DateTime startWall, BookAppointmentRequest request,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        if (request.LocationId is not null && !(await LocationIds(ct)).Contains(request.LocationId.Value))
            throw StudioException.BadRequest($"Location {request.LocationId} is not a studio location.");

        var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
                RequestSessionTypeIds = new[] { type.Id },
                RequestStartDate = DayStart(day, zone),
                RequestEndDate = DayStart(day, zone),
                RequestLocationIds = request.LocationId is null ? null : new[] { request.LocationId.Value },
                RequestStaffIds = request.StaffId is null ? null : new[] { request.StaffId.Value },
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

        // Availabilities are in the site's wall clock; the last start is BookableEndDateTime.
        var free = items.FirstOrDefault(a => a.StartDateTime is not null && a.BookableEndDateTime is not null
            && a.Staff?.Id is not null && a.Location?.Id is not null
            && a.StartDateTime.Value.DateTime <= startWall && startWall <= a.BookableEndDateTime.Value.DateTime);
        if (free is not null)
            return free;
        if (truncated)
            throw new StudioException(HttpStatusCode.BadGateway, "The trainers' availability could not be checked completely.");
        throw StudioException.Conflict("No trainer is free at that time.");
    }

    private async Task<bool> FindAppointment(string clientId, StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(row.StartTime.DateTime);
        var (items, _, truncated) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId,
                RequestClientId = clientId,
                RequestStartDate = DayStart(day.AddDays(-1), zone),
                RequestEndDate = DayStart(day.AddDays(1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        var found = items.FirstOrDefault(a => a.Id is not null && !IsCancelled(a)
            && (a.PartnerExternalId == row.Reference
                || (a.SessionTypeId == row.SessionTypeId && a.StartDateTime is not null && a.StartDateTime.Value.DateTime == row.StartTime.DateTime)));
        if (found is null && truncated)
            throw new MindbodyException("The client's appointments could not be read completely.", null, null, null, true, null);
        if (found is null) return false;
        row.MindbodyBookingId = found.Id;
        return true;
    }

    private static bool IsCancelled(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    // ------------------------------------------------------------------------------------------------
    // 4. Cancel
    // ------------------------------------------------------------------------------------------------

    public Task<CancelStudioBookingResponse> CancelAsync(string userName, StudioBookingKind kind, long bookingId, Guid correlationId,
        CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            // Only the shopper's own bookings made through the application; never reveal anyone else's.
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.Kind == kind && b.MindbodyBookingId == bookingId && b.UserName == userName, ct)
                ?? throw StudioException.NotFound("There is no such booking.");
            var response = new CancelStudioBookingResponse(correlationId) { BookingId = bookingId };

            var deadline = _gw.Time.GetUtcNow().AddSeconds(Opt.ClaimWaitSeconds);
            while (true)
            {
                if (row.State == StudioBookingState.Cancelled)
                    return response; // cancelling twice is the same as once
                if (row.State == StudioBookingState.Booked)
                {
                    row.State = StudioBookingState.Cancelling; // the claim: a concurrency token refuses a second canceller
                    row.Version = Guid.NewGuid();
                    try { await _db.SaveChangesAsync(ct); break; }
                    catch (DbUpdateConcurrencyException) { await _db.Entry(row).ReloadAsync(ct); continue; }
                }
                if (_gw.Time.GetUtcNow() > deadline)
                    throw StudioException.Conflict("This booking is being processed. Please try again in a moment.");
                await Task.Delay(250, ct);
                await _db.Entry(row).ReloadAsync(ct);
            }

            var zone = await SiteZone(ct);
            try
            {
                if (kind == StudioBookingKind.Class)
                    await _gw.CallAsync((token, t) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value,
                            ClientId = row.MindbodyClientId,
                            VisitId = checked((int)bookingId),
                            SendEmail = false,
                        },
                    }, MindbodyGateway.WriteOptions, t), ct);
                else
                    await _gw.CallAsync((token, t) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, MindbodyGateway.WriteOptions, t), ct);

                await Mark(row, StudioBookingState.Cancelled);
                return response;
            }
            catch (MindbodyException m)
            {
                var noAnswer = m.OutcomeUnknown;
                if (!noAnswer && !m.IsRefusal)
                {
                    await Mark(row, StudioBookingState.Booked);
                    throw;
                }
                // The refusal may say "already cancelled", or the write may have landed: re-read.
                try
                {
                    using var grace = Grace(ct);
                    if (await IsGone(kind, row, zone, grace.Token))
                    {
                        await Mark(row, StudioBookingState.Cancelled);
                        return response;
                    }
                }
                catch (MindbodyException)
                {
                    // unresolved: fall through, the booking stays cancellable
                }
                await Mark(row, StudioBookingState.Booked); // a cancel can simply be asked again
                if (noAnswer)
                    throw new StudioException(HttpStatusCode.ServiceUnavailable,
                        "The studio did not confirm the cancellation. Please try again.", m);
                throw;
            }
        });

    private async Task<bool> IsGone(StudioBookingKind kind, StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(row.StartTime.DateTime);
        if (kind == StudioBookingKind.Class)
        {
            var (visits, _, truncated) = await PageAsync(async (limit, offset, t) =>
            {
                var r = await _gw.CallAsync((token, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                {
                    Authorization = token, SiteId = _gw.SiteId, RequestClientId = row.MindbodyClientId,
                    RequestStartDate = DayStart(day.AddDays(-1), zone), RequestEndDate = DayStart(day.AddDays(1), zone),
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), t);
                return (r.Visits, r.PaginationResponse);
            }, ct);
            var visit = visits.FirstOrDefault(v => v.Id == row.MindbodyBookingId);
            if (visit is null && truncated)
                throw new MindbodyException("The client's schedule could not be read completely.", null, null, null, true, null);
            return visit is null || visit.LateCancelled == true;
        }

        var (items, _, cut) = await PageAsync(async (limit, offset, t) =>
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                Authorization = token, SiteId = _gw.SiteId, RequestClientId = row.MindbodyClientId,
                RequestAppointmentIds = new[] { checked((int)row.MindbodyBookingId!.Value) },
                RequestStartDate = DayStart(day.AddDays(-1), zone), RequestEndDate = DayStart(day.AddDays(1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c), t);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        var appointment = items.FirstOrDefault(a => a.Id == row.MindbodyBookingId);
        if (appointment is null && cut)
            throw new MindbodyException("The client's appointments could not be read completely.", null, null, null, true, null);
        // a cancelled appointment may be gone from the schedule altogether, or listed as cancelled
        return appointment is null || IsCancelled(appointment);
    }

    // ------------------------------------------------------------------------------------------------
    // 5. Trainers (front desk)
    // ------------------------------------------------------------------------------------------------

    public Task<ListStudioTrainersResponse> ListTrainersAsync(Guid correlationId, CancellationToken requestAborted) =>
        RunAsync(requestAborted, async ct =>
        {
            var (staff, _, truncated) = await PageAsync(async (limit, offset, t) =>
            {
                var r = await _gw.CallAsync((token, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    Authorization = token, SiteId = _gw.SiteId, RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), t);
                return (r.StaffMembers, r.PaginationResponse);
            }, ct);
            var response = new ListStudioTrainersResponse(correlationId) { IsTruncated = truncated };
            foreach (var s in staff)
            {
                response.Trainers.Add(new StudioTrainerDto
                {
                    Id = s.Id,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    DisplayName = s.DisplayName ?? string.Join(' ', new[] { s.FirstName, s.LastName }.Where(n => !string.IsNullOrEmpty(n))),
                    Email = s.Email,
                    HomePhone = s.HomePhone,
                    MobilePhone = s.MobilePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                    Active = s.Active,
                    AppointmentInstructor = s.AppointmentInstructor,
                    ClassTeacher = s.ClassTeacher,
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                });
            }
            return response;
        });
}
