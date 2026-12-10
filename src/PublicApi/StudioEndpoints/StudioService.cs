using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Hooks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings on top of Mindbody. Every Mindbody write is preceded by a claim in the app's own database
/// (primary-key refusal), so a request the mobile app sends twice reaches Mindbody once.
/// </summary>
public class StudioService
{
    // Whole-request budget for the mobile app; every SDK call (every page) shares this one deadline.
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);
    private const int PageSize = 100;
    private const int MaxPages = 40;
    private const int MaxSlotDays = 366;

    private readonly MindbodyGateway _gw;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, CatalogContext db, UserManager<ApplicationUser> users, IMemoryCache cache,
        TimeProvider time, ILogger<StudioService> logger)
    {
        _gw = gw;
        _db = db;
        _users = users;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    // ------------------------------------------------------------------ bounded execution

    public async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(503, "The studio took too long to answer.");
        }
    }

    // ------------------------------------------------------------------ time

    private async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        return await _cache.GetOrCreateAsync("studio:tz", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            var resp = await _gw.ReadAsync((tok, opt, c) => _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = tok,
                RequestSiteIds = int.TryParse(_gw.SiteId, out var id) ? [id] : null,
            }, opt with { Hooks = [SdkHook.OnRequest((req, _) => req.Headers.TryAddWithoutValidation("SiteId", _gw.SiteId))] }, c), ct);
            var name = resp.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(503, "The studio's time zone is unavailable.");
            try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError("The studio time zone {Zone} is unknown on this host.", name);
                throw new StudioException(503, "The studio's time zone is unavailable.", ex);
            }
        }) ?? throw new StudioException(503, "The studio's time zone is unavailable.");
    }

    /// <summary>Mindbody answers site-local wall-clock times; give them the site's real UTC offset.</summary>
    private static DateTimeOffset AtSite(DateTimeOffset mindbodyValue, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(mindbodyValue.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>A site-local wall-clock value, in the form the SDK sends as-is (Mindbody reads it as site-local).</summary>
    private static DateTimeOffset ForMindbody(DateTime wall)
        => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>
    /// A calendar date for a date-only parameter. Mindbody converts the instant to site time, so the middle of the day
    /// keeps the same date whichever way the instant is read.
    /// </summary>
    private static DateTimeOffset DateParam(DateOnly day) => ForMindbody(day.ToDateTime(new TimeOnly(12, 0)));

    /// <summary>A real instant: the site-local wall-clock time with the site's UTC offset at that moment.</summary>
    private static DateTimeOffset Instant(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateOnly TodayAt(TimeZoneInfo zone, TimeProvider time)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    // ------------------------------------------------------------------ reference data (cached)

    private async Task<IReadOnlyList<MindbodyPublicApi.Models.Location>> LocationsAsync(CancellationToken ct)
        => await Cached("studio:locations", () => PageAllAsync<MindbodyPublicApi.Models.Location>(async (off, c) =>
        {
            var r = await _gw.ReadAsync((tok, opt, ct2) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = tok, RequestLimit = PageSize, RequestOffset = off,
            }, opt, ct2), c);
            return (r.Locations ?? [], r.PaginationResponse?.TotalResults);
        }, ct));

    private async Task<IReadOnlyList<SessionType>> SessionTypesAsync(CancellationToken ct)
        => await Cached("studio:sessiontypes", () => PageAllAsync<SessionType>(async (off, c) =>
        {
            var r = await _gw.ReadAsync((tok, opt, ct2) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = tok, RequestLimit = PageSize, RequestOffset = off,
            }, opt, ct2), c);
            return (r.SessionTypes ?? [], r.PaginationResponse?.TotalResults);
        }, ct));

    private async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
        => await Cached("studio:referrals", async () =>
        {
            var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = tok, RequestIncludeInactive = false,
            }, opt, c), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        });

    private async Task<IReadOnlyList<string>> RequiredFieldsAsync(CancellationToken ct)
        => await Cached("studio:required", async () =>
        {
            var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            {
                SiteId = _gw.SiteId, Authorization = tok,
            }, opt, c), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        });

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        var value = await _cache.GetOrCreateAsync(key, e =>
        {
            e.AbsoluteExpirationRelativeToNow = ReferenceTtl;
            return load();
        });
        return value!;
    }

    private async Task<IReadOnlyList<T>> PageAllAsync<T>(Func<int, CancellationToken, Task<(IReadOnlyList<T> Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(all.Count, ct);
            all.AddRange(items);
            if (items.Count == 0 || (total is { } t && all.Count >= t)) return all;
        }
        // A reference list that could not be read completely must not be used to validate anything.
        throw new StudioException(503, "The studio list is too large to read right now.");
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var today = TodayAt(zone, _time);
            var start = from ?? today;
            var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
            if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber > 92) throw new StudioException(400, "The range can cover at most 93 days.");

            var now = _time.GetUtcNow();
            var offered = new List<StudioClassDto>();
            var truncated = false;
            int? total = null;
            var offset = 0;
            for (var page = 0; ; page++)
            {
                if (page >= MaxPages) { truncated = true; break; }
                var offsetNow = offset;
                var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    RequestStartDateTime = DateParam(start),
                    RequestEndDateTime = DateParam(end),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = PageSize,
                    RequestOffset = offsetNow,
                }, opt, c), ct);
                total = r.PaginationResponse?.TotalResults;
                var items = r.Classes ?? [];
                foreach (var cl in items)
                {
                    var dto = ToOfferedClass(cl, zone, now, start, end);
                    if (dto is not null) offered.Add(dto);
                }
                offset += items.Count;
                if (items.Count == 0 || (total is { } t && offset >= t)) break;
            }

            offered.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
            return new StudioClassListResponse(start, end, offered, truncated, total);
        });

    /// <summary>The classes a shopper can attend: shown to clients, not cancelled, not started, not full.</summary>
    private static StudioClassDto? ToOfferedClass(Class cl, TimeZoneInfo zone, DateTimeOffset now, DateOnly from, DateOnly to)
    {
        if (cl.Id is null || cl.StartDateTime is null || cl.EndDateTime is null) return null;
        if (cl.Active == false || cl.IsCanceled == true || cl.IsAvailable == false) return null;
        var start = AtSite(cl.StartDateTime.Value, zone);
        var end = AtSite(cl.EndDateTime.Value, zone);
        if (start <= now) return null;
        var day = DateOnly.FromDateTime(start.DateTime);
        if (day < from || day > to) return null;
        var full = (cl.MaxCapacity > 0 && cl.TotalBooked >= cl.MaxCapacity) || (cl.WebCapacity > 0 && cl.WebBooked >= cl.WebCapacity);
        if (full && cl.IsWaitlistAvailable != true) return null;
        int? left = cl.WebCapacity > 0 ? Math.Max(0, cl.WebCapacity.Value - (cl.WebBooked ?? 0)) : null;
        return new StudioClassDto(
            cl.Id.Value, cl.ClassDescription?.Name, cl.ClassDescription?.Description, start, end,
            cl.Location?.Id, cl.Location?.Name, cl.Staff?.DisplayName ?? cl.Staff?.Name, left, cl.IsWaitlistAvailable == true);
    }

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber >= MaxSlotDays) throw new StudioException(400, $"The range can cover at most {MaxSlotDays} days.");
            var zone = await SiteZoneAsync(ct);
            var type = await RequireSessionTypeAsync(sessionTypeId, ct);
            var minutes = SessionMinutes(type);
            var times = await GridAsync(sessionTypeId, ct);

            var slots = new List<StudioSlotDto>(times.Count * (to.DayNumber - from.DayNumber + 1));
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var t in times)
                {
                    var wall = day.ToDateTime(t);
                    var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                    var endWall = wall.AddMinutes(minutes);
                    slots.Add(new StudioSlotDto(start, new DateTimeOffset(endWall, zone.GetUtcOffset(endWall))));
                }
            }
            return new StudioSlotsResponse(sessionTypeId, from, to, slots, false);
        });

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await SessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || !string.Equals(type.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase))
            throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
        return type;
    }

    private static int SessionMinutes(SessionType type)
        => (type.DefaultTimeLength ?? type.StaffTimeLength) is > 0 and var m
            ? m
            : throw new StudioException(409, "The studio has not set a length for this session type.");

    /// <summary>The times of day a session of this type can start (Mindbody's start grid; whether a trainer is free is not part of it).</summary>
    private async Task<IReadOnlyList<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = tok, RequestSessionTypeIds = [sessionTypeId],
        }, opt, c), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
        }
        return times.ToList();
    }

    // ------------------------------------------------------------------ studio client (create once per eShop identity)

    private Task<StudioClientLink?> ExistingClientAsync(string userName, CancellationToken ct)
    {
        var key = CallerKey(userName);
        return _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(l => l.CallerKey == key && l.State == StudioStates.Active, ct);
    }

    /// <summary>The store refused a second claim for the same key (SQL Server: DbUpdateException; the in-memory provider throws earlier).</summary>
    private static bool IsKeyConflict(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private static string CallerKey(string userName) => userName.Trim().ToLowerInvariant();

    private static string DeterministicClientId(string callerKey)
        => "E" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callerKey)))[..11];

    private async Task<StudioClientLink> EnsureClientAsync(string userName, StudioRegistration? reg, int? fallbackLocationId, bool mayCreate, CancellationToken ct)
    {
        var key = CallerKey(userName);
        for (var round = 0; round < 3; round++)
        {
            var link = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(l => l.CallerKey == key, ct);
            if (link is { State: StudioStates.Active }) return link;

            if (link is null)
            {
                if (!mayCreate)
                    throw new StudioException(409, "This shopper is not a studio client yet; they must make a first booking with their details.");
                // The id is derived from the identity: a studio client already carrying it is this shopper's (the link was lost).
                if (await FindClientAsync(DeterministicClientId(key), ct) is { } known)
                {
                    var adopted = new StudioClientLink
                    {
                        CallerKey = key, MindbodyClientId = known, State = StudioStates.Active, CreatedUtc = _time.GetUtcNow().UtcDateTime,
                    };
                    _db.StudioClients.Add(adopted);
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return adopted;
                    }
                    catch (Exception ex) when (IsKeyConflict(ex))
                    {
                        _db.Entry(adopted).State = EntityState.Detached;
                        continue;
                    }
                }

                var request = await BuildAddClientAsync(userName, reg, fallbackLocationId, ct);
                var claim = new StudioClientLink
                {
                    CallerKey = key, MindbodyClientId = DeterministicClientId(key), State = StudioStates.Pending, CreatedUtc = _time.GetUtcNow().UtcDateTime,
                };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsKeyConflict(ex))
                {
                    // Another request claimed this identity first: wait for it instead of creating a second client.
                    _db.Entry(claim).State = EntityState.Detached;
                    continue;
                }
                return await CreateClientAsync(claim, request, ct);
            }

            // Pending: someone else is creating it.
            var settled = await AwaitClientAsync(link, ct);
            if (settled is not null) return settled;
        }
        throw new StudioException(409, "Your studio profile is being set up; please try again in a moment.");
    }

    private async Task<StudioClientLink> CreateClientAsync(StudioClientLink claim, AddClientRequest request, CancellationToken ct)
    {
        try
        {
            // The id is derived from the identity, so a client already carrying it is this shopper's (the link was lost): adopt it.
            if (await FindClientAsync(claim.MindbodyClientId, ct) is { } already)
            {
                claim.MindbodyClientId = already;
                claim.State = StudioStates.Active;
                await _db.SaveChangesAsync(CancellationToken.None);
                return claim;
            }

            var r = await _gw.WriteAsync((tok, opt, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = tok, Body = request,
            }, opt, c), ct);
            if (!string.IsNullOrWhiteSpace(r.Client?.Id)) claim.MindbodyClientId = r.Client!.Id!;
            claim.State = StudioStates.Active;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio client {ClientId} created", claim.MindbodyClientId);
            return claim;
        }
        catch (StudioUnknownOutcomeException)
        {
            // The connection failed after Mindbody may have created the client: look it up by the id we sent.
            if (await FindClientAsync(claim.MindbodyClientId, CancellationToken.None) is { } found)
            {
                claim.MindbodyClientId = found;
                claim.State = StudioStates.Active;
                await _db.SaveChangesAsync(CancellationToken.None);
                return claim;
            }
            await ReleaseClientClaimAsync(claim);
            throw;
        }
        catch (StudioException ex)
        {
            // The studio refused: nothing was created, so release the claim.
            await ReleaseClientClaimAsync(claim);
            if (ex.Status is 409 || (ex.Status == 400 && (ex.ProviderCode ?? "").Contains("Duplicate", StringComparison.OrdinalIgnoreCase)))
                throw new StudioException(409, "A studio client with these details already exists; please ask the front desk to link it.", ex);
            throw;
        }
    }

    private async Task ReleaseClientClaimAsync(StudioClientLink claim)
    {
        try
        {
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release the studio client claim"); }
    }

    private async Task<StudioClientLink?> AwaitClientAsync(StudioClientLink pending, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(400, ct);
            var now = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(l => l.CallerKey == pending.CallerKey, ct);
            if (now is null) return null;
            if (now.State == StudioStates.Active) return now;
        }
        if (await FindClientAsync(pending.MindbodyClientId, ct) is { } id)
        {
            var row = await _db.StudioClients.FirstAsync(l => l.CallerKey == pending.CallerKey, ct);
            row.MindbodyClientId = id;
            row.State = StudioStates.Active;
            await _db.SaveChangesAsync(ct);
            return row;
        }
        if (_time.GetUtcNow().UtcDateTime - pending.CreatedUtc > TimeSpan.FromSeconds(60))
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(l => l.CallerKey == pending.CallerKey && l.State == StudioStates.Pending, ct);
            if (row is not null) await ReleaseClientClaimAsync(row);
        }
        return null;
    }

    private async Task<string?> FindClientAsync(string clientId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = tok, RequestClientIDs = [clientId], RequestIncludeInactive = true,
        }, opt, c), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<AddClientRequest> BuildAddClientAsync(string userName, StudioRegistration? reg, int? fallbackLocationId, CancellationToken ct)
    {
        reg ??= new StudioRegistration();
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(reg.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(reg.LastName));
        Need("addressLine1", !string.IsNullOrWhiteSpace(reg.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(reg.City));
        Need("state", !string.IsNullOrWhiteSpace(reg.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(reg.PostalCode));
        Need("birthDate", reg.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(reg.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(reg.ReferredBy));
        if ((reg.HomeLocationId ?? fallbackLocationId) is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs your studio profile details: " + string.Join(", ", missing) + ".");
        if (reg.BirthDate!.Value > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "birthDate cannot be in the future.");

        // The values the studio accepts come from the studio itself.
        var locations = await LocationsAsync(ct);
        var homeId = (reg.HomeLocationId ?? fallbackLocationId)!.Value;
        var home = locations.FirstOrDefault(l => l.Id == homeId)
            ?? throw new StudioException(400, $"homeLocationId {homeId} is not a studio location. Valid: " + string.Join(", ", locations.Select(l => $"{l.Id} ({l.Name})")) + ".");
        var referrals = await ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, reg.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, $"referredBy '{reg.ReferredBy}' is not one the studio accepts. Valid: " + string.Join(", ", referrals) + ".");

        // Anything else the site insists on that we do not collect cannot be satisfied.
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BirthDate", "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation", "Email",
        };
        var unmet = (await RequiredFieldsAsync(ct)).Where(f => !provided.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(409, "The studio requires details this app does not collect: " + string.Join(", ", unmet) + ".");

        var user = await _users.FindByNameAsync(userName);
        return new AddClientRequest
        {
            FirstName = reg.FirstName!.Trim(),
            LastName = reg.LastName!.Trim(),
            Email = user?.Email ?? (userName.Contains('@') ? userName : null),
            AddressLine1 = reg.AddressLine1!.Trim(),
            City = reg.City!.Trim(),
            State = reg.State!.Trim(),
            PostalCode = reg.PostalCode!.Trim(),
            BirthDate = DateParam(reg.BirthDate!.Value),
            MobilePhone = reg.MobilePhone!.Trim(),
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = home.Id },
            ReferredBy = referral,
            NewId = DeterministicClientId(CallerKey(userName)),
        };
    }

    // ------------------------------------------------------------------ claims

    private async Task<(StudioBookingClaim Claim, bool Created)> ClaimBookingAsync(string clientKey, string kind, string target, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            var latest = await _db.StudioBookingClaims.AsNoTracking()
                .Where(k => k.ClientKey == clientKey && k.Kind == kind && k.TargetKey == target)
                .OrderByDescending(k => k.Generation).FirstOrDefaultAsync(ct);
            if (latest is not null && latest.State != StudioStates.Cancelled) return (latest, false);

            var claim = new StudioBookingClaim
            {
                ClientKey = clientKey, Kind = kind, TargetKey = target, Generation = (latest?.Generation ?? 0) + 1,
                State = StudioStates.Pending, ExternalId = Guid.NewGuid().ToString("N"), RequestedUtc = _time.GetUtcNow().UtcDateTime,
            };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, true);
            }
            catch (Exception ex) when (IsKeyConflict(ex))
            {
                _db.Entry(claim).State = EntityState.Detached; // the key refused a second claim: read the winner
            }
        }
        throw new StudioException(409, "A booking for this is already being processed; try again shortly.");
    }

    private async Task SetClaimAsync(StudioBookingClaim claim, string state, long? bookingId = null)
    {
        _db.Attach(claim);
        claim.State = state;
        if (bookingId is not null) claim.MindbodyBookingId = bookingId;
        _db.Entry(claim).State = EntityState.Modified;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(StudioBookingClaim claim)
    {
        try
        {
            _db.Attach(claim);
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release a booking claim"); }
    }

    /// <summary>An earlier claim exists: wait for it to finish, then settle it by asking Mindbody. Null means it was stale and released.</summary>
    private async Task<StudioBookingClaim?> SettleExistingAsync(StudioBookingClaim existing, Func<CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        if (existing.State == StudioStates.Booked && existing.MindbodyBookingId is not null) return existing;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(400, ct);
            var now = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(k =>
                k.ClientKey == existing.ClientKey && k.Kind == existing.Kind && k.TargetKey == existing.TargetKey && k.Generation == existing.Generation, ct);
            if (now is null) return null;
            if (now.State == StudioStates.Booked) return now;
            if (now.State == StudioStates.Cancelled) return null;
        }
        if (await reconcile(ct) is { } id)
        {
            await SetClaimAsync(existing, StudioStates.Booked, id);
            return existing;
        }
        if (_time.GetUtcNow().UtcDateTime - existing.RequestedUtc > TimeSpan.FromSeconds(60))
        {
            await ReleaseClaimAsync(existing);
            return null;
        }
        throw new StudioException(409, "A booking for this is already being processed; try again shortly.");
    }

    // ------------------------------------------------------------------ 3a. book a class

    public Task<StudioBookingResponse> BookClassAsync(string userName, StudioClassBookingRequest request, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var cl = await FindClassAsync(request.ClassId, shopperView: true, zone, ct);
            var link = await EnsureClientAsync(userName, request, cl.Location?.Id, mayCreate: true, ct);
            return await BookClassForAsync(link, cl, zone, ct);
        });

    public Task<StudioBookingResponse> AdminBookClassAsync(StudioAdminClassBookingRequest request, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "shopper is required.");
            var shopper = await _users.FindByNameAsync(request.Shopper.Trim()) ?? await _users.FindByEmailAsync(request.Shopper.Trim())
                ?? throw new StudioException(404, $"No shopper '{request.Shopper}'.");
            var zone = await SiteZoneAsync(ct);
            var cl = await FindClassAsync(request.ClassId, shopperView: false, zone, ct);
            var link = await EnsureClientAsync(shopper.UserName!, request, cl.Location?.Id, mayCreate: HasRegistration(request), ct);
            return await BookClassForAsync(link, cl, zone, ct);
        });

    private static bool HasRegistration(StudioRegistration r) => !string.IsNullOrWhiteSpace(r.FirstName) || !string.IsNullOrWhiteSpace(r.LastName);

    private async Task<Class> FindClassAsync(int classId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayAt(zone, _time);
        var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = tok,
            RequestClassIds = [classId],
            RequestStartDateTime = DateParam(today.AddDays(shopperView ? -1 : -400)),
            RequestEndDateTime = DateParam(today.AddDays(400)),
            RequestHideCanceledClasses = shopperView,
            RequestSchedulingWindow = shopperView ? true : null,
            RequestLimit = 10,
        }, opt, c), ct);
        var cl = r.Classes?.FirstOrDefault(x => x.Id == classId)
            ?? throw new StudioException(404, shopperView ? $"Class {classId} is not open for booking." : $"Class {classId} is not in the timetable.");
        if (shopperView && ToOfferedClass(cl, zone, _time.GetUtcNow(), DateOnly.MinValue, DateOnly.MaxValue) is null)
            throw new StudioException(409, $"Class {classId} is not open for booking (cancelled, full, already started or not offered online).");
        return cl;
    }

    private async Task<StudioBookingResponse> BookClassForAsync(StudioClientLink link, Class cl, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cl.Id!.Value;
        var target = classId.ToString(CultureInfo.InvariantCulture);
        StudioBookingClaim claim;
        for (var round = 0; ; round++)
        {
            var (c, created) = await ClaimBookingAsync(link.MindbodyClientId, StudioKinds.Class, target, ct);
            if (!created)
            {
                var settled = await SettleExistingAsync(c, rc => FindClassVisitAsync(link.MindbodyClientId, classId, zone, rc), ct);
                if (settled is null && round < 2) continue;
                if (settled?.MindbodyBookingId is { } existingId) return ClassBooking(existingId, cl, zone);
                throw new StudioException(409, "A booking for this class is already being processed; try again shortly.");
            }
            claim = c;
            break;
        }

        try
        {
            // Mindbody does not refuse a second booking for the same client and class, so look before writing.
            if (await FindClassVisitAsync(link.MindbodyClientId, classId, zone, ct) is { } alreadyBooked)
            {
                await SetClaimAsync(claim, StudioStates.Booked, alreadyBooked);
                return ClassBooking(alreadyBooked, cl, zone);
            }

            var r = await _gw.WriteAsync((tok, opt, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddClientToClassRequest { ClientId = link.MindbodyClientId, ClassId = classId, Test = false },
            }, opt, c), ct);
            var visitId = r.Visit?.Id ?? throw new StudioUnknownOutcomeException("The studio did not confirm the booking.");
            await SetClaimAsync(claim, StudioStates.Booked, visitId);
            _logger.LogInformation("Class {ClassId} booked for studio client {ClientId} (visit {VisitId})", classId, link.MindbodyClientId, visitId);
            return ClassBooking(visitId, cl, zone);
        }
        catch (StudioUnknownOutcomeException)
        {
            if (await FindClassVisitAsync(link.MindbodyClientId, classId, zone, CancellationToken.None) is { } visitId)
            {
                await SetClaimAsync(claim, StudioStates.Booked, visitId);
                return ClassBooking(visitId, cl, zone);
            }
            await ReleaseClaimAsync(claim);
            throw;
        }
        catch (StudioException ex)
        {
            // Refused: nothing was booked. A client who is already in the class is a success, not a failure.
            if ((ex.ProviderCode ?? "").Contains("Already", StringComparison.OrdinalIgnoreCase)
                && await FindClassVisitAsync(link.MindbodyClientId, classId, zone, CancellationToken.None) is { } visitId)
            {
                await SetClaimAsync(claim, StudioStates.Booked, visitId);
                return ClassBooking(visitId, cl, zone);
            }
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    private static StudioBookingResponse ClassBooking(long visitId, Class cl, TimeZoneInfo zone)
        => new(visitId, StudioKinds.Class, "booked", cl.Id, null,
            cl.StartDateTime is { } s ? AtSite(s, zone) : null, cl.EndDateTime is { } e ? AtSite(e, zone) : null);

    private static bool IsCancelled(object? status)
        => status?.ToString() is { } s && s.Contains("ancel", StringComparison.OrdinalIgnoreCase);

    /// <summary>The visit id of the client's live booking in the class, or null.</summary>
    private async Task<long?> FindClassVisitAsync(string clientId, int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await ScheduleAsync(clientId, zone, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v.AppointmentStatus))?.Id;
    }

    private async Task<IReadOnlyList<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayAt(zone, _time);
        return await PageAllAsync<VisitWithWaitlistInfo>(async (off, c) =>
        {
            var r = await _gw.ReadAsync((tok, opt, ct2) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = DateParam(today.AddDays(-2)),
                RequestEndDate = DateParam(today.AddDays(400)),
                RequestLimit = PageSize,
                RequestOffset = off,
            }, opt, ct2), c);
            return (r.Visits ?? [], r.PaginationResponse?.TotalResults);
        }, ct);
    }

    // ------------------------------------------------------------------ 3b. book an appointment

    public Task<StudioBookingResponse> BookAppointmentAsync(string userName, StudioAppointmentBookingRequest request, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var type = await RequireSessionTypeAsync(request.SessionTypeId, ct);
            var minutes = SessionMinutes(type);

            var startLocal = TimeZoneInfo.ConvertTime(request.StartTime, zone);
            var wall = DateTime.SpecifyKind(startLocal.DateTime, DateTimeKind.Unspecified);
            if (startLocal <= _time.GetUtcNow()) throw new StudioException(400, "startTime must be in the future.");

            var grid = await GridAsync(request.SessionTypeId, ct);
            if (!grid.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(400, "startTime is not a time this session can start; use a time from the slots list.");

            var open = await FindOpenAvailabilityAsync(request, wall, zone, ct);
            var link = await EnsureClientAsync(userName, request, open.Location?.Id, mayCreate: true, ct);

            var target = $"{request.SessionTypeId}|{wall:yyyyMMddTHHmm}";
            StudioBookingClaim claim;
            for (var round = 0; ; round++)
            {
                var (c, created) = await ClaimBookingAsync(link.MindbodyClientId, StudioKinds.Appointment, target, ct);
                if (!created)
                {
                    var settled = await SettleExistingAsync(c, rc => FindAppointmentAsync(link.MindbodyClientId, c.ExternalId, wall, zone, rc), ct);
                    if (settled is null && round < 2) continue;
                    if (settled?.MindbodyBookingId is { } existingId) return AppointmentBooking(existingId, request.SessionTypeId, wall, minutes, zone);
                    throw new StudioException(409, "A booking for this session is already being processed; try again shortly.");
                }
                claim = c;
                break;
            }

            try
            {
                var r = await _gw.WriteAsync((tok, opt, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = link.MindbodyClientId,
                        LocationId = open.Location!.Id!.Value,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = open.Staff!.Id,
                        StartDateTime = Instant(wall, zone),
                        PartnerExternalId = claim.ExternalId,
                        Test = false,
                    },
                }, opt, c), ct);
                var id = r.Appointment?.Id ?? throw new StudioUnknownOutcomeException("The studio did not confirm the booking.");
                await SetClaimAsync(claim, StudioStates.Booked, id);
                _logger.LogInformation("Appointment {AppointmentId} booked for studio client {ClientId}", id, link.MindbodyClientId);
                return AppointmentBooking(id, request.SessionTypeId, wall, minutes, zone);
            }
            catch (StudioUnknownOutcomeException)
            {
                if (await FindAppointmentAsync(link.MindbodyClientId, claim.ExternalId, wall, zone, CancellationToken.None) is { } id)
                {
                    await SetClaimAsync(claim, StudioStates.Booked, id);
                    return AppointmentBooking(id, request.SessionTypeId, wall, minutes, zone);
                }
                await ReleaseClaimAsync(claim);
                throw;
            }
            catch (StudioException)
            {
                await ReleaseClaimAsync(claim);
                throw;
            }
        });

    private static StudioBookingResponse AppointmentBooking(long id, int sessionTypeId, DateTime wall, int minutes, TimeZoneInfo zone)
    {
        var end = wall.AddMinutes(minutes);
        return new StudioBookingResponse(id, StudioKinds.Appointment, "booked", null, sessionTypeId,
            new DateTimeOffset(wall, zone.GetUtcOffset(wall)), new DateTimeOffset(end, zone.GetUtcOffset(end)));
    }

    /// <summary>A trainer who is free at the wanted start (and the location/trainer the shopper asked for, if any).</summary>
    private async Task<Availability> FindOpenAvailabilityAsync(StudioAppointmentBookingRequest request, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = wall.Date;
        var all = await PageAllAsync<Availability>(async (off, c) =>
        {
            var r = await _gw.ReadAsync((tok, opt, ct2) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = Instant(day, zone),
                RequestEndDate = Instant(day.AddHours(23).AddMinutes(59), zone),
                RequestStaffIds = request.StaffId is { } s ? [s] : null,
                RequestLocationIds = request.LocationId is { } l ? [l] : null,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, opt, ct2), c);
            return (r.Availabilities ?? [], r.PaginationResponse?.TotalResults);
        }, ct);

        foreach (var a in all)
        {
            if (a.StartDateTime is null || a.Staff?.Id is null || a.Location?.Id is null) continue;
            var from = a.StartDateTime.Value.DateTime;
            var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
            if (lastStart is null || wall < from || wall > lastStart) continue;
            if (request.StaffId is { } sid && a.Staff.Id != sid) continue;
            if (request.LocationId is { } lid && a.Location.Id != lid) continue;
            return a;
        }
        throw new StudioException(409, "No trainer is free at that time any more; choose another slot.");
    }

    private async Task<long?> FindAppointmentAsync(string clientId, string externalId, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = tok,
            RequestClientId = clientId,
            RequestStartDate = Instant(wall.Date, zone),
            RequestEndDate = Instant(wall.Date.AddHours(23).AddMinutes(59), zone),
            RequestLimit = PageSize,
        }, opt, c), ct);
        return r.Appointments?.FirstOrDefault(a => a.PartnerExternalId == externalId && !IsCancelled(a.Status))?.Id;
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancelResponse> CancelClassAsync(string userName, long bookingId, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var link = await ExistingClientAsync(userName, ct);
            if (link is null) throw new StudioException(404, "Booking not found.");

            // Ownership: a booking this app made for this client, or one in this client's own studio schedule.
            var mine = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(k =>
                k.ClientKey == link.MindbodyClientId && k.Kind == StudioKinds.Class && k.MindbodyBookingId == bookingId, ct);
            int? classId = mine is not null ? int.Parse(mine.TargetKey, CultureInfo.InvariantCulture) : null;
            if (classId is null)
            {
                var visit = (await ScheduleAsync(link.MindbodyClientId, zone, ct)).FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);
                classId = visit?.ClassId;
            }
            if (classId is null) throw new StudioException(404, "Booking not found.");

            return await CancelAsync(StudioKinds.Class, bookingId, ct,
                write: async c =>
                {
                    await _gw.WriteAsync((tok, opt, ct2) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId.Value, ClientId = link.MindbodyClientId, VisitId = (int)bookingId, Test = false,
                        },
                    }, opt, ct2), c);
                },
                isDone: async c =>
                {
                    var visits = await ScheduleAsync(link.MindbodyClientId, zone, c);
                    return !visits.Any(v => v.Id == bookingId && !IsCancelled(v.AppointmentStatus));
                },
                booking: mine);
        });

    public Task<StudioCancelResponse> CancelAppointmentAsync(string userName, long bookingId, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var zone = await SiteZoneAsync(ct);
            var link = await ExistingClientAsync(userName, ct);
            if (link is null) throw new StudioException(404, "Booking not found.");

            var mine = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(k =>
                k.ClientKey == link.MindbodyClientId && k.Kind == StudioKinds.Appointment && k.MindbodyBookingId == bookingId, ct);
            if (mine is null)
            {
                var found = await GetAppointmentAsync(bookingId, ct);
                if (found is null || !string.Equals(found.ClientId, link.MindbodyClientId, StringComparison.OrdinalIgnoreCase))
                    throw new StudioException(404, "Booking not found.");
            }

            return await CancelAsync(StudioKinds.Appointment, bookingId, ct,
                write: async c =>
                {
                    await _gw.WriteAsync((tok, opt, ct2) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", Test = false },
                    }, opt, ct2), c);
                },
                // A cancelled appointment may no longer be listed at all; the caller's ownership was checked before this.
                isDone: async c => (await GetAppointmentAsync(bookingId, c)) is not { } a || IsCancelled(a.Status),
                booking: mine);
        });

    private async Task<MindbodyPublicApi.Models.Appointment?> GetAppointmentAsync(long id, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = tok, RequestAppointmentIds = [checked((int)id)], RequestLimit = 5,
        }, opt, c), ct);
        return r.Appointments?.FirstOrDefault(a => a.Id == id);
    }

    /// <summary>
    /// claim -> Mindbody call -> record. A repeated cancel of a booking that is already cancelled answers success.
    /// </summary>
    private async Task<StudioCancelResponse> CancelAsync(string kind, long bookingId, CancellationToken ct,
        Func<CancellationToken, Task> write, Func<CancellationToken, Task<bool>> isDone, StudioBookingClaim? booking)
    {
        var done = new StudioCancelResponse(bookingId, kind, "cancelled");
        var claim = new StudioCancelClaim { Kind = kind, MindbodyBookingId = bookingId, State = StudioStates.Pending, RequestedUtc = _time.GetUtcNow().UtcDateTime };
        _db.StudioCancelClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsKeyConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(k => k.Kind == kind && k.MindbodyBookingId == bookingId, ct);
            if (existing is { State: StudioStates.Cancelled }) return done;
            for (var i = 0; i < 20 && existing is { State: StudioStates.Pending }; i++)
            {
                await Task.Delay(400, ct);
                existing = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(k => k.Kind == kind && k.MindbodyBookingId == bookingId, ct);
            }
            if (existing is null) return await CancelAsync(kind, bookingId, ct, write, isDone, booking);
            if (existing.State == StudioStates.Cancelled || await isDone(ct))
            {
                await FinishCancelAsync(existing, kind, bookingId);
                return done;
            }
            throw new StudioException(409, "This booking is already being cancelled; try again shortly.");
        }

        try
        {
            await write(ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            if (await isDone(CancellationToken.None))
            {
                await FinishCancelAsync(claim, kind, bookingId);
                return done;
            }
            await ReleaseCancelClaimAsync(claim);
            throw;
        }
        catch (StudioException)
        {
            // Refused. If the booking is in fact already gone, that is the outcome the shopper wanted.
            if (await isDone(CancellationToken.None))
            {
                await FinishCancelAsync(claim, kind, bookingId);
                return done;
            }
            await ReleaseCancelClaimAsync(claim);
            throw;
        }

        await FinishCancelAsync(claim, kind, bookingId);
        _logger.LogInformation("{Kind} booking {BookingId} cancelled", kind, bookingId);
        return done;
    }

    private async Task FinishCancelAsync(StudioCancelClaim claim, string kind, long bookingId)
    {
        _db.Attach(claim);
        claim.State = StudioStates.Cancelled;
        _db.Entry(claim).State = EntityState.Modified;
        // The booking claims for this booking are over, so the shopper can book the same thing again.
        var rows = await _db.StudioBookingClaims.Where(k => k.Kind == kind && k.MindbodyBookingId == bookingId).ToListAsync(CancellationToken.None);
        foreach (var row in rows) row.State = StudioStates.Cancelled;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCancelClaimAsync(StudioCancelClaim claim)
    {
        try
        {
            _db.Attach(claim);
            _db.StudioCancelClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release a cancel claim"); }
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken requestAborted)
        => RunAsync(requestAborted, async ct =>
        {
            var all = new List<Staff>();
            var truncated = false;
            int? total = null;
            for (var page = 0; ; page++)
            {
                if (page >= MaxPages) { truncated = true; break; }
                var off = all.Count;
                var r = await _gw.ReadAsync((tok, opt, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = tok, RequestIncludeInactive = includeInactive ? true : null,
                    RequestLimit = PageSize, RequestOffset = off,
                }, opt, c), ct);
                total = r.PaginationResponse?.TotalResults;
                var items = r.StaffMembers ?? [];
                all.AddRange(items);
                if (items.Count == 0 || (total is { } t && all.Count >= t)) break;
            }

            var trainers = all
                .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
                .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active ?? false,
                    s.ClassTeacher ?? false, s.AppointmentInstructor ?? false, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                    s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl))
                .ToList();
            return new StudioTrainerListResponse(trainers, truncated, total);
        });
}
