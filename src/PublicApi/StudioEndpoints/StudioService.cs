using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio bookings: reads the studio's schedule and books/cancels through Mindbody.</summary>
public sealed partial class StudioService
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    /// <summary>The total time one inbound request may spend (shared by every studio call and remedy in it).</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    /// <summary>A claim still Pending after this long was left by a request that died.</summary>
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int MaxSlotDays = 731;

    private readonly CatalogContext _db;
    private readonly StudioGateway _gw;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, StudioGateway gw, ILogger<StudioService> logger)
    {
        _db = db;
        _gw = gw;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget

    private async Task<T> BoundedAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time; please try again.");
        }
    }

    // ------------------------------------------------------------------ time helpers

    /// <summary>A date the studio compares by date only: noon UTC, so the UTC date the SDK writes is the intended date.</summary>
    private static DateTimeOffset DateOnWire(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The SDK reads a time that has no offset as UTC. Such a time is the studio's local clock: give it its real offset.</summary>
    private static DateTimeOffset FromSiteClock(DateTimeOffset parsed, TimeZoneInfo zone)
        => FromLocal(parsed.DateTime, zone);

    private static DateTimeOffset FromLocal(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    private static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    // ------------------------------------------------------------------ paging

    private static async Task<(List<T> Items, int Total, bool Complete)> ReadPagesAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages = MaxPages)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, t) = await fetch(PageSize, all.Count);
            total = t ?? total;
            var count = items?.Count ?? 0;
            if (items is not null)
            {
                all.AddRange(items);
            }

            if (count < PageSize || (total.HasValue && all.Count >= total.Value))
            {
                return (all, total ?? all.Count, true);
            }
        }

        // The cap stopped the walk: the caller is told through IsComplete.
        return (all, total ?? all.Count, false);
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassesResponse> ListClassesAsync(string correlationId, DateOnly? from, DateOnly? to, CancellationToken ct)
        => BoundedAsync(ct, async token =>
        {
            var zone = await _gw.GetSiteZoneAsync(token);
            var start = from ?? Today(zone);
            var end = to ?? start.AddDays(7);
            if (end < start)
            {
                throw new StudioException(400, "'to' must not be before 'from'.");
            }

            var (classes, total, complete) = await ReadClassesAsync(start, end, null, token);
            var shown = classes
                .Where(c => c.Active == true && c.IsCanceled != true && c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null)
                .Select(c => ToDto(c, zone))
                .OrderBy(c => c.StartTime)
                .ToList();
            return new StudioClassesResponse(correlationId, start, end, shown, complete, total);
        });

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        FromSiteClock(c.StartDateTime!.Value, zone),
        FromSiteClock(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.Name ?? c.Staff?.DisplayName,
        c.MaxCapacity is { } max && c.TotalBooked is { } booked ? Math.Max(0, max - booked) : null,
        c.IsWaitlistAvailable == true);

    private Task<(List<Class> Items, int Total, bool Complete)> ReadClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
        => ReadPagesAsync<Class>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestStartDateTime = DateOnWire(from),
                RequestEndDateTime = DateOnWire(to),
                RequestClassIds = ids,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotsResponse> ListSlotsAsync(string correlationId, int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
        => BoundedAsync(ct, async token =>
        {
            if (to < from)
            {
                throw new StudioException(400, "'to' must not be before 'from'.");
            }

            if (to.DayNumber - from.DayNumber >= MaxSlotDays)
            {
                throw new StudioException(400, $"The range may cover at most {MaxSlotDays} days.");
            }

            var zone = await _gw.GetSiteZoneAsync(token);
            var type = await RequireSessionTypeAsync(sessionTypeId, token);
            var minutes = type.DefaultTimeLength
                ?? throw new StudioException(409, "This session type has no default length, so its end times cannot be given.");

            // Start times regardless of trainer availability: the studio's own grid of start times.
            var response = await _gw.CallAsync(auth => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: token), token);

            var strings = response.SessionTypeActiveSessionTimes?
                .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
            var times = new List<TimeOnly>();
            foreach (var s in strings)
            {
                if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t))
                {
                    throw new StudioException(502, "The studio gave a session time that could not be read.");
                }

                times.Add(t);
            }

            times.Sort();
            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var t in times)
                {
                    var start = FromLocal(day.ToDateTime(t), zone);
                    slots.Add(new StudioSlotDto(start, start.AddMinutes(minutes)));
                }
            }

            return new StudioSlotsResponse(correlationId, sessionTypeId, from, to, slots, true);
        });

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        // The session types the studio offers online, one-to-one (appointment) only.
        var (types, _, complete) = await ReadPagesAsync<SessionType>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

        var match = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type is not null && t.Type.Is("Appointment"));
        if (match is null)
        {
            if (!complete)
            {
                throw new StudioException(503, "The studio's session types could not be read in full; try again.");
            }

            throw new StudioException(404, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
        }

        return match;
    }

    // ------------------------------------------------------------------ 3a. the studio client

    private static List<string> MissingDetails(StudioClientDetails d)
    {
        var missing = new List<string>();
        void Need(bool ok, string name) { if (!ok) missing.Add(name); }
        Need(d.HomeLocationId is not null, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d.AddressLine1 ?? d.StreetAddress), "addressLine1");
        Need(!string.IsNullOrWhiteSpace(d.City), "city");
        Need(!string.IsNullOrWhiteSpace(d.State), "state");
        Need(!string.IsNullOrWhiteSpace(d.PostalCode), "postalCode");
        Need(d.BirthDate is not null, "birthDate");
        Need(!string.IsNullOrWhiteSpace(d.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(d.ReferredBy), "referredBy");
        return missing;
    }

    /// <summary>The names the studio client is created with: given, else taken from the eShop identity.</summary>
    private static (string First, string Last) NamesFor(string userName, StudioClientDetails d)
    {
        var local = userName.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();
        return (first, last);
    }

    /// <summary>Polls until <paramref name="check"/> says the other request has finished (or released its claim), within the budget.</summary>
    private static async Task<T?> WaitAsync<T>(Func<Task<(bool Done, T? Value)>> check, CancellationToken ct) where T : class
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(400, ct);
            var (done, value) = await check();
            if (done)
            {
                return value;
            }
        }

        return null;
    }

    private async Task<string?> LinkedClientIdAsync(string userName, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
        return link is { Status: StudioClaimStatus.Completed, MindbodyClientId: not null } ? link.MindbodyClientId : null;
    }

    /// <summary>
    /// The studio client of this eShop identity, created once. The claim (primary key = user name) is written before
    /// the studio is called, so a second request for the same user is stopped before it reaches the studio.
    /// </summary>
    private async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var existing = await LinkedClientIdAsync(userName, ct);
        if (existing is not null)
        {
            return existing;
        }

        details ??= new StudioClientDetails();
        var missing = MissingDetails(details);
        if (missing.Count > 0)
        {
            throw new StudioException(400, $"A first booking needs the new-client details; missing: {string.Join(", ", missing)}.");
        }

        var (first, last) = NamesFor(userName, details);
        await ValidateDetailsAsync(details, ct);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new StudioClientLink { UserName = userName, Status = StudioClaimStatus.Pending, UpdatedUtc = DateTimeOffset.UtcNow };
            _db.StudioClientLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct); // the claim
            }
            catch (Exception ex) when (IsKeyConflict(ex))
            {
                _db.ChangeTracker.Clear();
                var other = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == userName, ct);
                if (other is null)
                {
                    continue; // released between our insert and our read
                }

                if (other.Status == StudioClaimStatus.Completed && other.MindbodyClientId is not null)
                {
                    return other.MindbodyClientId;
                }

                if (other.Status == StudioClaimStatus.Pending && DateTimeOffset.UtcNow - other.UpdatedUtc < StaleClaim)
                {
                    // The same request is in flight (the app resent it): wait for its result instead of failing.
                    var settled = await WaitAsync(async () =>
                    {
                        var r = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);
                        return r is null ? (true, null) : (r.Status != StudioClaimStatus.Pending, r.Status == StudioClaimStatus.Completed ? r.MindbodyClientId : null);
                    }, ct);
                    if (settled is not null)
                    {
                        return settled;
                    }

                    if (await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserName == userName, ct))
                    {
                        throw new StudioException(409, "Your studio profile is still being created by another request; try again in a moment.");
                    }

                    continue;
                }

                // Unknown, or Pending since a request that died: settle it from the studio.
                var found = await FindClientAsync(first, last, userName, ct);
                if (found is not null)
                {
                    other.Status = StudioClaimStatus.Completed;
                    other.MindbodyClientId = found;
                    other.UpdatedUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return found;
                }

                _db.StudioClientLinks.Remove(other);
                await _db.SaveChangesAsync(ct);
                continue;
            }

            return await CreateClientAsync(claim, userName, first, last, details, ct);
        }

        throw new StudioException(409, "Your studio profile could not be created right now; try again.");
    }

    private async Task<string> CreateClientAsync(StudioClientLink claim, string userName, string first, string last, StudioClientDetails d, CancellationToken ct)
    {
        try
        {
            AddClientResponse response;
            try
            {
                response = await _gw.CallAsync(auth => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = auth,
                    Body = new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = userName,
                        AddressLine1 = (d.AddressLine1 ?? d.StreetAddress)!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = d.ReferredBy!.Trim(),
                        HomeLocation = new Location { Id = d.HomeLocationId },
                        ReactivateInactiveClient = true,
                    },
                }, cancellationToken: ct), ct);
            }
            catch (StudioUnknownOutcomeException)
            {
                // The write may have landed: re-read by the reference we sent (name + email) before answering.
                var found = await TryFindClientAsync(first, last, userName);
                if (found is not null)
                {
                    return await CompleteLinkAsync(claim, found);
                }

                claim.Status = StudioClaimStatus.Unknown; // settled by the next request for this user
                claim.UpdatedUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (StudioException ex) when (ex is not StudioUnknownOutcomeException && ex.StatusCode is >= 400 and < 500)
            {
                // Refused: the client may already exist (or was just made by another request). Re-read what we sent.
                var found = await FindClientAsync(first, last, userName, ct);
                if (found is not null)
                {
                    return await CompleteLinkAsync(claim, found);
                }

                throw;
            }

            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
            {
                throw new StudioUnknownOutcomeException(502, "The studio did not return the new client.");
            }

            if (!string.Equals(response.Status, "Success", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Studio created client with status {Status}.", response.Status);
            }

            return await CompleteLinkAsync(claim, id);
        }
        catch (StudioException) when (claim.Status is StudioClaimStatus.Pending)
        {
            await ReleaseAsync(claim); // refused for good: nothing to settle later
            throw;
        }
    }

    private async Task<string> CompleteLinkAsync(StudioClientLink claim, string clientId)
    {
        claim.Status = StudioClaimStatus.Completed;
        claim.MindbodyClientId = clientId;
        claim.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return clientId;
    }

    private async Task ReleaseAsync(object claim)
    {
        try
        {
            _db.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "A studio claim could not be released.");
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<string?> TryFindClientAsync(string first, string last, string email)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await FindClientAsync(first, last, email, cts.Token);
        }
        catch (StudioException)
        {
            return null; // still unknown
        }
    }

    private async Task<string?> FindClientAsync(string first, string last, string email, CancellationToken ct)
    {
        var (dups, _, _) = await ReadPagesAsync<ClientDuplicate>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.ClientDuplicates, r.PaginationResponse?.TotalResults);
        });

        return dups.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.Id)
            && string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>Values the caller gives for a new client must be ones the studio offers.</summary>
    private async Task ValidateDetailsAsync(StudioClientDetails d, CancellationToken ct)
    {
        var (locations, _, locComplete) = await ReadPagesAsync<Location>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (locations.All(l => l.Id != d.HomeLocationId))
        {
            if (!locComplete)
            {
                throw new StudioException(503, "The studio's locations could not be read in full; try again.");
            }

            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");
        }

        var referrals = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
        }, cancellationToken: ct), ct);
        var canonical = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
        {
            throw new StudioException(400,
                $"referredBy must be one of: {string.Join(", ", referrals.ReferralTypes ?? [])}.");
        }

        d.ReferredBy = canonical;
    }

    // ------------------------------------------------------------------ the studio schedule of a client

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (visits, _, complete) = await ReadPagesAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestClientId = clientId,
                RequestStartDate = DateOnWire(from),
                RequestEndDate = DateOnWire(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

        if (!complete)
        {
            throw new StudioException(503, "The studio schedule could not be read in full; try again.");
        }

        return visits;
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleWideAsync(string clientId, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        var today = Today(zone);
        return await ReadScheduleAsync(clientId, today.AddDays(-2), today.AddDays(400), ct);
    }
}
