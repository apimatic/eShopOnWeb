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
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features: classes, session times, bookings and trainers, backed by Mindbody.</summary>
public class StudioService
{
    private const string ISO = "yyyy-MM-dd'T'HH:mm:sszzz";
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _gw;
    private readonly CatalogContext _db;
    private readonly IMemoryCache _cache;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, CatalogContext db, IMemoryCache cache, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _gw = gw;
        _db = db;
        _cache = cache;
        _users = users;
        _logger = logger;
    }

    private string Site => _gw.SiteId;
    private StudioSettings Cfg => _gw.Settings;

    // ------------------------------------------------------------------ time helpers

    /// <summary>
    /// Mindbody sends times as site-local wall-clock strings with no offset; the SDK reads them with whatever
    /// offset it assumes, so only the wall clock (DateTime) is trusted and the site zone supplies the offset.
    /// </summary>
    private static string Iso(DateTime wall, TimeZoneInfo tz)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall)).ToString(ISO, CultureInfo.InvariantCulture);
    }

    /// <summary>
/// A date filter for the studio. The SDK always writes UTC ("...Z") and the studio converts that instant to
/// its own zone before taking the date, so midnight UTC lands on the previous day for a studio west of UTC.
/// Noon UTC keeps the calendar date for every zone from UTC-12 to UTC+11.
/// </summary>
private static DateTimeOffset UtcNoon(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    private async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:tz", out TimeZoneInfo? cached) && cached is not null) return cached;
        var name = await _gw.RunAsync(async (token, c) =>
        {
            // GetSites has no siteId member on its request record: the header goes in per-call request options.
            var sites = await _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = int.TryParse(Site, out var id) ? new[] { id } : null,
            }, new RequestOptions { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("siteId", Site) } }, c);
            return sites.Sites?.FirstOrDefault()?.TimeZone;
        }, ct);
        TimeZoneInfo? tz = null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            try { tz = TimeZoneInfo.FindSystemTimeZoneById(name); }
            catch (TimeZoneNotFoundException)
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var win))
                {
                    try { tz = TimeZoneInfo.FindSystemTimeZoneById(win); } catch (TimeZoneNotFoundException) { }
                }
            }
        }
        if (tz is null)
        {
            _logger.LogError("The studio's time zone '{Zone}' is not known on this host", name);
            throw new StudioException(502, "The studio's time zone could not be determined.");
        }
        _cache.Set("studio:tz", tz, CacheTtl);
        return tz;
    }

    private static DateTime SiteNow(DateTimeOffset utcNow, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(utcNow, tz).DateTime;

    // ------------------------------------------------------------------ paging

    private async Task<(List<T> Items, bool Partial, int? Next)> ReadAllAsync<T>(
        Func<string, int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? PageSize, int? Total)>> fetch,
        CancellationToken ct, int startOffset = 0)
    {
        return await _gw.RunAsync(async (token, c) =>
        {
            var all = new List<T>();
            var offset = startOffset;
            for (var page = 0; page < Math.Max(1, Cfg.MaxPages); page++)
            {
                var (items, pageSize, total) = await fetch(token, offset, Cfg.PageSize, c);
                var count = items?.Count ?? 0;
                if (items is not null) all.AddRange(items);
                offset += pageSize is > 0 ? pageSize.Value : count;
                if (count == 0 || total is null || offset >= total) return (all, false, (int?)null);
            }
            return (all, true, (int?)offset); // stopped at the page cap with more left
        }, ct);
    }

    private static void CheckRange(DateOnly from, DateOnly to, StudioSettings cfg)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > cfg.MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {cfg.MaxRangeDays} days.");
    }

    // ------------------------------------------------------------------ 1. classes

    private static bool IsFull(MindbodyPublicApi.Models.Class k) =>
        (k.MaxCapacity is > 0 && (k.TotalBooked ?? 0) >= k.MaxCapacity) ||
        (k.WebCapacity is > 0 && (k.WebBooked ?? 0) >= k.WebCapacity);

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var tz = await SiteZoneAsync(ct);
        var now = SiteNow(_gw.UtcNow, tz);
        var start = from ?? DateOnly.FromDateTime(now);
        var end = to ?? (from is null ? start.AddDays(7) : start.AddDays(7));
        if (to is null && from is not null) end = start.AddDays(7);
        CheckRange(start, end, Cfg);

        var (classes, partial, next) = await ReadAllAsync<MindbodyPublicApi.Models.Class>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = UtcNoon(start),
                RequestEndDateTime = UtcNoon(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);

        var result = classes
            .Where(k => k.Id is not null && k.StartDateTime is not null && k.EndDateTime is not null)
            .Where(k => k.Active != false && k.IsCanceled != true && !IsFull(k))
            .Where(k => k.EndDateTime!.Value.DateTime > now)
            .OrderBy(k => k.StartDateTime!.Value.DateTime)
            .Select(k => new StudioClassDto(k.Id!.Value, k.ClassDescription?.Name,
                Iso(k.StartDateTime!.Value.DateTime, tz), Iso(k.EndDateTime!.Value.DateTime, tz),
                k.Location?.Id, k.Location?.Name, k.Staff?.DisplayName ?? k.Staff?.Name,
                k.MaxCapacity is > 0 ? k.MaxCapacity - (k.TotalBooked ?? 0) : null))
            .ToList();
        return new StudioClassListResponse(result, partial, next);
    }

    // ------------------------------------------------------------------ 2. session times

    private async Task<List<SessionType>> SessionTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:sessiontypes", out List<SessionType>? cached) && cached is not null) return cached;
        var (items, partial, _) = await ReadAllAsync<SessionType>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!partial) _cache.Set("studio:sessiontypes", items, CacheTtl);
        return items;
    }

    private async Task<SessionType> AppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var st = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (st is null) throw new StudioException(404, "That session type is not offered.");
        if (st.Type?.ToString() != "Appointment" || st.DefaultTimeLength is null or <= 0)
            throw new StudioException(422, "That session type is not a one-to-one session.");
        return st;
    }

    private async Task<List<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var strings = await _gw.RunAsync(async (token, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = Site, Authorization = token, RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: c);
            return r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        }, ct);
        var times = new List<TimeOnly>();
        foreach (var s in strings ?? Array.Empty<string>())
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t))
            {
                _logger.LogError("Unreadable session time '{Time}' from the studio", s);
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            }
            times.Add(t);
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' are required.");
        CheckRange(from.Value, to.Value, Cfg);
        var tz = await SiteZoneAsync(ct);
        var st = await AppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var grid = await GridAsync(sessionTypeId.Value, ct);
        var now = SiteNow(_gw.UtcNow, tz);
        var slots = new List<StudioSlotDto>();
        for (var d = from.Value; d <= to.Value; d = d.AddDays(1))
        {
            foreach (var t in grid)
            {
                var start = d.ToDateTime(t);
                if (start <= now) continue;
                slots.Add(new StudioSlotDto(Iso(start, tz), Iso(start.AddMinutes(st.DefaultTimeLength!.Value), tz)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId.Value, slots);
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, partial, next) = await ReadAllAsync<Staff>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        var list = staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone,
            s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.Country, s.PostalCode, s.Bio, s.ImageUrl, s.Active)).ToList();
        return new StudioTrainerListResponse(list, partial, next);
    }

    // ------------------------------------------------------------------ studio client (once per eShop identity)

    private async Task<HashSet<int>> LocationIdsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:locations", out HashSet<int>? cached) && cached is not null) return cached;
        var (items, partial, _) = await ReadAllAsync<Location>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        var ids = items.Where(l => l.Id is not null).Select(l => l.Id!.Value).ToHashSet();
        if (!partial) _cache.Set("studio:locations", ids, CacheTtl);
        return ids;
    }

    private async Task<HashSet<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out HashSet<string>? cached) && cached is not null) return cached;
        var types = await _gw.RunAsync(async (token, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                SiteId = Site, Authorization = token, RequestIncludeInactive = false,
            }, cancellationToken: c);
            return r.ReferralTypes;
        }, ct);
        var set = new HashSet<string>(types ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        _cache.Set("studio:referrals", set, CacheTtl);
        return set;
    }

    private static string NewClientId(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.ToUpperInvariant()));
        return "es" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private async Task ValidateDetailsAsync(StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need("firstName", d.FirstName); Need("lastName", d.LastName); Need("addressLine1", d.AddressLine1);
        Need("city", d.City); Need("state", d.State); Need("postalCode", d.PostalCode);
        if (d.BirthDate is null) missing.Add("birthDate");
        Need("mobilePhone", d.MobilePhone); Need("referredBy", d.ReferredBy);
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");
        if (d.BirthDate!.Value > DateOnly.FromDateTime(_gw.UtcNow.UtcDateTime))
            throw new StudioException(400, "'birthDate' is in the future.");
        if (!(await LocationIdsAsync(ct)).Contains(d.HomeLocationId!.Value))
            throw new StudioException(400, "'homeLocationId' is not a studio location.");
        if (!(await ReferralTypesAsync(ct)).Contains(d.ReferredBy!.Trim()))
            throw new StudioException(400, "'referredBy' is not one of the studio's referral types.");
    }

    private async Task<string?> FindClientAsync(string clientId, CancellationToken ct)
    {
        var found = await _gw.RunAsync(async (token, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestClientIDs = new[] { clientId },
            }, cancellationToken: c);
            return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase));
        }, ct);
        return found?.Id;
    }

    /// <summary>What the store raises on a second insert of a key: DbUpdateException (SQL Server); the in-memory provider throws its own.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private bool IsStale(DateTimeOffset since) => _gw.UtcNow - since > TimeSpan.FromSeconds(Cfg.RequestBudgetSeconds * 2);

    /// <summary>The studio client of this eShop identity, created at most once.</summary>
    private async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails details, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (existing is { State: StudioClient.CREATED }) return existing;

            if (existing is not null)
            {
                // Another request (or an earlier one whose outcome was unknown) claimed the creation.
                if (await FindClientAsync(existing.MindbodyClientId, ct) is { } found)
                {
                    await MarkClientCreatedAsync(userName, found, ct);
                    return (await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, ct));
                }
                if (!IsStale(existing.CreatedAt))
                    throw new StudioException(409, "Your studio profile is being set up; try again shortly.");
                // never became a client at the studio: release the claim and claim again
                await DropClientClaimAsync(userName, ct);
                continue;
            }

            await ValidateDetailsAsync(details, ct);
            var claim = new StudioClient
            {
                UserName = userName,
                MindbodyClientId = NewClientId(userName),
                HomeLocationId = details.HomeLocationId!.Value,
                State = StudioClient.CREATING,
                CreatedAt = _gw.UtcNow,
            };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached; // the store refused the second claim; use the first
                continue;
            }

            try
            {
                var created = await _gw.RunAsync(async (token, c) =>
                {
                    var r = await _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                    {
                        SiteId = Site,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = details.FirstName!.Trim(),
                            LastName = details.LastName!.Trim(),
                            Email = userName.Contains('@') ? userName : null,
                            AddressLine1 = details.AddressLine1!.Trim(),
                            City = details.City!.Trim(),
                            State = details.State!.Trim(),
                            PostalCode = details.PostalCode!.Trim(),
                            BirthDate = UtcNoon(details.BirthDate!.Value),
                            MobilePhone = details.MobilePhone!.Trim(),
                            ReferredBy = details.ReferredBy!.Trim(),
                            HomeLocation = new Location { Id = details.HomeLocationId },
                            NewId = claim.MindbodyClientId,
                        },
                    }, NoRetry, c);
                    return r.Client?.Id;
                }, ct);
                await MarkClientCreatedAsync(userName, created ?? claim.MindbodyClientId, ct);
                return await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, ct);
            }
            catch (StudioOutcomeUnknownException)
            {
                // The studio may have created the client: settle it by looking the client up by the id we sent.
                if (await FindClientAsync(claim.MindbodyClientId, ct) is { } found)
                {
                    await MarkClientCreatedAsync(userName, found, ct);
                    return await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, ct);
                }
                throw; // claim stays Creating: later requests re-read, and release it once stale
            }
            catch (StudioException)
            {
                // refused: the client may already exist from an earlier attempt (same NewId); adopt it, else release the claim
                if (await FindClientAsync(claim.MindbodyClientId, ct) is { } already)
                {
                    await MarkClientCreatedAsync(userName, already, ct);
                    return await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, ct);
                }
                await DropClientClaimAsync(userName, ct);
                throw;
            }
        }
        throw new StudioException(409, "Your studio profile is being set up; try again shortly.");
    }

    private async Task MarkClientCreatedAsync(string userName, string clientId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is null) return;
        row.State = StudioClient.CREATED;
        row.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(ct);
    }

    private async Task DropClientClaimAsync(string userName, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName && c.State == StudioClient.CREATING, ct);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ booking claims

    private enum Claim { Mine, Done }

    /// <summary>
    /// Claims the booking key before the SDK call. Returns Mine when this request must make the call, Done with
    /// the existing booked row when it was already made (a repeat of the same request).
    /// </summary>
    private async Task<(Claim Claim, StudioBooking Row)> ClaimBookingAsync(StudioBooking wanted, Func<StudioBooking, Task<bool>> reconcile, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            _db.StudioBookings.Add(wanted);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (Claim.Mine, wanted);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(wanted).State = EntityState.Detached;
            }

            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == wanted.Key, ct);
            if (row is null) continue;
            if (row.UserName != wanted.UserName) throw new StudioException(409, "That booking is not available.");
            switch (row.State)
            {
                case StudioBooking.BOOKED:
                    return (Claim.Done, row);
                case StudioBooking.BOOKING:
                    if (await reconcile(row)) { row.State = StudioBooking.BOOKED; await SaveRowAsync(row, ct); return (Claim.Done, row); }
                    if (!IsStale(row.UpdatedAt)) throw new StudioException(409, "This booking is already being made; try again shortly.");
                    if (await TakeAsync(row, StudioBooking.BOOKING, wanted, ct)) return (Claim.Mine, row);
                    break;
                case StudioBooking.CANCELLED:
                    if (await TakeAsync(row, StudioBooking.CANCELLED, wanted, ct)) return (Claim.Mine, row);
                    break;
                default:
                    throw new StudioException(409, "This booking is being cancelled; try again shortly.");
            }
            _db.ChangeTracker.Clear();
        }
        throw new StudioException(409, "This booking is already being made; try again shortly.");
    }

    /// <summary>Atomically moves a row from a state to Booking (State is the concurrency token): one caller wins.</summary>
    private async Task<bool> TakeAsync(StudioBooking row, string fromState, StudioBooking wanted, CancellationToken ct)
    {
        row.State = StudioBooking.BOOKING;
        row.VisitId = null; row.AppointmentId = null;
        row.StartTime = wanted.StartTime; row.EndTime = wanted.EndTime;
        row.MindbodyClientId = wanted.MindbodyClientId;
        row.UpdatedAt = _gw.UtcNow;
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return false; }
    }

    private async Task SaveRowAsync(StudioBooking row, CancellationToken ct)
    {
        row.UpdatedAt = _gw.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseAsync(StudioBooking row, string toState, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var current = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == row.Key, ct);
        if (current is null) return;
        try
        {
            if (toState == StudioBooking.BOOKING) // nothing was ever booked: drop the claim
            {
                if (current.State != StudioBooking.BOOKING) return;
                _db.StudioBookings.Remove(current);
            }
            else
            {
                current.State = toState;
                current.UpdatedAt = _gw.UtcNow;
            }
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear(); // someone else already moved it on
        }
    }

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateOnly day, CancellationToken ct)
    {
        var (visits, _, _) = await ReadAllAsync<VisitWithWaitlistInfo>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = Site, Authorization = token, RequestClientId = clientId,
                RequestStartDate = UtcNoon(day), RequestEndDate = UtcNoon(day), RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Visits, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        return visits;
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true || v.AppointmentStatus?.ToString() is "Cancelled" or "LateCancelled";

    private static DateOnly DayOf(string? iso) =>
        DateOnly.FromDateTime(DateTimeOffset.Parse(iso!, CultureInfo.InvariantCulture).DateTime);

    private static StudioBookingResponse ToResponse(StudioBooking b, string status) =>
        new(b.BookingId ?? 0, b.Kind, status, b.ClassId, null, b.StartTime, b.EndTime);

    // ------------------------------------------------------------------ 3/6. book a class

    public async Task<StudioBookingResponse> BookClassAsync(string userName, ClassBookingRequest req, bool admin, CancellationToken ct)
    {
        if (req.ClassId is null) throw new StudioException(400, "'classId' is required.");
        var classId = req.ClassId.Value;
        var tz = await SiteZoneAsync(ct);
        var now = SiteNow(_gw.UtcNow, tz);
        var today = DateOnly.FromDateTime(now);

        // The class must be one on offer: the shopper's list rules, or (staff) any class still in the timetable.
        var (found, _, _) = await ReadAllAsync<MindbodyPublicApi.Models.Class>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site, Authorization = token,
                RequestStartDateTime = UtcNoon(today),
                RequestEndDateTime = UtcNoon(today.AddDays(Cfg.TimetableDays)),
                RequestClassIds = new[] { classId },
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = admin ? null : true,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        var cls = found.FirstOrDefault(k => k.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null || cls.IsCanceled == true || cls.EndDateTime.Value.DateTime <= now)
            throw new StudioException(404, "That class is not available.");
        if (!admin && (cls.Active == false || IsFull(cls)))
            throw new StudioException(409, cls.Active == false ? "That class is not available." : "That class is full.");

        var client = await EnsureClientAsync(userName, req, ct);
        var start = Iso(cls.StartDateTime.Value.DateTime, tz);
        var end = Iso(cls.EndDateTime.Value.DateTime, tz);
        var wanted = new StudioBooking
        {
            Key = $"class:{userName.ToUpperInvariant()}:{classId}",
            UserName = userName, Kind = StudioBooking.CLASS, State = StudioBooking.BOOKING,
            MindbodyClientId = client.MindbodyClientId, ClassId = classId, StartTime = start, EndTime = end,
            UpdatedAt = _gw.UtcNow,
        };

        async Task<bool> Reconcile(StudioBooking row)
        {
            var visit = (await ScheduleAsync(client.MindbodyClientId, DayOf(row.StartTime), ct))
                .FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v));
            if (visit?.Id is null) return false;
            row.VisitId = visit.Id;
            return true;
        }

        var (claim, row) = await ClaimBookingAsync(wanted, Reconcile, ct);
        if (claim == Claim.Done) return ToResponse(row, "booked");

        try
        {
            var visitId = await _gw.RunAsync(async (token, c) =>
            {
                var r = await _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = Site, Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = client.MindbodyClientId, ClassId = classId },
                }, NoRetry, c);
                return r.Visit?.Id;
            }, ct);
            if (visitId is null) throw new StudioOutcomeUnknownException("The studio did not report the booking.");
            row.VisitId = visitId;
            row.State = StudioBooking.BOOKED;
            await SaveRowAsync(row, ct);
        }
        catch (StudioOutcomeUnknownException)
        {
            // The booking may exist at the studio: settle it from the client's schedule.
            if (await Reconcile(row))
            {
                row.State = StudioBooking.BOOKED;
                await SaveRowAsync(row, ct);
            }
            else throw; // claim stays; a repeat of the request settles it
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, StudioBooking.BOOKING, ct);
            throw;
        }
        _logger.LogInformation("Class {ClassId} booked for a shopper, visit {VisitId}", classId, row.VisitId);
        return ToResponse(row, "booked");
    }

    public async Task<StudioBookingResponse> BookClassForShopperAsync(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.UserName)) throw new StudioException(400, "'userName' is required.");
        var user = await _users.FindByNameAsync(req.UserName.Trim());
        if (user?.UserName is null) throw new StudioException(404, "There is no such shopper.");
        return await BookClassAsync(user.UserName, req, admin: true, ct);
    }

    // ------------------------------------------------------------------ 3. book an appointment

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, AppointmentBookingRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.StartTime is null) throw new StudioException(400, "'startTime' is required.");
        var tz = await SiteZoneAsync(ct);
        var st = await AppointmentSessionTypeAsync(req.SessionTypeId.Value, ct);
        var wall = TimeZoneInfo.ConvertTime(req.StartTime.Value, tz).DateTime;
        wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, wall.Second);
        if (wall <= SiteNow(_gw.UtcNow, tz)) throw new StudioException(400, "'startTime' is in the past.");
        var grid = await GridAsync(req.SessionTypeId.Value, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(wall)))
            throw new StudioException(409, "That is not a time a session can start.");
        var day = DateOnly.FromDateTime(wall);

        // The trainer must be free then.
        var (avail, _, _) = await ReadAllAsync<Availability>(async (token, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestSessionTypeIds = new[] { req.SessionTypeId.Value },
                RequestStartDate = UtcNoon(day), RequestEndDate = UtcNoon(day),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse?.PageSize, r.PaginationResponse?.TotalResults);
        }, ct);
        var slot = avail.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null &&
            (req.StaffId is null || a.Staff.Id == req.StaffId) &&
            a.StartDateTime.Value.DateTime <= wall &&
            wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (slot is null) throw new StudioException(409, "No trainer is free at that time.");

        var client = await EnsureClientAsync(userName, req, ct);
        var locationId = slot.Location?.Id ?? client.HomeLocationId;
        var start = Iso(wall, tz);
        var end = Iso(wall.AddMinutes(st.DefaultTimeLength!.Value), tz);
        var wanted = new StudioBooking
        {
            Key = $"appointment:{userName.ToUpperInvariant()}:{req.SessionTypeId}:{wall:yyyyMMddHHmm}",
            UserName = userName, Kind = StudioBooking.APPOINTMENT, State = StudioBooking.BOOKING,
            MindbodyClientId = client.MindbodyClientId, StartTime = start, EndTime = end, UpdatedAt = _gw.UtcNow,
        };

        async Task<bool> Reconcile(StudioBooking row)
        {
            var visit = (await ScheduleAsync(client.MindbodyClientId, day, ct))
                .FirstOrDefault(v => v.AppointmentId is not null && v.StartDateTime?.DateTime == wall && !IsCancelled(v));
            if (visit?.AppointmentId is null) return false;
            row.AppointmentId = visit.AppointmentId;
            return true;
        }

        var (claim, row) = await ClaimBookingAsync(wanted, Reconcile, ct);
        if (claim == Claim.Done) return ToAppointmentResponse(row, req.SessionTypeId.Value, "booked");

        try
        {
            var appointmentId = await _gw.RunAsync(async (token, c) =>
            {
                var r = await _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = Site, Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = client.MindbodyClientId,
                        LocationId = locationId,
                        SessionTypeId = req.SessionTypeId,
                        StaffId = slot.Staff!.Id,
                        // verified against the sandbox: the studio takes the wall-clock digits of this body field as its own
                        // local time and ignores the "Z" the SDK writes (query-string dates, by contrast, are converted)
                        StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                        ApplyPayment = false,
                    },
                }, NoRetry, c);
                return r.Appointment?.Id;
            }, ct);
            if (appointmentId is null) throw new StudioOutcomeUnknownException("The studio did not report the booking.");
            row.AppointmentId = appointmentId;
            row.State = StudioBooking.BOOKED;
            await SaveRowAsync(row, ct);
        }
        catch (StudioOutcomeUnknownException)
        {
            if (await Reconcile(row))
            {
                row.State = StudioBooking.BOOKED;
                await SaveRowAsync(row, ct);
            }
            else throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, StudioBooking.BOOKING, ct);
            throw;
        }
        _logger.LogInformation("Appointment {AppointmentId} booked for a shopper", row.AppointmentId);
        return ToAppointmentResponse(row, req.SessionTypeId.Value, "booked");
    }

    private static StudioBookingResponse ToAppointmentResponse(StudioBooking b, int? sessionTypeId, string status) =>
        new(b.BookingId ?? 0, b.Kind, status, null, sessionTypeId, b.StartTime, b.EndTime);

    // ------------------------------------------------------------------ 4. cancel

    public async Task<StudioBookingResponse> CancelAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var row = kind == StudioBooking.CLASS
            ? await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.VisitId == bookingId, ct)
            : await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.AppointmentId == bookingId, ct);
        // someone else's booking looks exactly like no booking
        if (row is null || row.State == StudioBooking.BOOKING) throw new StudioException(404, "There is no such booking.");
        if (row.State == StudioBooking.CANCELLED) return Respond(row, "cancelled");

        if (row.State == StudioBooking.BOOKED)
        {
            row.State = StudioBooking.CANCELLING;
            row.UpdatedAt = _gw.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                throw new StudioException(409, "This booking is already being cancelled; try again shortly.");
            }
        }
        else
        {
            // Cancelling: an earlier cancel whose outcome was unknown, or one still in flight. The schedule settles it.
            if (!await StillBookedAsync(row, ct))
            {
                row.State = StudioBooking.CANCELLED;
                await SaveRowAsync(row, ct);
                return Respond(row, "cancelled");
            }
            if (!IsStale(row.UpdatedAt)) throw new StudioException(409, "This booking is already being cancelled; try again shortly.");
        }

        try
        {
            await _gw.RunAsync<object?>(async (token, c) =>
            {
                if (kind == StudioBooking.CLASS)
                    await _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = Site, Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, VisitId = (int)row.VisitId!.Value,
                        },
                    }, NoRetry, c);
                else
                    await _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = Site, Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = row.AppointmentId!.Value, Execute = "cancel" },
                    }, NoRetry, c);
                return null;
            }, ct);
        }
        catch (StudioOutcomeUnknownException)
        {
            if (await StillBookedAsync(row, ct)) throw; // stays Cancelling; a repeat settles it
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, StudioBooking.BOOKED, ct); // refused: still booked
            throw;
        }
        row.State = StudioBooking.CANCELLED;
        await SaveRowAsync(row, ct);
        _logger.LogInformation("{Kind} booking {BookingId} cancelled", kind, bookingId);
        return Respond(row, "cancelled");
    }

    /// <summary>True unless the client's schedule shows the booking gone or cancelled.</summary>
    private async Task<bool> StillBookedAsync(StudioBooking row, CancellationToken ct)
    {
        var visits = await ScheduleAsync(row.MindbodyClientId, DayOf(row.StartTime), ct);
        var v = row.Kind == StudioBooking.CLASS
            ? visits.FirstOrDefault(x => x.Id == row.VisitId)
            : visits.FirstOrDefault(x => x.AppointmentId == row.AppointmentId);
        return v is not null && !IsCancelled(v);
    }

    private StudioBookingResponse Respond(StudioBooking b, string status) =>
        b.Kind == StudioBooking.CLASS ? ToResponse(b, status) : ToAppointmentResponse(b, null, status);
}
