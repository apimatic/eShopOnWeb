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
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? StaffId { get; set; }
    public string? StaffName { get; set; }
    public int? Capacity { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioSlotDto
{
    public int SessionTypeId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = "";
    public int? ClassId { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
}

/// <summary>Studio business logic over Mindbody. Scoped: one EF context per request.</summary>
public class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private const int PageSize = 100;
    private const int MaxClassRangeDays = 366;
    private const int MaxSlotRangeDays = 3650;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget

    /// <summary>Gives every endpoint one total budget, linked to the caller's own cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MindbodyGateway.CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- time helpers

    private static string Iso(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Mindbody sends class and availability times as wall-clock values of the site (no offset on the wire);
    /// the SDK stamps them with the machine's offset, which is meaningless. Only the clock part is used.
    /// </summary>
    private static DateTime Wall(DateTimeOffset value) => DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified);

    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    public static bool TryParseDay(string? text, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            day = DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- paging

    /// <summary>Walks every page until TotalResults; never concludes from a partial read.</summary>
    private static async Task<List<T>> WalkAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        while (true)
        {
            var (items, total) = await page(offset, PageSize, ct);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            offset += count;
            if (total.HasValue)
            {
                if (offset >= total.Value) break;
                if (count == 0) throw new StudioException(502, "The studio system returned an incomplete list.");
            }
            else if (count < PageSize)
            {
                break;
            }
        }
        return all;
    }

    // ---------------------------------------------------------------- classes (feature 1)

    private Task<List<Class>> ReadClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        return _mb.CallAsync((token, c) => WalkAsync<Class>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = DayStart(from),
                RequestEndDateTime = DayStart(to),
                RequestClassIds = ids,
                RequestHideCanceledClasses = ids == null ? true : null,
                RequestSchedulingWindow = ids == null ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, c), ct);
    }

    private static bool IsShopperVisible(Class c) =>
        c.Active == true && c.ClassDescription?.Active != false && c.IsCanceled != true;

    private static bool IsFull(Class c) => c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value;

    public async Task<IReadOnlyList<StudioClassDto>> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var start = from ?? Today(zone);
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : start.AddDays(7));
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
            throw new StudioException(400, $"The range is too wide (at most {MaxClassRangeDays} days).");

        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        var classes = await ReadClassesAsync(start, end, null, ct);
        return classes
            .Where(c => c.StartDateTime.HasValue && c.EndDateTime.HasValue && IsShopperVisible(c))
            .Where(c => IsShopperAvailable(c) && Wall(c.EndDateTime!.Value) > nowLocal)
            .Where(c => DateOnly.FromDateTime(Wall(c.StartDateTime!.Value)) >= start && DateOnly.FromDateTime(Wall(c.StartDateTime!.Value)) <= end)
            .OrderBy(c => Wall(c.StartDateTime!.Value))
            .Select(c => ToDto(c, zone))
            .ToList();
    }

    private static bool IsShopperAvailable(Class c) => c.IsAvailable != false || IsFull(c);

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id ?? 0,
        Name = c.ClassDescription?.Name,
        StartTime = Iso(Wall(c.StartDateTime!.Value), zone),
        EndTime = Iso(Wall(c.EndDateTime!.Value), zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        StaffId = c.Staff?.Id,
        StaffName = c.Staff?.DisplayName ?? c.Staff?.Name,
        Capacity = c.MaxCapacity,
        SpotsLeft = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null,
    };

    /// <summary>Looks one class up by id; the id alone finds nothing outside a date window, so windows are walked.</summary>
    private async Task<Class?> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = Today(zone).AddDays(-1);
        for (var i = 0; i < 12; i++)
        {
            var list = await ReadClassesAsync(day, day.AddDays(31), [classId], ct);
            var hit = list.FirstOrDefault(c => c.Id == classId);
            if (hit != null) return hit;
            day = day.AddDays(32);
        }
        return null;
    }

    // ---------------------------------------------------------------- session times (feature 2)

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.CallAsync((token, c) => WalkAsync<SessionType>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, c), ct);
        var hit = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == Type1.Appointment);
        return hit ?? throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session this studio offers.");
    }

    private async Task<List<TimeSpan>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.CallAsync((token, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: c), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes ?? [];
        var times = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (!TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
                throw new StudioException(502, "The studio system sent a session time that could not be read.");
            times.Add(t);
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSlotRangeDays) throw new StudioException(400, "The range is too wide.");
        var zone = await _mb.GetZoneAsync(ct);
        var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
        var grid = await GridAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var slots = new List<StudioSlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            foreach (var t in grid)
            {
                var start = d.ToDateTime(TimeOnly.MinValue) + t;
                if (zone.IsInvalidTime(start)) continue; // the clock skips this time on a daylight-saving change
                var end = start + length;
                slots.Add(new StudioSlotDto { SessionTypeId = sessionTypeId, StartTime = Iso(start, zone), EndTime = Iso(end, zone) });
            }
        }
        return slots;
    }

    // ---------------------------------------------------------------- trainers (feature 5)

    public Task<List<Staff>> ListTrainersAsync(CancellationToken ct)
    {
        return _mb.CallAsync((token, c) => WalkAsync<Staff>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, c), ct);
    }

    // ---------------------------------------------------------------- the shopper's client

    public static string NormalizeKey(string username) => username.Trim().ToLowerInvariant();

    private async Task<string?> LinkedClientAsync(string shopperKey, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
        return link is { Status: StudioClaimStatus.Ready } ? link.MindbodyClientId : null;
    }

    private async Task<Client?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var clients = await _mb.CallAsync((token, c) => WalkAsync<ClientWithSuspensionInfo>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, c), ct);
        var hit = clients.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase));
        return hit == null ? null : new Client { Id = hit.Id, UniqueId = hit.UniqueId, Email = hit.Email };
    }

    private static string Missing(NewClientDetails d)
    {
        var m = new List<string>();
        if (d.HomeLocationId == null) m.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) m.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) m.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) m.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) m.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) m.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) m.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) m.Add("referredBy");
        return string.Join(", ", m);
    }

    private static (string First, string Last) NamesFrom(NewClientDetails d, string email)
    {
        var first = d.FirstName?.Trim();
        var last = d.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last)) return (first, last);
        var parts = email.Split('@')[0].Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        first = string.IsNullOrEmpty(first) ? Cap(parts.Length > 0 ? parts[0] : "Shopper") : first;
        last = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Cap(parts[^1]) : "Shopper") : last;
        return (first, last);
    }

    /// <summary>
    /// Returns the shopper's Mindbody client id, creating the client once. Claim, then SDK call, then record:
    /// the primary key of the link row refuses a second concurrent creator, who waits for the first result.
    /// </summary>
    public async Task<string> EnsureClientAsync(string shopperKey, NewClientDetails? details, CancellationToken ct)
    {
        while (true)
        {
            var existing = await LinkedClientAsync(shopperKey, ct);
            if (existing != null) return existing;

            // Validate before any claim: a refused request must not hold one.
            var d = details ?? new NewClientDetails();
            var email = shopperKey.Contains('@') ? shopperKey : d.Email?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
                throw new StudioException(400, "An 'email' is required: the signed-in identity is not an email address.");
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
            if (link == null)
            {
                var missing = Missing(d);
                if (missing.Length > 0)
                    throw new StudioException(400, $"A first booking needs these details: {missing}.");
                if (!DateOnly.TryParseExact(d.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
                    || birth > DateOnly.FromDateTime(DateTime.UtcNow))
                    throw new StudioException(400, "birthDate must be a past date in the form yyyy-MM-dd.");
                await ValidateAgainstStudioAsync(d, ct);
            }

            var claim = new StudioClientLink { ShopperKey = shopperKey, Status = StudioClaimStatus.Pending };
            _db.StudioClientLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                var done = await WaitForLinkAsync(shopperKey, ct);
                if (done != null) return done;
                continue; // the first creator released its claim: take it
            }

            try
            {
                var found = await FindClientByEmailAsync(email, ct);
                var clientId = found?.Id;
                if (clientId == null)
                {
                    clientId = await CreateClientAsync(d, email, ct);
                }
                claim.MindbodyClientId = clientId;
                claim.Status = StudioClaimStatus.Ready;
                await _db.SaveChangesAsync(ct);
                return clientId;
            }
            catch
            {
                _db.ChangeTracker.Clear();
                await _db.StudioClientLinks.Where(l => l.ShopperKey == shopperKey && l.Status == StudioClaimStatus.Pending)
                    .ExecuteDeleteAsync(CancellationToken.None);
                throw;
            }
        }
    }

    private async Task ValidateAgainstStudioAsync(NewClientDetails d, CancellationToken ct)
    {
        var locations = await _mb.CallAsync((token, c) => WalkAsync<Location>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, c), ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referral = await _mb.CallAsync((token, c) => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = token }, cancellationToken: c), ct);
        var match = referral.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referral.ReferralTypes ?? []));
        d.ReferredBy = match;
    }

    private async Task<string> CreateClientAsync(NewClientDetails d, string email, CancellationToken ct)
    {
        var (first, last) = NamesFrom(d, email);
        var birth = DateOnly.ParseExact(d.BirthDate!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            var added = await _mb.CallAsync((token, c) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = DayStart(birth),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                }
            }, cancellationToken: c), ct);
            if (added.Client?.Id == null)
                throw new StudioException(502, "The studio system did not return the new client.");
            if (string.Equals(added.Status, "PartialSuccess", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("AddClient reported PartialSuccess for client {ClientId}", added.Client.Id);
            return added.Client.Id;
        }
        catch (StudioException ex) when (ex.InnerException != null)
        {
            // The create may have landed, or lost a race to another instance or system: either way, re-read.
            var found = await FindClientByEmailAsync(email, ct);
            if (found?.Id != null) return found.Id;
            throw;
        }
    }

    private async Task<string?> WaitForLinkAsync(string shopperKey, CancellationToken ct)
    {
        while (true)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.ShopperKey == shopperKey, ct);
            if (link == null) return null;
            if (link.Status == StudioClaimStatus.Ready && link.MindbodyClientId != null) return link.MindbodyClientId;
            if (DateTime.UtcNow - link.CreatedUtc > StaleClaim)
            {
                await _db.StudioClientLinks.Where(l => l.ShopperKey == shopperKey && l.Status == StudioClaimStatus.Pending)
                    .ExecuteDeleteAsync(ct);
                return null;
            }
            await DelayOrInProgress(ct);
        }
    }

    private static async Task DelayOrInProgress(CancellationToken ct)
    {
        try { await Task.Delay(PollInterval, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new StudioException(409, "The same request is still in progress.");
        }
    }

    // ---------------------------------------------------------------- booking claims

    private async Task<(StudioBookingClaim? Mine, StudioBookingClaim? Settled)> ClaimBookingAsync(
        string clientId, string kind, string target, CancellationToken ct)
    {
        while (true)
        {
            var claim = new StudioBookingClaim { ClientId = clientId, Kind = kind, TargetId = target, Status = StudioClaimStatus.Pending };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, null);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
            }
            while (true)
            {
                var row = await _db.StudioBookingClaims.AsNoTracking()
                    .FirstOrDefaultAsync(b => b.ClientId == clientId && b.Kind == kind && b.TargetId == target, ct);
                if (row == null) break; // released: claim it ourselves
                if (row.Status == StudioClaimStatus.Settled) return (null, row);
                if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
                {
                    await _db.StudioBookingClaims
                        .Where(b => b.ClientId == clientId && b.Kind == kind && b.TargetId == target && b.Status == StudioClaimStatus.Pending)
                        .ExecuteDeleteAsync(ct);
                    break;
                }
                await DelayOrInProgress(ct);
            }
        }
    }

    private async Task ReleaseBookingAsync(string clientId, string kind, string target)
    {
        _db.ChangeTracker.Clear();
        await _db.StudioBookingClaims
            .Where(b => b.ClientId == clientId && b.Kind == kind && b.TargetId == target && b.Status == StudioClaimStatus.Pending)
            .ExecuteDeleteAsync(CancellationToken.None);
    }

    private static StudioBookingDto ToBooking(StudioBookingClaim c) => new()
    {
        BookingId = c.BookingId ?? 0,
        Kind = c.Kind,
        ClassId = c.ClassId,
        StartTime = c.StartTime,
        EndTime = c.EndTime,
    };

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        return await _mb.CallAsync((token, c) => WalkAsync<VisitWithWaitlistInfo>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = from,
                RequestEndDate = to,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, c), ct);
    }

    private static bool IsLive(VisitWithWaitlistInfo v) =>
        v.AppointmentStatus != AppointmentStatus.Cancelled && v.AppointmentStatus != AppointmentStatus.LateCancelled && v.LateCancelled != true;

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    // ---------------------------------------------------------------- book a class (features 3 and 6)

    public async Task<StudioBookingDto> BookClassAsync(string shopperKey, int classId, NewClientDetails? details, CancellationToken ct)
    {
        var clientId = await EnsureClientAsync(shopperKey, details, ct);
        return await BookClassForClientAsync(clientId, classId, admin: false, ct);
    }

    public async Task<StudioBookingDto> BookClassForClientAsync(string clientId, int classId, bool admin, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, ct)
                  ?? throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        if (cls.IsCanceled == true) throw new StudioException(409, "This class has been cancelled.");
        if (!cls.StartDateTime.HasValue || !cls.EndDateTime.HasValue || Wall(cls.EndDateTime.Value) <= nowLocal)
            throw new StudioException(409, "This class has already finished.");
        if (!admin && !IsShopperVisible(cls)) throw new StudioException(404, $"Class {classId} is not open to shoppers.");
        var startIso = Iso(Wall(cls.StartDateTime.Value), zone);
        var endIso = Iso(Wall(cls.EndDateTime.Value), zone);

        var (mine, settled) = await ClaimBookingAsync(clientId, ClassKind, classId.ToString(CultureInfo.InvariantCulture), ct);
        if (settled != null) return ToBooking(settled);
        var claim = mine!;
        try
        {
            var classDay = DateOnly.FromDateTime(Wall(cls.StartDateTime.Value));
            var already = (await ScheduleAsync(clientId, DayStart(classDay), DayStart(classDay.AddDays(1)), ct))
                .FirstOrDefault(v => v.ClassId == classId && IsLive(v));
            if (already?.Id != null)
            {
                return await SettleBookingAsync(claim, already.Id.Value, classId, startIso, endIso, ct);
            }
            if (IsFull(cls)) throw new StudioException(409, "This class is full.");
            if (cls.IsAvailable == false) throw new StudioException(409, "This class is not open for booking.");

            var serviceId = await UsablePricingOptionAsync(clientId, classId, ct);
            AddClientToClassResponse? added = null;
            try
            {
                added = await _mb.CallAsync((token, c) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, ClientServiceId = serviceId }
                }, cancellationToken: c), ct);
            }
            catch (StudioException ex) when (MindbodyGateway.IsUnknownOutcome(ex.InnerException!))
            {
                // The write may have landed: settle by re-reading the client's schedule for this class.
                var landed = (await ScheduleAsync(clientId, DayStart(classDay), DayStart(classDay.AddDays(1)), ct))
                    .FirstOrDefault(v => v.ClassId == classId && IsLive(v));
                if (landed?.Id == null) throw;
                return await SettleBookingAsync(claim, landed.Id.Value, classId, startIso, endIso, ct);
            }
            var visit = added?.Visit;
            if (visit?.Id == null) throw new StudioException(502, "The studio system did not confirm the booking.");
            if (visit.WaitlistEntryId.HasValue)
                throw new StudioException(409, "This class is full; the studio put the request on a waiting list instead of booking it.");
            if (serviceId == null)
                _logger.LogWarning("Class {ClassId} booked for client {ClientId} without a pricing option", classId, clientId);
            return await SettleBookingAsync(claim, visit.Id.Value, classId, startIso, endIso, ct);
        }
        catch when (claim.Status != StudioClaimStatus.Settled)
        {
            await ReleaseBookingAsync(clientId, ClassKind, classId.ToString(CultureInfo.InvariantCulture));
            throw;
        }
    }

    private async Task<StudioBookingDto> SettleBookingAsync(StudioBookingClaim claim, long bookingId, int? classId, string start, string end, CancellationToken ct)
    {
        claim.BookingId = bookingId;
        claim.ClassId = classId;
        claim.StartTime = start;
        claim.EndTime = end;
        claim.Status = StudioClaimStatus.Settled;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToBooking(claim);
    }

    private async Task<long?> UsablePricingOptionAsync(string clientId, int classId, CancellationToken ct)
    {
        var services = await _mb.CallAsync((token, c) => WalkAsync<ClientServiceWithActivationType>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.ClientApi.GetClientServices(new GetClientServicesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestClassId = classId,
                RequestShowActiveOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.ClientServices, r.PaginationResponse?.TotalResults);
        }, c), ct);
        var now = DateTimeOffset.UtcNow;
        var hit = services.FirstOrDefault(s => s.Id.HasValue && s.Id <= int.MaxValue && s.Current != false
                                               && (s.Remaining == null || s.Remaining > 0)
                                               && (s.ExpirationDate == null || s.ExpirationDate > now)
                                               && s.CannotPayForClassesBeforeActivation != true);
        return hit?.Id;
    }

    // ---------------------------------------------------------------- book an appointment (feature 3)

    public async Task<StudioBookingDto> BookAppointmentAsync(string shopperKey, int sessionTypeId, int? locationId, string startTime,
        long? staffId, NewClientDetails? details, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        if (!DateTimeOffset.TryParse(startTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw new StudioException(400, "startTime must be an ISO-8601 date-time.");
        var hasOffset = startTime.Trim().EndsWith('Z') || System.Text.RegularExpressions.Regex.IsMatch(startTime.Trim(), @"[+-]\d{2}:?\d{2}$");
        var wall = hasOffset ? TimeZoneInfo.ConvertTime(parsed, zone).DateTime : parsed.DateTime;
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) throw new StudioException(400, "That time does not exist in the studio's time zone.");
        if (wall <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime)
            throw new StudioException(400, "startTime must be in the future.");

        var type = await RequireAppointmentTypeAsync(sessionTypeId, ct);
        var grid = await GridAsync(sessionTypeId, ct);
        if (!grid.Contains(wall.TimeOfDay))
            throw new StudioException(400, "That is not a time a session of this type can start.");
        var day = DateOnly.FromDateTime(wall);

        var availabilities = await _mb.CallAsync((token, c) => WalkAsync<Availability>(async (offset, limit, cc) =>
        {
            var r = await _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = locationId.HasValue ? [locationId.Value] : null,
                RequestStaffIds = staffId.HasValue ? [staffId.Value] : null,
                RequestStartDate = DayStart(day),
                RequestEndDate = DayStart(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, c), ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var free = availabilities.FirstOrDefault(a => a.Staff?.Id != null && a.StartDateTime.HasValue
            && Wall(a.StartDateTime.Value) <= wall
            && wall + length <= Wall(a.EndDateTime ?? a.BookableEndDateTime ?? a.StartDateTime.Value)
            && (a.Location?.Id != null || locationId != null));
        free ??= availabilities.FirstOrDefault(a => a.Staff?.Id != null && a.StartDateTime.HasValue
            && Wall(a.StartDateTime.Value) <= wall && Wall(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value) >= wall);
        if (free == null) throw new StudioException(409, "No trainer is available at that time.");
        var location = locationId ?? free.Location?.Id ?? throw new StudioException(400, "locationId is required.");

        var clientId = await EnsureClientAsync(shopperKey, details, ct);
        var target = $"{sessionTypeId}:{Iso(wall, zone)}";
        var (mine, settled) = await ClaimBookingAsync(clientId, AppointmentKind, target, ct);
        if (settled != null) return ToBooking(settled);
        var claim = mine!;
        var startIso = Iso(wall, zone);
        var endIso = Iso(wall + length, zone);
        try
        {
            var offset = zone.GetUtcOffset(wall);
            AddAppointmentResponse? added = null;
            try
            {
                added = await _mb.CallAsync((token, c) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = location,
                        SessionTypeId = sessionTypeId,
                        StaffId = free.Staff!.Id,
                        StartDateTime = new DateTimeOffset(wall, offset),
                        PartnerExternalId = $"eshop-{claim.ClientId}-{claim.TargetId}".Length <= 64 ? $"eshop-{claim.ClientId}-{claim.TargetId}" : null,
                    }
                }, cancellationToken: c), ct);
            }
            catch (StudioException ex) when (MindbodyGateway.IsUnknownOutcome(ex.InnerException!))
            {
                var landed = (await ScheduleAsync(clientId, DayStart(day), DayStart(day.AddDays(1)), ct))
                    .FirstOrDefault(v => v.AppointmentId != null && v.StaffId == free.Staff!.Id && v.StartDateTime.HasValue && Wall(v.StartDateTime.Value) == wall && IsLive(v));
                if (landed?.AppointmentId == null) throw;
                return await SettleBookingAsync(claim, landed.AppointmentId.Value, null, startIso, endIso, ct);
            }
            var appt = added?.Appointment;
            if (appt?.Id == null) throw new StudioException(502, "The studio system did not confirm the booking.");
            return await SettleBookingAsync(claim, appt.Id.Value, null, startIso, endIso, ct);
        }
        catch when (claim.Status != StudioClaimStatus.Settled)
        {
            await ReleaseBookingAsync(clientId, AppointmentKind, target);
            throw;
        }
    }

    // ---------------------------------------------------------------- cancel (feature 4)

    public Task<object> CancelClassAsync(string shopperKey, long bookingId, CancellationToken ct) =>
        CancelAsync(shopperKey, ClassKind, bookingId, ct);

    public Task<object> CancelAppointmentAsync(string shopperKey, long bookingId, CancellationToken ct) =>
        CancelAsync(shopperKey, AppointmentKind, bookingId, ct);

    private async Task<object> CancelAsync(string shopperKey, string kind, long bookingId, CancellationToken ct)
    {
        var clientId = await LinkedClientAsync(shopperKey, ct) ?? throw NotYours(kind);
        var done = new { bookingId, status = "cancelled" };

        // A repeat of a cancel this client already made is a success; another client's id is not found.
        var prior = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
        if (prior != null)
        {
            if (prior.OwnerClientId != clientId) throw NotYours(kind);
            if (await WaitCancelAsync(kind, bookingId, ct)) return done;
        }

        // Ownership: the booking must be one of this client's own.
        var own = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(
            b => b.ClientId == clientId && b.Kind == kind && b.BookingId == bookingId && b.Status == StudioClaimStatus.Settled, ct);
        var classId = own?.ClassId;
        if (own == null)
        {
            var zone = await _mb.GetZoneAsync(ct);
            var today = Today(zone);
            var visits = await ScheduleAsync(clientId, DayStart(today.AddDays(-365)), DayStart(today.AddDays(365)), ct);
            var visit = kind == ClassKind
                ? visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null)
                : visits.FirstOrDefault(v => v.AppointmentId == bookingId);
            if (visit == null) throw NotYours(kind);
            if (!IsLive(visit)) return done;
            classId = visit.ClassId;
        }

        var claim = new StudioCancelClaim { Kind = kind, BookingId = bookingId, OwnerClientId = clientId, Status = StudioClaimStatus.Pending };
        _db.StudioCancelClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            var second = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
            if (second != null && second.OwnerClientId != clientId) throw NotYours(kind);
            if (await WaitCancelAsync(kind, bookingId, ct)) return done;
            throw new StudioException(409, "The cancellation is still in progress.");
        }

        try
        {
            try
            {
                if (kind == ClassKind)
                {
                    await _mb.CallAsync((token, c) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId ?? throw new StudioException(404, "Booking not found."),
                            ClientId = clientId,
                            VisitId = checked((int)bookingId),
                        }
                    }, cancellationToken: c), ct);
                }
                else
                {
                    await _mb.CallAsync((token, c) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" }
                    }, cancellationToken: c), ct);
                }
            }
            catch (StudioException ex) when (MindbodyGateway.IsUnknownOutcome(ex.InnerException!))
            {
                var zone = await _mb.GetZoneAsync(ct);
                var today = Today(zone);
                var visits = await ScheduleAsync(clientId, DayStart(today.AddDays(-365)), DayStart(today.AddDays(365)), ct);
                var still = kind == ClassKind
                    ? visits.Any(v => v.Id == bookingId && IsLive(v))
                    : visits.Any(v => v.AppointmentId == bookingId && IsLive(v));
                if (still) throw;
            }
            claim.Status = StudioClaimStatus.Settled;
            await _db.SaveChangesAsync(CancellationToken.None);
            await _db.StudioBookingClaims
                .Where(b => b.ClientId == clientId && b.Kind == kind && b.BookingId == bookingId)
                .ExecuteDeleteAsync(CancellationToken.None);
            return done;
        }
        catch when (claim.Status != StudioClaimStatus.Settled)
        {
            _db.ChangeTracker.Clear();
            await _db.StudioCancelClaims.Where(x => x.Kind == kind && x.BookingId == bookingId && x.Status == StudioClaimStatus.Pending)
                .ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }
    }

    private static StudioException NotYours(string kind) =>
        new(404, $"No {kind} booking with that id was found for you.");

    private async Task<bool> WaitCancelAsync(string kind, long bookingId, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
            if (row == null) return false;
            if (row.Status == StudioClaimStatus.Settled) return true;
            if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
            {
                await _db.StudioCancelClaims.Where(x => x.Kind == kind && x.BookingId == bookingId && x.Status == StudioClaimStatus.Pending)
                    .ExecuteDeleteAsync(ct);
                return false;
            }
            await DelayOrInProgress(ct);
        }
    }

    // ---------------------------------------------------------------- admin books for a shopper (feature 6)

    public async Task<StudioBookingDto> AdminBookClassAsync(string shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "shopper is required.");
        shopper = shopper.Trim();
        string? clientId;
        if (shopper.All(char.IsDigit))
        {
            var found = await _mb.CallAsync((token, c) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientIds = [shopper],
            }, cancellationToken: c), ct);
            clientId = found.Clients?.FirstOrDefault(x => x.Id == shopper)?.Id;
        }
        else
        {
            clientId = await LinkedClientAsync(NormalizeKey(shopper), ct);
            if (clientId == null && shopper.Contains('@'))
                clientId = (await FindClientByEmailAsync(shopper, ct))?.Id;
        }
        if (clientId == null) throw new StudioException(404, "That shopper is not a client of the studio yet.");
        return await BookClassForClientAsync(clientId, classId, admin: true, ct);
    }
}
