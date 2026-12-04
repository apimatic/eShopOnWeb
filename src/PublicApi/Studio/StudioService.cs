using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models.Enums;
using Mb = MindbodyPublicApi.Models;
using Rq = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads (classes, session times, trainers) and the client registration shared by the booking code.</summary>
public partial class StudioService
{
    private const int MaxSpanDays = 366;
    private const int MaxClassSpanDays = 31;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan CatalogueTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users,
        IMemoryCache cache, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _cache = cache;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ---------------------------------------------------------------- budgets & time

    private static CancellationTokenSource Budget(CancellationToken ct, TimeSpan budget)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        return cts;
    }

    private async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        if (!_cache.TryGetValue("studio:tz", out string? id) || id is null)
        {
            var r = await _mb.CallAsync((c, site, tok, t) => c.SiteApi.GetSites(
                new Rq.SiteApi.GetSitesOperationRequest { Authorization = tok, RequestSiteIds = int.TryParse(site, out var sid) ? [sid] : null },
                // GetSites has no SiteId member on its request, so the header is added by hand.
                requestOptions: new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", site)] },
                cancellationToken: t), false, ct);
            id = r.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(503, "The studio's time zone is not available.", "Unavailable");
            _cache.Set("studio:tz", id, CatalogueTtl);
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException ex)
        {
            throw new StudioException(503, "The studio's time zone is not available.", "Unavailable", ex);
        }
    }

    /// <summary>Studio local wall-clock time (what Mindbody returns, without an offset) to UTC.</summary>
    private static DateTime LocalToUtc(DateTimeOffset mindbodyValue, TimeZoneInfo tz)
    {
        var wall = DateTime.SpecifyKind(mindbodyValue.DateTime, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(wall, tz);
    }

    /// <summary>ISO-8601 with the studio's UTC offset at that instant.</summary>
    private static string Iso(DateTime utc, TimeZoneInfo tz)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        return new DateTimeOffset(local, tz.GetUtcOffset(utc)).ToString("yyyy-MM-dd'T'HH:mm:sszzz");
    }

    /// <summary>
    /// A studio-local wall-clock time as Mindbody wants it on the wire. Mindbody reads the clock part as studio
    /// local time but converts any offset to UTC first, so the local clock is sent with a zero offset.
    /// </summary>
    private static DateTimeOffset LocalOffset(DateTime wall, TimeZoneInfo tz) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    // ---------------------------------------------------------------- catalogue reads (cached)

    private Task<List<Mb.SessionType>> SessionTypesAsync(CancellationToken ct) => CachedFull("studio:sessiontypes", async () =>
    {
        var (items, _, partial) = await _mb.ReadAllAsync<Mb.SessionType>(async (off, lim, t) =>
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.SiteApi.GetSessionTypes(new Rq.SiteApi.GetSessionTypesOperationRequest
            { SiteId = site, Authorization = tok, RequestOnlineOnly = true, RequestLimit = lim, RequestOffset = off }, cancellationToken: x), false, t);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        return (items, partial);
    });

    private Task<List<Mb.Location>> LocationsAsync(CancellationToken ct) => CachedFull("studio:locations", async () =>
    {
        var (items, _, partial) = await _mb.ReadAllAsync<Mb.Location>(async (off, lim, t) =>
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.SiteApi.GetLocations(new Rq.SiteApi.GetLocationsOperationRequest
            { SiteId = site, Authorization = tok, RequestLimit = lim, RequestOffset = off }, cancellationToken: x), false, t);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        return (items, partial);
    });

    private async Task<List<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out List<string>? hit) && hit is not null) return hit;
        var r = await _mb.CallAsync((c, site, tok, x) => c.ClientApi.GetClientReferralTypes(
            new Rq.ClientApi.GetClientReferralTypesOperationRequest { SiteId = site, Authorization = tok }, cancellationToken: x), false, ct);
        var list = (r.ReferralTypes ?? []).ToList();
        _cache.Set("studio:referrals", list, CatalogueTtl);
        return list;
    }

    private async Task<List<string>> RequiredFieldsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:requiredfields", out List<string>? hit) && hit is not null) return hit;
        var r = await _mb.CallAsync((c, site, tok, x) => c.ClientApi.GetRequiredClientFields(
            new Rq.ClientApi.GetRequiredClientFieldsRequest { SiteId = site, Authorization = tok }, cancellationToken: x), false, ct);
        var list = (r.RequiredClientFields ?? []).ToList();
        _cache.Set("studio:requiredfields", list, CatalogueTtl);
        return list;
    }

    /// <summary>A catalogue used to validate input must be complete; a truncated one is never cached or used.</summary>
    private async Task<List<T>> CachedFull<T>(string key, Func<Task<(List<T> Items, bool Partial)>> load)
    {
        if (_cache.TryGetValue(key, out List<T>? hit) && hit is not null) return hit;
        var (items, partial) = await load();
        if (partial) throw new StudioException(503, "The studio catalogue is too large to check right now.", "Unavailable");
        _cache.Set(key, items, CatalogueTtl);
        return items;
    }

    private async Task<Mb.SessionType> AppointmentTypeAsync(int id, CancellationToken ct)
    {
        var type = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == id && s.Type == Type1.Appointment);
        return type ?? throw new StudioException(404, $"Session type {id} is not offered for one-to-one sessions.", "UnknownSessionType");
    }

    // ---------------------------------------------------------------- 1. classes

    public async Task<ClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        using var cts = Budget(ct, ReadBudget);
        var tz = await SiteZoneAsync(cts.Token);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_time.GetUtcNow().UtcDateTime, tz));
        var start = from ?? today;
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.", "BadRange");
        if (end.DayNumber - start.DayNumber > MaxClassSpanDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassSpanDays} days.", "RangeTooLong");

        var (classes, total, partial) = await ClassesBetweenAsync(start, end, tz, cts.Token);
        var now = _time.GetUtcNow().UtcDateTime;
        var list = new List<ClassDto>();
        foreach (var c in classes.Where(c => c.StartDateTime is not null).OrderBy(c => c.StartDateTime!.Value.DateTime))
        {
            if (!Attendable(c, tz, now)) continue;
            var localDate = DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime);
            if (localDate < start || localDate > end) continue;
            var s = LocalToUtc(c.StartDateTime.Value, tz);
            var e = c.EndDateTime is null ? s : LocalToUtc(c.EndDateTime.Value, tz);
            int? left = c.MaxCapacity is null ? null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
            list.Add(new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description, Iso(s, tz), Iso(e, tz),
                c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, c.MaxCapacity, left));
        }
        return new ClassListDto(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"), list, partial, total);
    }

    private static bool Attendable(Mb.Class c, TimeZoneInfo tz, DateTime nowUtc) =>
        c.Id is not null && c.StartDateTime is not null
        && c.Active != false && c.IsCanceled != true
        && !(c.MaxCapacity is not null && (c.TotalBooked ?? 0) >= c.MaxCapacity)
        && LocalToUtc(c.StartDateTime.Value, tz) > nowUtc;

    private async Task<(List<Mb.Class> Items, int Total, bool Partial)> ClassesBetweenAsync(DateOnly start, DateOnly end,
        TimeZoneInfo tz, CancellationToken ct)
    {
        var from = LocalOffset(start.ToDateTime(TimeOnly.MinValue), tz);
        var until = LocalOffset(end.ToDateTime(new TimeOnly(23, 59, 59)), tz);
        return await _mb.ReadAllAsync<Mb.Class>(async (off, lim, t) =>
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.ClassApi.GetClasses(new Rq.ClassApi.GetClassesOperationRequest
            {
                SiteId = site, Authorization = tok, RequestStartDateTime = from, RequestEndDateTime = until,
                RequestHideCanceledClasses = true, RequestSchedulingWindow = true,
                RequestLimit = lim, RequestOffset = off,
            }, cancellationToken: x), false, t);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);
    }

    // ---------------------------------------------------------------- 2. session times

    public async Task<SlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        using var cts = Budget(ct, ReadBudget);
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.", "BadRange");
        if (to.DayNumber - from.DayNumber > MaxSpanDays)
            throw new StudioException(400, $"The range may cover at most {MaxSpanDays} days.", "RangeTooLong");
        var tz = await SiteZoneAsync(cts.Token);
        var type = await AppointmentTypeAsync(sessionTypeId, cts.Token);
        var length = type.DefaultTimeLength;
        if (length is null or <= 0)
            throw new StudioException(422, "This session type has no standard length, so session times cannot be listed.", "NoLength");

        var key = $"studio:times:{sessionTypeId}";
        if (!_cache.TryGetValue(key, out List<TimeOnly>? times) || times is null)
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.GetActiveSessionTimes(
                new Rq.AppointmentApi.GetActiveSessionTimesOperationRequest
                { SiteId = site, Authorization = tok, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: x), false, cts.Token);
            var mine = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
            times = (mine?.ActiveSessionTimes ?? [])
                .Select(s => TimeOnly.TryParse(s, out var t) ? (TimeOnly?)t : null)
                .Where(t => t is not null).Select(t => t!.Value).Distinct().Order().ToList();
            _cache.Set(key, times, TimeSpan.FromMinutes(5));
        }

        var slots = new List<SlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = DateTime.SpecifyKind(d.ToDateTime(t), DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(wall)) continue;
                var startUtc = TimeZoneInfo.ConvertTimeToUtc(wall, tz);
                slots.Add(new SlotDto(Iso(startUtc, tz), Iso(startUtc.AddMinutes(length.Value), tz)));
            }
        }
        return new SlotListDto(sessionTypeId, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots);
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<TrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        using var cts = Budget(ct, ReadBudget);
        var (staff, total, partial) = await _mb.ReadAllAsync<Mb.Staff>(async (off, lim, t) =>
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.StaffApi.GetStaff(new Rq.StaffApi.GetStaffOperationRequest
            { SiteId = site, Authorization = tok, RequestIncludeInactive = true, RequestLimit = lim, RequestOffset = off }, cancellationToken: x), false, t);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, cts.Token);
        var trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
                s.ClassTeacher, s.AppointmentInstructor, s.Bio, s.ImageUrl)).ToList();
        return new TrainerListDto(trainers, partial, total);
    }

    // ---------------------------------------------------------------- clients

    private static string Key(string userName) => userName.Trim().ToUpperInvariant();

    private static readonly string[] Fillable =
        ["BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "Email", "FirstName", "LastName", "HomeLocation"];

    private async Task<StudioClientLink> EnsureClientAsync(string userName, NewClientDetails details, CancellationToken ct)
    {
        var key = Key(userName);
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserKey == key, ct);
        if (link is { State: StudioClientLink.Active }) return link;

        // First booking: validate everything before anything is claimed or sent.
        var user = await _users.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email : (userName.Contains('@') ? userName : null);
        var problems = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) problems.Add(name); }
        Need(details.FirstName, "firstName"); Need(details.LastName, "lastName");
        Need(details.StreetAddress, "streetAddress"); Need(details.City, "city"); Need(details.State, "state");
        Need(details.PostalCode, "postalCode"); Need(details.MobilePhone, "mobilePhone"); Need(details.ReferredBy, "referredBy");
        if (details.DateOfBirth is null) problems.Add("dateOfBirth");
        if (details.HomeLocationId is null) problems.Add("homeLocationId");
        if (problems.Count > 0)
            throw new StudioException(400, "A first booking needs these details: " + string.Join(", ", problems) + ".", "ClientDetailsRequired");

        var locations = await LocationsAsync(ct);
        if (!locations.Any(l => l.Id == details.HomeLocationId))
            throw new StudioException(400, $"homeLocationId {details.HomeLocationId} is not one of the studio's locations.", "UnknownLocation");
        var referrals = await ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, details.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".", "UnknownReferral");
        var required = await RequiredFieldsAsync(ct);
        var unfillable = required.Where(f => !Fillable.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unfillable.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unfillable) + ", which this app cannot collect.", "UnsupportedRequiredField");

        // Claim: the primary key admits one creator per eShop identity.
        if (link is null)
        {
            _db.StudioClientLinks.Add(new StudioClientLink { UserKey = key, UserName = userName, HomeLocationId = details.HomeLocationId!.Value });
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                // The primary key refused the second claim (the in-memory store raises InvalidOperationException).
                _db.ChangeTracker.Clear();
                return await WaitForLinkAsync(key, ct);
            }
        }
        else if (link.CreatedUtc > DateTime.UtcNow.AddSeconds(-30))
        {
            // Another request is registering this shopper right now.
            return await WaitForLinkAsync(key, ct);
        }

        try
        {
            var id = await FindExistingClientAsync(email, details, ct) ?? await CreateClientAsync(email, details, referral, ct);
            return await ActivateLinkAsync(key, id, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            var id = await FindExistingClientAsync(email, details, CancellationToken.None);
            if (id is not null) return await ActivateLinkAsync(key, id, ct);
            throw; // the claim stays Pending; a retry settles it by looking the client up
        }
        catch (StudioException)
        {
            // Mindbody refused: release the claim so the shopper can correct and try again.
            var pending = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserKey == key && l.State == StudioClientLink.Pending, CancellationToken.None);
            if (pending is not null) { _db.StudioClientLinks.Remove(pending); await _db.SaveChangesAsync(CancellationToken.None); }
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<StudioClientLink> WaitForLinkAsync(string key, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            var l = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(x => x.UserKey == key, ct);
            if (l is { State: StudioClientLink.Active }) return l;
            if (l is null) throw new StudioException(409, "Your studio registration did not complete. Please try again.", "RegistrationFailed");
            await Task.Delay(500, ct);
        }
        throw new StudioException(409, "Your studio registration is still in progress. Please retry shortly.", "RegistrationInProgress");
    }

    private async Task<StudioClientLink> ActivateLinkAsync(string key, string clientId, CancellationToken ct)
    {
        var l = await _db.StudioClientLinks.FirstAsync(x => x.UserKey == key, CancellationToken.None);
        l.State = StudioClientLink.Active;
        l.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
        return await _db.StudioClientLinks.AsNoTracking().FirstAsync(l => l.UserKey == key, ct);
    }

    private async Task<string?> FindExistingClientAsync(string? email, NewClientDetails d, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var r = await _mb.CallAsync((c, site, tok, x) => c.ClientApi.GetClientDuplicates(new Rq.ClientApi.GetClientDuplicatesOperationRequest
        { SiteId = site, Authorization = tok, RequestEmail = email, RequestFirstName = d.FirstName, RequestLastName = d.LastName }, cancellationToken: x), false, ct);
        return r.ClientDuplicates?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> CreateClientAsync(string? email, NewClientDetails d, string referral, CancellationToken ct)
    {
        using var cts = Budget(ct, WriteBudget);
        var r = await _mb.CallAsync((c, site, tok, x) => c.ClientApi.AddClient(new Rq.ClientApi.AddClientOperationRequest
        {
            SiteId = site, Authorization = tok,
            Body = new Mb.AddClientRequest
            {
                FirstName = d.FirstName!.Trim(), LastName = d.LastName!.Trim(), Email = email,
                AddressLine1 = d.StreetAddress, City = d.City, State = d.State, PostalCode = d.PostalCode,
                BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = d.MobilePhone, ReferredBy = referral,
                HomeLocation = new Mb.Location { Id = d.HomeLocationId },
            },
        }, cancellationToken: x), true, cts.Token);
        var id = r.Client?.Id;
        if (string.IsNullOrEmpty(id))
            throw new StudioException(422, "The studio did not create your client record.", "ClientNotCreated");
        _logger.LogInformation("Created studio client {ClientId}", id);
        return id;
    }
}
