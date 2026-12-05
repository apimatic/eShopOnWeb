using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using M = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public record StudioBookingResult(string Status, long? BookingId, string Kind, int? ClassId, DateTimeOffset? StartTime,
    DateTimeOffset? EndTime, bool Created);

/// <summary>Booking and cancelling. Every write follows: claim in the identity DB -> Mindbody call -> record the result.</summary>
public class StudioBookingService
{
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(45);

    private readonly StudioGateway _gw;
    private readonly StudioCatalogService _catalog;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(StudioGateway gateway, StudioCatalogService catalog, AppIdentityDbContext db,
        UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger)
    {
        _gw = gateway;
        _catalog = catalog;
        _db = db;
        _users = users;
        _logger = logger;
    }

    /// <summary>The store refused a second claim with the same key (SQL Server: DbUpdateException; the in-memory store: ArgumentException).</summary>
    private static bool IsClaimRefused(Exception ex) => ex is DbUpdateException or ArgumentException;

    // ===================================================================================================================
    // Client: created once from the eShop identity
    // ===================================================================================================================

    public async Task<ApplicationUser> FindUserAsync(string? userName, bool shopperNamedByStaff = false)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        if (user is null)
            throw shopperNamedByStaff
                ? new StudioException(HttpStatusCode.NotFound, "There is no such shopper.")
                : new StudioException(HttpStatusCode.Unauthorized, "The signed-in user is not known.");
        return user;
    }

    public async Task<StudioClient> EnsureClientAsync(ApplicationUser user, StudioClientDetails? details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
            if (row is { Status: "Created" }) return row;
            if (row is not null) { await SettleCreatingClientAsync(user, row, ct); continue; }

            var d = await ValidateNewClientAsync(user, details, ct);

            // claim: the primary key (user id) refuses a second claim
            var claim = new StudioClient { UserId = user.Id, HomeLocationId = d.homeLocation, Status = "Creating", CreatedUtc = _gw.Time.GetUtcNow().UtcDateTime };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsClaimRefused(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                continue;   // someone else is creating / has created this client: loop and read the row
            }

            try
            {
                var response = await _gw.RunAsync(c => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = "",   // consumer mode: the studio's new-client rules apply
                    Body = new M.AddClientRequest
                    {
                        FirstName = d.first,
                        LastName = d.last,
                        Email = user.Email,
                        AddressLine1 = details!.StreetAddress,
                        City = details.City,
                        State = details.State,
                        PostalCode = details.PostalCode,
                        BirthDate = new DateTimeOffset(details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = details.MobilePhone,
                        ReferredBy = details.ReferredBy,
                        HomeLocation = new M.Location { Id = d.homeLocation },
                    }
                }, StudioGateway.AnonNoRetry, c), ct, write: true);

                var id = response.Client?.Id;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(HttpStatusCode.UnprocessableEntity,
                        "The studio did not create the client: " + string.Join("; ", (response.Errors ?? []).Select(e => e.Message)));
                return await MarkClientCreatedAsync(user.Id, id, ct);
            }
            catch (StudioOutcomeUnknownException)
            {
                var found = await TryFindCreatedClientAsync(user, details!, ct);
                if (found is not null) return await MarkClientCreatedAsync(user.Id, found, ct);
                throw;   // stays "Creating"; the next request settles it
            }
            catch (StudioException)
            {
                await ReleaseClientClaimAsync(user.Id);   // the studio refused: a corrected request may try again
                throw;
            }
        }
        throw new StudioException(HttpStatusCode.ServiceUnavailable, "Your studio account is being set up; please try again in a moment.");
    }

    private async Task<(int homeLocation, string first, string last)> ValidateNewClientAsync(ApplicationUser user, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d is null) d = new StudioClientDetails();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(HttpStatusCode.BadRequest,
                "A first booking needs the studio's new-client details; missing: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(HttpStatusCode.UnprocessableEntity, "Your account has no e-mail address, which the studio requires.");
        if (d.BirthDate!.Value > DateOnly.FromDateTime(_gw.Time.GetUtcNow().UtcDateTime))
            throw new StudioException(HttpStatusCode.BadRequest, "birthDate cannot be in the future.");

        // the home location must be one the studio lists, the referral one of its referral types
        var locations = await _gw.ReadPagesAsync<M.Location>(async (offset, limit, c) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _gw.SiteId, RequestLimit = limit, RequestOffset = offset }, StudioGateway.Anon, c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct, maxPages: 20);
        if (!locations.Items.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(HttpStatusCode.BadRequest, $"The studio has no location {d.HomeLocationId}.");

        var referrals = await _gw.RunAsync(c => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId }, StudioGateway.Anon, c), ct);
        var allowed = referrals.ReferralTypes ?? [];
        if (allowed.Count > 0 && !allowed.Contains(d.ReferredBy!, StringComparer.OrdinalIgnoreCase))
            throw new StudioException(HttpStatusCode.BadRequest,
                "referredBy must be one of: " + string.Join(", ", allowed) + ".");

        var (first, last) = NamesFor(user, d);
        return (d.HomeLocationId!.Value, first, last);
    }

    /// <summary>The eShop identity holds no names: use the ones given, else derive them from the user name.</summary>
    private static (string, string) NamesFor(ApplicationUser user, StudioClientDetails d)
    {
        if (!string.IsNullOrWhiteSpace(d.FirstName) && !string.IsNullOrWhiteSpace(d.LastName))
            return (d.FirstName!.Trim(), d.LastName!.Trim());
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = !string.IsNullOrWhiteSpace(d.FirstName) ? d.FirstName!.Trim() : (parts.Length > 0 ? parts[0] : local);
        var last = !string.IsNullOrWhiteSpace(d.LastName) ? d.LastName!.Trim() : (parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : local);
        return (first, last);
    }

    private async Task<StudioClient> MarkClientCreatedAsync(string userId, string mindbodyId, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstAsync(c => c.UserId == userId, ct);
        row.MindbodyClientId = mindbodyId;
        row.Status = "Created";
        await _db.SaveChangesAsync(ct);
        return row;
    }

    private async Task ReleaseClientClaimAsync(string userId)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == userId && c.Status == "Creating");
        if (row is not null) { _db.StudioClients.Remove(row); await _db.SaveChangesAsync(); }
    }

    /// <summary>A "Creating" row: wait for the other request, or - when it never finished - settle it from the studio's side.</summary>
    private async Task SettleCreatingClientAsync(ApplicationUser user, StudioClient row, CancellationToken ct)
    {
        var age = _gw.Time.GetUtcNow().UtcDateTime - row.CreatedUtc;
        if (age < StaleAfter)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            if (age < PendingWait) return;   // loop again and re-read
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "Your studio account is being set up; please try again in a moment.");
        }
        var found = await TryFindCreatedClientAsync(user, null, ct);
        _db.ChangeTracker.Clear();
        if (found is not null) { await MarkClientCreatedAsync(user.Id, found, ct); return; }
        await ReleaseClientClaimAsync(user.Id);   // the studio never created it: allow a fresh attempt
    }

    private async Task<string?> TryFindCreatedClientAsync(ApplicationUser user, StudioClientDetails? d, CancellationToken ct)
    {
        var (first, last) = NamesFor(user, d ?? new StudioClientDetails());
        try
        {
            var r = await _gw.RunAsync(c => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = user.Email,
            }, StudioGateway.Anon, c), ct);
            var matches = (r.ClientDuplicates ?? []).Where(x => string.Equals(x.Email, user.Email, StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.Count == 1 ? matches[0].Id : null;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not settle client creation for {User}", user.Id);
            return null;
        }
    }

    // ===================================================================================================================
    // Class booking
    // ===================================================================================================================

    public async Task<StudioBookingResult> BookClassAsync(ApplicationUser user, int classId, StudioClientDetails? details, bool byStaff, CancellationToken ct)
    {
        var client = await EnsureClientAsync(user, details, ct);

        var key = $"class:{user.Id}:{classId}";
        var claimed = await ClaimBookingAsync(key, user.Id, "class", classId, ct);
        if (claimed is not null)
            return await ResolveExistingAsync(claimed, client, ct);

        try
        {
            var cls = await _catalog.FindClassAsync(classId, ct);
            if (cls is null || cls.IsCanceled == true)
                throw new StudioException(HttpStatusCode.NotFound, "That class is not in the studio's timetable.");
            if (!byStaff)
            {
                if (!StudioCatalogService.IsAttendable(cls))
                    throw new StudioException(HttpStatusCode.Conflict, "That class cannot be booked: it is full or not open to shoppers.");
            }

            var zone = await _gw.GetZoneAsync(ct);
            var response = await _gw.RunStaffAsync((token, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new M.AddClientToClassRequest
                {
                    ClientId = client.MindbodyClientId!,
                    ClassId = classId,
                    RequirePayment = false,
                    SendEmail = false,
                }
            }, StudioGateway.NoRetry, c), ct, write: true);

            var visit = response.Visit;
            if (visit?.Id is null || visit.WaitlistEntryId is not null)
                throw new StudioException(HttpStatusCode.Conflict, "That class is full.");

            var start = cls.StartDateTime is { } s ? StudioGateway.ToSiteTime(s, zone) : (DateTimeOffset?)null;
            var end = cls.EndDateTime is { } e ? StudioGateway.ToSiteTime(e, zone) : (DateTimeOffset?)null;
            await RecordBookedAsync(key, visit.Id.Value, classId, start, end, ct);
            return new StudioBookingResult("booked", visit.Id.Value, "class", classId, start, end, Created: true);
        }
        catch (StudioOutcomeUnknownException)
        {
            // Mindbody may have booked the place: settle from the client's schedule before answering.
            var settled = await SettleClassBookingAsync(key, client, classId, ct);
            if (settled is not null) return settled;
            throw;
        }
        catch (StudioException)
        {
            await ReleaseBookingClaimAsync(key);   // refused: nothing was booked, a retry must be able to try again
            throw;
        }
    }

    // ===================================================================================================================
    // Appointment booking
    // ===================================================================================================================

    public async Task<StudioBookingResult> BookAppointmentAsync(ApplicationUser user, int sessionTypeId, int locationId,
        DateTimeOffset startTime, long? staffId, StudioClientDetails? details, CancellationToken ct)
    {
        var client = await EnsureClientAsync(user, details, ct);
        var key = $"appt:{user.Id}:{sessionTypeId}:{locationId}:{startTime.UtcTicks}";
        var claimed = await ClaimBookingAsync(key, user.Id, "appointment", null, ct);
        if (claimed is not null)
            return await ResolveExistingAsync(claimed, client, ct);

        try
        {
            var sessionType = await _catalog.GetAppointmentSessionTypeAsync(sessionTypeId, ct);
            if (sessionType.ResourceRequired == true)
                throw new StudioException(HttpStatusCode.UnprocessableEntity, "This session needs a room or resource, which cannot be booked here.");
            var zone = await _gw.GetZoneAsync(ct);
            var localStart = TimeZoneInfo.ConvertTime(startTime, zone);

            // a trainer must be free at that start, at that location
            var day = DateOnly.FromDateTime(localStart.DateTime);
            var items = await _gw.ReadPagesAsync<M.Availability>(async (offset, limit, c) =>
            {
                var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                    RequestLocationIds = new[] { locationId },
                    RequestStaffIds = staffId is long sid ? new[] { sid } : null,
                    RequestStartDate = StudioGateway.DateWire(day),
                    RequestEndDate = StudioGateway.DateWire(day, endOfDay: true),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, StudioGateway.Anon, c);
                return (r.Availabilities, r.PaginationResponse?.TotalResults);
            }, ct, maxPages: 10);

            var match = items.Items
                .Where(a => a.StartDateTime is not null && a.Staff?.Id is not null)
                .Select(a => new
                {
                    a,
                    From = StudioGateway.ToSiteTime(a.StartDateTime!.Value, zone),
                    To = StudioGateway.ToSiteTime(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value, zone),
                })
                .FirstOrDefault(x => x.From <= localStart && localStart <= x.To);
            if (match is null)
                throw new StudioException(HttpStatusCode.Conflict, "No trainer is free at that time.");

            var response = await _gw.RunStaffAsync((token, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new M.AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = match.a.Staff!.Id!.Value,
                    StartDateTime = localStart,
                    ApplyPayment = false,
                    SendEmail = false,
                }
            }, StudioGateway.NoRetry, c), ct, write: true);

            var appt = response.Appointment;
            if (appt?.Id is null)
                throw new StudioException(HttpStatusCode.UnprocessableEntity, "The studio did not confirm the appointment.");
            var start = appt.StartDateTime is { } s ? StudioGateway.ToSiteTime(s, zone) : localStart;
            var end = appt.EndDateTime is { } e ? StudioGateway.ToSiteTime(e, zone) : start.Add(TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? 60));
            await RecordBookedAsync(key, appt.Id.Value, null, start, end, ct);
            return new StudioBookingResult("booked", appt.Id.Value, "appointment", null, start, end, Created: true);
        }
        catch (StudioOutcomeUnknownException)
        {
            var settled = await SettleAppointmentBookingAsync(key, client, startTime, ct);
            if (settled is not null) return settled;
            throw;
        }
        catch (StudioException)
        {
            await ReleaseBookingClaimAsync(key);
            throw;
        }
    }

    // ===================================================================================================================
    // Claims on bookings
    // ===================================================================================================================

    /// <summary>Insert the claim. Returns null when this caller owns it; otherwise the row another caller made earlier.</summary>
    private async Task<StudioBooking?> ClaimBookingAsync(string key, string userId, string kind, int? classId, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            var claim = new StudioBooking
            {
                ClaimKey = key, UserId = userId, Kind = kind, Status = "Pending", ClassId = classId,
                CreatedUtc = _gw.Time.GetUtcNow().UtcDateTime,
            };
            _db.StudioBookings.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return null;
            }
            catch (Exception ex) when (IsClaimRefused(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == key, ct);
                if (existing is not null) return existing;
                // the claim vanished between the refusal and the read: try again
            }
        }
        throw new StudioException(HttpStatusCode.ServiceUnavailable, "The booking could not be recorded; please try again.");
    }

    private async Task RecordBookedAsync(string key, long bookingId, int? classId, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstAsync(b => b.ClaimKey == key, CancellationToken.None);
        row.MindbodyBookingId = bookingId;
        row.Status = "Booked";
        row.ClassId = classId ?? row.ClassId;
        row.StartTime = start;
        row.EndTime = end;
        await _db.SaveChangesAsync(CancellationToken.None);   // the booking exists at the studio: always record it
    }

    private async Task ReleaseBookingClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == key && b.Status != "Booked");
        if (row is not null) { _db.StudioBookings.Remove(row); await _db.SaveChangesAsync(); }
    }

    /// <summary>A retried request meets an earlier claim: answer with what that request achieved.</summary>
    private async Task<StudioBookingResult> ResolveExistingAsync(StudioBooking existing, StudioClient client, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; ; waited += TimeSpan.FromMilliseconds(500))
        {
            if (existing.Status == "Booked")
                return new StudioBookingResult("booked", existing.MindbodyBookingId, existing.Kind, existing.ClassId, existing.StartTime, existing.EndTime, Created: false);

            var age = _gw.Time.GetUtcNow().UtcDateTime - existing.CreatedUtc;
            if (existing.Status == "Unknown" || age > StaleAfter)
            {
                var settled = existing.Kind == "class"
                    ? await SettleClassBookingAsync(existing.ClaimKey, client, existing.ClassId!.Value, ct)
                    : await SettleAppointmentBookingAsync(existing.ClaimKey, client, null, ct);
                if (settled is not null) return settled;
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The earlier booking attempt could not be confirmed yet; please try again.");
            }
            if (waited >= PendingWait)
                return new StudioBookingResult("pending", null, existing.Kind, existing.ClassId, existing.StartTime, existing.EndTime, Created: false);

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            _db.ChangeTracker.Clear();
            var fresh = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == existing.ClaimKey, ct);
            if (fresh is null) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The earlier booking attempt failed; please try again.");
            existing = fresh;
        }
    }

    private async Task<IReadOnlyList<M.VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var page = await _gw.ReadPagesAsync<M.VisitWithWaitlistInfo>(async (offset, limit, c) =>
        {
            var r = await _gw.RunStaffAsync((token, cc) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioGateway.DateWire(from),
                RequestEndDate = StudioGateway.DateWire(to, endOfDay: true),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct, maxPages: 5);
        if (page.Truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The schedule could not be read completely.");
        return page.Items;
    }

    private static bool IsCancelled(M.VisitWithWaitlistInfo v) =>
        v.AppointmentStatus is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")) || v.LateCancelled == true;

    /// <summary>Find the visit that proves a class booking landed; null when it did not (the claim is then released).</summary>
    private async Task<StudioBookingResult?> SettleClassBookingAsync(string key, StudioClient client, int classId, CancellationToken ct)
    {
        try
        {
            var today = await _gw.TodayAsync(ct);
            var cls = await _catalog.FindClassAsync(classId, ct);
            var zone = await _gw.GetZoneAsync(ct);
            var day = cls?.StartDateTime is { } s ? DateOnly.FromDateTime(StudioGateway.ToSiteTime(s, zone).DateTime) : today;
            var visits = await ReadScheduleAsync(client.MindbodyClientId!, day.AddDays(-1), day.AddDays(1), ct);
            var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && !IsCancelled(v));
            if (visit is not null)
            {
                var start = cls?.StartDateTime is { } cs ? StudioGateway.ToSiteTime(cs, zone) : (DateTimeOffset?)null;
                var end = cls?.EndDateTime is { } ce ? StudioGateway.ToSiteTime(ce, zone) : (DateTimeOffset?)null;
                await EnsureRowAsync(key, "class", classId);
                await RecordBookedAsync(key, visit.Id!.Value, classId, start, end, ct);
                return new StudioBookingResult("booked", visit.Id.Value, "class", classId, start, end, Created: true);
            }
            await ReleaseBookingClaimAsync(key);   // settled: it did not land
            return null;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Class booking {Key} left Unknown", key);
            await MarkUnknownAsync(key);
            return null;
        }
    }

    private async Task<StudioBookingResult?> SettleAppointmentBookingAsync(string key, StudioClient client, DateTimeOffset? startTime, CancellationToken ct)
    {
        try
        {
            if (startTime is null)
            {
                var row = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.ClaimKey == key, ct);
                startTime = row.StartTime;
            }
            if (startTime is null)
            {
                // the claim's time is in its key: appt:{user}:{type}:{location}:{ticks}
                var ticks = long.Parse(key[(key.LastIndexOf(':') + 1)..]);
                startTime = new DateTimeOffset(ticks, TimeSpan.Zero);
            }
            var zone = await _gw.GetZoneAsync(ct);
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startTime.Value, zone).DateTime);
            var visits = await ReadScheduleAsync(client.MindbodyClientId!, day.AddDays(-1), day.AddDays(1), ct);
            var visit = visits.FirstOrDefault(v => v.AppointmentId is not null && v.StartDateTime is { } vs
                && StudioGateway.ToSiteTime(vs, zone).UtcTicks == startTime.Value.UtcTicks && !IsCancelled(v));
            if (visit is not null)
            {
                var start = StudioGateway.ToSiteTime(visit.StartDateTime!.Value, zone);
                var end = visit.EndDateTime is { } ve ? StudioGateway.ToSiteTime(ve, zone) : (DateTimeOffset?)null;
                await RecordBookedAsync(key, visit.AppointmentId!.Value, null, start, end, ct);
                return new StudioBookingResult("booked", visit.AppointmentId.Value, "appointment", null, start, end, Created: true);
            }
            await ReleaseBookingClaimAsync(key);
            return null;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Appointment booking {Key} left Unknown", key);
            await MarkUnknownAsync(key);
            return null;
        }
    }

    private async Task EnsureRowAsync(string key, string kind, int? classId)
    {
        _db.ChangeTracker.Clear();
        if (!await _db.StudioBookings.AnyAsync(b => b.ClaimKey == key))
        {
            var parts = key.Split(':');
            _db.StudioBookings.Add(new StudioBooking { ClaimKey = key, UserId = parts[1], Kind = kind, ClassId = classId, Status = "Pending", CreatedUtc = _gw.Time.GetUtcNow().UtcDateTime });
            await _db.SaveChangesAsync();
        }
    }

    private async Task MarkUnknownAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == key);
        if (row is { Status: "Pending" }) { row.Status = "Unknown"; await _db.SaveChangesAsync(); }
    }

    // ===================================================================================================================
    // Cancelling
    // ===================================================================================================================

    public Task<StudioBookingResult> CancelClassAsync(ApplicationUser user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, "class", bookingId, ct);

    public Task<StudioBookingResult> CancelAppointmentAsync(ApplicationUser user, long bookingId, CancellationToken ct) =>
        CancelAsync(user, "appointment", bookingId, ct);

    private async Task<StudioBookingResult> CancelAsync(ApplicationUser user, string kind, long bookingId, CancellationToken ct)
    {
        // only a booking this app made for this caller can be cancelled; anything else looks like it does not exist
        var booking = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(
            b => b.Kind == kind && b.MindbodyBookingId == bookingId && b.UserId == user.Id && b.Status != "Pending" && b.Status != "Unknown", ct);
        if (booking is null)
            throw new StudioException(HttpStatusCode.NotFound, "No such booking.");
        if (booking.Status == "Cancelled")
            return new StudioBookingResult("cancelled", bookingId, kind, booking.ClassId, booking.StartTime, booking.EndTime, Created: false);

        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id && c.Status == "Created", ct)
                     ?? throw new StudioException(HttpStatusCode.NotFound, "No such booking.");

        var cancelKey = $"{kind}:{bookingId}";
        var claim = new StudioCancellation { ClaimKey = cancelKey, Status = "Pending", CreatedUtc = _gw.Time.GetUtcNow().UtcDateTime };
        _db.StudioCancellations.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsClaimRefused(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == cancelKey, ct);
            if (existing is { Status: "Done" })
                return new StudioBookingResult("cancelled", bookingId, kind, booking.ClassId, booking.StartTime, booking.EndTime, Created: false);
            // an earlier cancel is still running or never finished: see what the studio holds
            var settled = await SettleCancelAsync(booking, client, ct);
            if (settled is not null) return settled;
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The cancellation is still being processed; please try again.");
        }

        try
        {
            if (kind == "class")
            {
                await _gw.RunStaffAsync((token, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new M.RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = client.MindbodyClientId,
                        VisitId = checked((int)bookingId),
                        SendEmail = false,
                    }
                }, StudioGateway.NoRetry, c), ct, write: true);
            }
            else
            {
                await _gw.RunStaffAsync((token, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new M.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false }
                }, StudioGateway.NoRetry, c), ct, write: true);
            }
            return await FinishCancelAsync(booking, cancelKey);
        }
        catch (StudioOutcomeUnknownException)
        {
            var settled = await SettleCancelAsync(booking, client, ct);
            if (settled is not null) return settled;
            throw;
        }
        catch (StudioException)
        {
            await ReleaseCancelClaimAsync(cancelKey);   // refused: a retry may try again
            throw;
        }
    }

    /// <summary>The studio no longer holds the booking (or shows it cancelled): the cancellation is settled as done.</summary>
    private async Task<StudioBookingResult?> SettleCancelAsync(StudioBooking booking, StudioClient client, CancellationToken ct)
    {
        var cancelKey = $"{booking.Kind}:{booking.MindbodyBookingId}";
        try
        {
            var zone = await _gw.GetZoneAsync(ct);
            var day = booking.StartTime is { } st ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(st, zone).DateTime) : await _gw.TodayAsync(ct);
            var visits = await ReadScheduleAsync(client.MindbodyClientId!, day.AddDays(-1), day.AddDays(1), ct);
            var visit = booking.Kind == "class"
                ? visits.FirstOrDefault(v => v.Id == booking.MindbodyBookingId)
                : visits.FirstOrDefault(v => v.AppointmentId == booking.MindbodyBookingId);
            if (visit is null || IsCancelled(visit))
                return await FinishCancelAsync(booking, cancelKey);
            await ReleaseCancelClaimAsync(cancelKey);   // still booked: the claim is released and a retry can cancel
            return null;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Cancellation {Key} left unsettled", cancelKey);
            return null;
        }
    }

    private async Task<StudioBookingResult> FinishCancelAsync(StudioBooking booking, string cancelKey)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == booking.ClaimKey);
        if (row is not null)
        {
            // free the original key so the shopper can book that place again; keep the record for repeated DELETEs
            _db.StudioBookings.Remove(row);
            _db.StudioBookings.Add(new StudioBooking
            {
                ClaimKey = $"cancelled:{booking.Kind}:{booking.MindbodyBookingId}", UserId = row.UserId, Kind = row.Kind, Status = "Cancelled",
                MindbodyBookingId = row.MindbodyBookingId, ClassId = row.ClassId, StartTime = row.StartTime, EndTime = row.EndTime,
                CreatedUtc = row.CreatedUtc,
            });
        }
        var cancel = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.ClaimKey == cancelKey);
        if (cancel is not null) cancel.Status = "Done";
        await _db.SaveChangesAsync(CancellationToken.None);
        return new StudioBookingResult("cancelled", booking.MindbodyBookingId, booking.Kind, booking.ClassId, booking.StartTime, booking.EndTime, Created: false);
    }

    private async Task ReleaseCancelClaimAsync(string cancelKey)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.ClaimKey == cancelKey && c.Status == "Pending");
        if (row is not null) { _db.StudioCancellations.Remove(row); await _db.SaveChangesAsync(); }
    }
}
