using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; only needed with a shopper's first booking.</summary>
public record StudioProfile(
    string? FirstName, string? LastName, int? HomeLocationId, string? AddressLine1, string? City, string? State,
    string? PostalCode, string? BirthDate, string? MobilePhone, string? ReferralSource);

public record StudioBookingDto(long BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, long? StaffId,
    DateTimeOffset StartTime, DateTimeOffset EndTime);

/// <summary>Booking, cancelling and client provisioning. Every Mindbody write is claimed in the database first.</summary>
public class StudioBookings
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollDelay = TimeSpan.FromMilliseconds(200);

    private readonly MindbodyGateway _gw;
    private readonly StudioQueries _queries;
    private readonly SiteTimeProvider _siteTime;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookings> _logger;

    public StudioBookings(MindbodyGateway gw, StudioQueries queries, SiteTimeProvider siteTime, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioBookings> logger)
    {
        _gw = gw;
        _queries = queries;
        _siteTime = siteTime;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---- identity ---------------------------------------------------------------------------------------------------

    public async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user could not be found.");
    }

    public async Task<ApplicationUser> FindShopperAsync(string shopper)
    {
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        return user ?? throw new StudioException(404, $"Shopper '{shopper}' does not exist.");
    }

    // ---- client provisioning (once per eShop identity) -----------------------------------------------------------------

    private async Task<StudioClientLink> EnsureClientAsync(ApplicationUser user, StudioProfile? profile, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
            if (link is { State: StudioClientLink.Ready }) return link;

            if (link is null)
            {
                var checkedProfile = await ValidateProfileAsync(user, profile, ct);   // 4xx before anything is claimed
                var claim = new StudioClientLink { UserId = user.Id, State = StudioClientLink.Creating, CreatedUtc = _gw.UtcNow };
                _db.StudioClientLinks.Add(claim);
                try { await _db.SaveChangesAsync(ct); }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    _db.Entry(claim).State = EntityState.Detached;   // another request holds the claim: wait for it
                    await DelayAsync(ct);
                    continue;
                }
                return await CreateClientAsync(claim, user, checkedProfile, recovering: false, ct);
            }

            // Creating: wait for the holder; take over a claim that has gone stale (crashed holder / unknown outcome).
            if (_gw.UtcNow - link.CreatedUtc > StaleClaim)
            {
                var tracked = await _db.StudioClientLinks.FirstAsync(l => l.UserId == user.Id, ct);
                var checkedProfile = await ValidateProfileAsync(user, profile, ct);
                tracked.CreatedUtc = _gw.UtcNow;
                tracked.Revision++;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); continue; }
                return await CreateClientAsync(tracked, user, checkedProfile, recovering: true, ct);
            }
            await DelayAsync(ct);
        }
    }

    private sealed record CheckedProfile(string First, string Last, string Email, Location HomeLocation, string Address, string City,
        string State, string Postal, DateTimeOffset BirthDate, string Mobile, string Referral);

    private async Task<CheckedProfile> ValidateProfileAsync(ApplicationUser user, StudioProfile? p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", p?.FirstName); Need("lastName", p?.LastName); Need("addressLine1", p?.AddressLine1); Need("city", p?.City);
        Need("state", p?.State); Need("postalCode", p?.PostalCode); Need("birthDate", p?.BirthDate);
        Need("mobilePhone", p?.MobilePhone); Need("referralSource", p?.ReferralSource);
        if (p?.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs these details to register you with the studio: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(422, "Your account has no email address, which the studio requires.");
        if (!DateOnly.TryParseExact(p!.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob > DateOnly.FromDateTime(_gw.UtcNow.UtcDateTime))
            throw new StudioException(400, "birthDate must be a past date formatted yyyy-MM-dd.");

        // the home location must be one of the studio's locations
        var (locations, complete) = await StudioQueries.PageAll<Location>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.SiteApi.GetLocations(
                new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                { SiteId = _gw.SiteId, RequestLimit = limit, RequestOffset = offset }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
            return (res.Locations, res.PaginationResponse?.TotalResults);
        });
        var home = locations.FirstOrDefault(l => l.Id == p.HomeLocationId);
        if (home is null)
            throw complete
                ? new StudioException(422, $"Location {p.HomeLocationId} is not one of the studio's locations.")
                : new StudioException(503, "The studio's locations could not be read completely.");

        // the referral source must be one the studio knows
        var refs = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
            { SiteId = _gw.SiteId }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
        var referral = refs.ReferralTypes?.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(422, "referralSource must be one of: " + string.Join(", ", refs.ReferralTypes ?? []) + ".");

        // anything else this studio marks as required that we cannot supply must be reported, not guessed
        // Clients are created in consumer mode (no staff token), so the consumer-mode required fields apply.
        var required = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetRequiredClientFields(
            new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
            { SiteId = _gw.SiteId }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unsatisfiable = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unsatisfiable.Count > 0)
            throw new StudioException(422, "The studio requires details this app cannot collect: " + string.Join(", ", unsatisfiable) + ".");

        return new CheckedProfile(p.FirstName!.Trim(), p.LastName!.Trim(), user.Email!, home, p.AddressLine1!.Trim(), p.City!.Trim(),
            p.State!.Trim(), p.PostalCode!.Trim(), new DateTimeOffset(dob.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), p.MobilePhone!.Trim(), referral);
    }

    private async Task<StudioClientLink> CreateClientAsync(StudioClientLink claim, ApplicationUser user, CheckedProfile p, bool recovering, CancellationToken ct)
    {
        try
        {
            // The studio may already hold this client (earlier unknown outcome, another instance): adopt it.
            var existing = await FindClientAsync(p, ct);
            if (existing is null)
            {
                try
                {
                    var res = await _gw.WriteAsync((token, c) => _gw.Client.ClientApi.AddClient(
                        new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Body = new AddClientRequest
                            {
                                FirstName = p.First, LastName = p.Last, Email = p.Email, AddressLine1 = p.Address, City = p.City,
                                State = p.State, PostalCode = p.Postal, BirthDate = p.BirthDate, MobilePhone = p.Mobile,
                                ReferredBy = p.Referral, HomeLocation = p.HomeLocation,
                            },
                        }, MindbodyGateway.NoAuthorizationWrite, c), ct, needsStaffToken: false);
                    existing = res.Client is { Id: not null } ? (res.Client.Id, res.Client.UniqueId) : await FindClientAsync(p, ct);
                }
                catch (StudioException ex) when (ex.IsProviderRefusal)
                {
                    existing = await FindClientAsync(p, ct);       // refused because it already exists?
                    if (existing is null) throw;
                }
                catch (StudioOutcomeUnknownException)
                {
                    existing = await FindClientAsync(p, ct);       // settle: did it land?
                    if (existing is null)
                        throw new StudioException(503, "Your registration with the studio is being confirmed. Please repeat the request.", writeMayHaveLanded: true);
                }
            }
            if (existing is null)
                throw new StudioException(502, "The studio did not return the new client.", writeMayHaveLanded: true);

            claim.State = StudioClientLink.Ready;
            claim.MindbodyClientId = existing.Value.Id;
            claim.MindbodyUniqueId = existing.Value.UniqueId;
            claim.Revision++;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client linked for user {UserId} (recovering={Recovering})", user.Id, recovering);
            return claim;
        }
        catch (StudioException ex) when (!ex.WriteMayHaveLanded)
        {
            await ReleaseLinkAsync(claim);               // the studio refused: free the claim for the next request
            throw;
        }
    }

    private async Task ReleaseLinkAsync(StudioClientLink claim)
    {
        try
        {
            _db.StudioClientLinks.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not release client claim"); _db.ChangeTracker.Clear(); }
    }

    private async Task<(string Id, long? UniqueId)?> FindClientAsync(CheckedProfile p, CancellationToken ct)
    {
        var dup = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientDuplicates(
            new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
            { SiteId = _gw.SiteId, Authorization = token, RequestFirstName = p.First, RequestLastName = p.Last, RequestEmail = p.Email }, cancellationToken: c), ct);
        var hit = dup.ClientDuplicates?.FirstOrDefault(d => d.Id is not null
            && string.Equals(d.FirstName, p.First, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.LastName, p.Last, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.Email, p.Email, StringComparison.OrdinalIgnoreCase));
        return hit is null ? null : (hit.Id!, hit.UniqueId);
    }

    // ---- class booking ----------------------------------------------------------------------------------------------

    /// <summary>Books a shopper (or, for staff, any shopper who is already a client) into a class.</summary>
    public async Task<StudioBookingDto> BookClassAsync(ApplicationUser user, int classId, StudioProfile? profile, bool staff, CancellationToken ct)
    {
        var site = await _siteTime.GetAsync(ct);
        var cls = await FindClassAsync(site, classId, staff, ct);
        var now = _gw.UtcNow;
        if (cls is null || cls.IsCanceled == true)
            throw new StudioException(404, $"Class {classId} does not exist or was cancelled.");
        if (cls.StartDateTime <= now)
            throw new StudioException(409, "That class has already started.");
        if (!staff && !StudioQueries.IsAttendable(cls, now))
            throw new StudioException(409, "That class is not open for booking.");
        if (StudioQueries.IsFull(cls))
            throw new StudioException(409, "That class is full.");

        StudioClientLink link;
        if (staff)
        {
            link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id && l.State == StudioClientLink.Ready, ct)
                ?? throw new StudioException(409, "That shopper is not a studio client yet; they must make a first booking themselves.");
        }
        else
            link = await EnsureClientAsync(user, profile, ct);

        var key = $"class-booking:{user.Id}:{classId}";
        var row = await RunClaimedAsync(key, user.Id, StudioBooking.ClassKind, link.MindbodyClientId!,
            b => { b.ClassId = classId; b.StartTime = cls.StartDateTime!.Value; b.EndTime = cls.EndDateTime!.Value; },
            async (b, recovering, c) =>
            {
                var existing = recovering ? await FindVisitAsync(b, c) : null;
                if (existing is not null) { b.MindbodyBookingId = existing; return; }
                try
                {
                    var res = await _gw.WriteAsync((token, cc) => _gw.Client.ClassApi.AddClientToClass(
                        new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Authorization = token,
                            Body = new AddClientToClassRequest { ClientId = b.MindbodyClientId, ClassId = classId },
                        }, MindbodyGateway.WriteOptions, cc), c);
                    b.MindbodyBookingId = res.Visit?.Id ?? await FindVisitAsync(b, c)
                        ?? throw new StudioException(502, "The studio did not return the booking.", writeMayHaveLanded: true);
                }
                catch (StudioException ex) when (ex.IsProviderRefusal)
                {
                    var already = await FindVisitAsync(b, c);        // refused because already booked => it is done
                    if (already is null) throw;
                    b.MindbodyBookingId = already;
                }
                catch (StudioOutcomeUnknownException)
                {
                    var landed = await FindVisitAsync(b, c);         // settle the unknown outcome
                    if (landed is null) throw new StudioException(503, "Your booking is being confirmed. Please repeat the request.", writeMayHaveLanded: true);
                    b.MindbodyBookingId = landed;
                }
            }, ct);
        return ToDto(row);
    }

    private async Task<Class?> FindClassAsync(SiteTime site, int classId, bool staff, CancellationToken ct)
    {
        var today = site.Today(_gw.UtcNow);
        // the timetable only looks ahead a bounded time; search the near future first, then wider
        foreach (var span in new[] { 60, 366 })
        {
            var (list, _) = await _queries.FetchClassesAsync(site, today, today.AddDays(span), [classId], staff, ct);
            var hit = list.FirstOrDefault(c => c.Id == classId);
            if (hit is not null) return hit;
        }
        return null;
    }

    private async Task<long?> FindVisitAsync(StudioBooking b, CancellationToken ct, bool exactVisit = false)
    {
        var site = await _siteTime.GetAsync(ct);
        var day = site.DayOf(b.StartTime);
        var (visits, _) = await StudioQueries.PageAll<Visit>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.ClientApi.GetClientVisits(
                new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestClientId = b.MindbodyClientId,
                    RequestStartDate = site.StartOfDay(day), RequestEndDate = site.StartOfDay(day.AddDays(1)),
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), ct);
            return (res.Visits, res.PaginationResponse?.TotalResults);
        });
        return visits.FirstOrDefault(v => v.ClassId == b.ClassId && v.Id is not null && (!exactVisit || v.Id == b.MindbodyBookingId) && v.LateCancelled != true
            && !(v.AppointmentStatus?.ToString() ?? "").Contains("Cancel", StringComparison.OrdinalIgnoreCase))?.Id;
    }

    // ---- appointment booking ----------------------------------------------------------------------------------------

    public async Task<StudioBookingDto> BookAppointmentAsync(ApplicationUser user, int sessionTypeId, DateTimeOffset startTime, long? staffId,
        StudioProfile? profile, CancellationToken ct)
    {
        var type = await _queries.GetSessionTypeAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(StudioQueries.LengthMinutes(type));
        var site = await _siteTime.GetAsync(ct);
        if (startTime <= _gw.UtcNow) throw new StudioException(409, "That time has already passed.");

        var grid = await _queries.GetStartGridAsync(sessionTypeId, ct);
        if (!grid.Contains(site.TimeOf(startTime)))
            throw new StudioException(422, "That is not a time at which this session type can start.");

        var end = startTime + length;
        var day = site.DayOf(startTime);
        var (items, complete) = await StudioQueries.PageAll<Availability>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId, RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = site.StartOfDay(day), RequestEndDate = site.StartOfDay(day),
                    RequestStaffIds = staffId is null ? null : [staffId.Value],
                    RequestIncludeResourceAvailability = true, RequestLimit = limit, RequestOffset = offset,
                }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
            return (res.Availabilities, res.PaginationResponse?.TotalResults);
        });

        items = items.Select(a => a with
        {
            StartDateTime = a.StartDateTime is { } s ? site.FromWall(s) : null,
            EndDateTime = a.EndDateTime is { } e ? site.FromWall(e) : null,
            BookableEndDateTime = a.BookableEndDateTime is { } be ? site.FromWall(be) : null,
            ResourceAvailabilities = a.ResourceAvailabilities?.Select(r => r with
            {
                StartDateTime = r.StartDateTime is { } rs ? site.FromWall(rs) : null,
                EndDateTime = r.EndDateTime is { } re ? site.FromWall(re) : null,
            }).ToList(),
        }).ToList();
        var match = items
            .Where(a => a.StartDateTime is { } s && a.EndDateTime is { } e && s <= startTime && end <= e
                && (a.BookableEndDateTime is not { } be || startTime <= be)
                && a.Staff?.Id is not null && a.Location?.Id is not null)
            .OrderBy(a => a.Staff!.Id).FirstOrDefault();
        if (match is null)
            throw complete
                ? new StudioException(409, "No trainer is available at that time.")
                : new StudioException(503, "Availability could not be read completely. Please try again.");

        List<int>? resources = null;
        if (type.ResourceRequired == true && await UsesResourcesAsync(ct))
        {
            var free = match.ResourceAvailabilities?.FirstOrDefault(r => r.ResourceId is not null && r.StartDateTime <= startTime && r.EndDateTime >= end);
            if (free is null) throw new StudioException(409, "No room or resource is free at that time.");
            resources = [free.ResourceId!.Value];
        }

        var link = await EnsureClientAsync(user, profile, ct);
        var key = $"appt-booking:{user.Id}:{sessionTypeId}:{startTime.UtcDateTime:yyyyMMddTHHmmss}";
        var row = await RunClaimedAsync(key, user.Id, StudioBooking.AppointmentKind, link.MindbodyClientId!,
            b => { b.SessionTypeId = sessionTypeId; b.StaffId = match.Staff!.Id; b.LocationId = match.Location!.Id; b.StartTime = startTime; b.EndTime = end; },
            async (b, recovering, c) =>
            {
                var existing = recovering ? await FindAppointmentAsync(b, c) : null;
                if (existing is not null) { b.MindbodyBookingId = existing; return; }
                try
                {
                    var res = await _gw.WriteAsync((token, cc) => _gw.Client.AppointmentApi.AddAppointment(
                        new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = b.MindbodyClientId, LocationId = b.LocationId!.Value, SessionTypeId = sessionTypeId,
                                StaffId = b.StaffId, StartDateTime = b.StartTime, EndDateTime = b.EndTime,
                                ResourceIds = resources, ApplyPayment = false,
                            },
                        }, MindbodyGateway.NoAuthorizationWrite, cc), c, needsStaffToken: false);   // consumer mode: the staff login cannot book for staff
                    b.MindbodyBookingId = res.Appointment?.Id ?? await FindAppointmentAsync(b, c)
                        ?? throw new StudioException(502, "The studio did not return the booking.", writeMayHaveLanded: true);
                }
                catch (StudioException ex) when (ex.IsProviderRefusal)
                {
                    var already = await FindAppointmentAsync(b, c);
                    if (already is null) throw;
                    b.MindbodyBookingId = already;
                }
                catch (StudioOutcomeUnknownException)
                {
                    var landed = await FindAppointmentAsync(b, c);
                    if (landed is null) throw new StudioException(503, "Your booking is being confirmed. Please repeat the request.", writeMayHaveLanded: true);
                    b.MindbodyBookingId = landed;
                }
            }, ct);
        return ToDto(row);
    }

    private async Task<bool> UsesResourcesAsync(CancellationToken ct)
    {
        var res = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetAppointmentOptions(
            new MindbodyPublicApi.Requests.AppointmentApi.GetAppointmentOptionsRequest { SiteId = _gw.SiteId }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
        return res.Options?.Any(o => o.Name == "UseResourcesForAppointments" && string.Equals(o.Value, "true", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private async Task<long?> FindAppointmentAsync(StudioBooking b, CancellationToken ct, bool exactAppointment = false)
    {
        var site = await _siteTime.GetAsync(ct);
        var day = site.DayOf(b.StartTime);
        var (appts, _) = await StudioQueries.PageAll<Appointment>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestClientId = b.MindbodyClientId,
                    RequestStartDate = site.StartOfDay(day), RequestEndDate = site.StartOfDay(day.AddDays(1)),
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: c), ct);
            return (res.Appointments, res.PaginationResponse?.TotalResults);
        });
        return appts.FirstOrDefault(a => a.Id is not null && a.StartDateTime is { } st && site.FromWall(st) == b.StartTime && a.SessionTypeId == b.SessionTypeId
            && (!exactAppointment || a.Id == b.MindbodyBookingId) && !IsCancelled(a))?.Id;
    }

    private static bool IsCancelled(Appointment a) => (a.Status?.ToString() ?? "").Contains("Cancel", StringComparison.OrdinalIgnoreCase);

    // ---- claim -> Mindbody call -> record the result -----------------------------------------------------------------

    /// <summary>
    /// One intent, one Mindbody write. The ledger row (primary key = key) is inserted before the call; a second request
    /// for the same intent waits for the first one's recorded result and returns it as its own success.
    /// </summary>
    private async Task<StudioBooking> RunClaimedAsync(string key, string userId, string kind, string clientId,
        Action<StudioBooking> init, Func<StudioBooking, bool, CancellationToken, Task> perform, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);
            var recovering = false;

            if (row is null)
            {
                row = new StudioBooking { Key = key, UserId = userId, Kind = kind, State = StudioBooking.Claimed, MindbodyClientId = clientId, UpdatedUtc = _gw.UtcNow };
                init(row);
                _db.StudioBookings.Add(row);
                try { await _db.SaveChangesAsync(ct); }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    _db.Entry(row).State = EntityState.Detached;
                    await DelayAsync(ct);
                    continue;
                }
            }
            else if (row.State == StudioBooking.Booked)
                return row;
            else if (row.State == StudioBooking.Cancelled)
            {
                // a new request after a cancel: reuse the row as a fresh claim
                init(row);
                row.State = StudioBooking.Claimed; row.MindbodyBookingId = null; row.MindbodyClientId = clientId;
                row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                if (!await TrySaveAsync(ct)) continue;
            }
            else if (_gw.UtcNow - row.UpdatedUtc > StaleClaim && row.State == StudioBooking.Claimed)
            {
                row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                if (!await TrySaveAsync(ct)) continue;
                recovering = true;
            }
            else
            {
                _db.Entry(row).State = EntityState.Detached;
                await DelayAsync(ct);          // someone else is mid-flight: wait for their result
                continue;
            }

            try
            {
                await perform(row, recovering, ct);
                row.State = StudioBooking.Booked;
                row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Studio {Kind} booking {BookingId} recorded for user {UserId}", kind, row.MindbodyBookingId, userId);
                return row;
            }
            catch (StudioException ex) when (!ex.WriteMayHaveLanded)
            {
                await ReleaseBookingAsync(row);   // the studio refused: free the key
                throw;
            }
            catch (StudioException)
            {
                // 502/503: the outcome may be unknown. The row stays Claimed but is made takeable at once, so the
                // caller's repeat of the same request settles it (reconciling with the studio first).
                row.UpdatedUtc = _gw.UtcNow - StaleClaim - StaleClaim;
                await TrySaveAsync(CancellationToken.None);
                throw;
            }
        }
    }

    /// <summary>A second insert of the same primary key: the relational providers raise DbUpdateException, the in-memory one a raw ArgumentException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return false; }
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not release booking claim"); _db.ChangeTracker.Clear(); }
    }

    private static async Task DelayAsync(CancellationToken ct)
    {
        try { await Task.Delay(PollDelay, ct); }
        catch (OperationCanceledException) { throw new StudioException(503, "Your request is still being processed. Please repeat it."); }
    }

    // ---- cancel ---------------------------------------------------------------------------------------------------------

    public async Task<StudioBookingDto> CancelAsync(ApplicationUser user, string kind, long bookingId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.MindbodyBookingId == bookingId && b.UserId == user.Id, ct)
                ?? throw new StudioException(404, "Booking not found.");
            if (row.State == StudioBooking.Cancelled) return ToDto(row);
            if (row.State == StudioBooking.Claimed)
                throw new StudioException(404, "Booking not found.");

            var recovering = false;
            if (row.State == StudioBooking.Booked)
            {
                if (row.StartTime <= _gw.UtcNow) throw new StudioException(409, "That booking has already started and cannot be cancelled.");
                row.State = StudioBooking.Cancelling; row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                if (!await TrySaveAsync(ct)) continue;
            }
            else if (_gw.UtcNow - row.UpdatedUtc > StaleClaim)   // Cancelling and stale: settle it ourselves
            {
                row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                if (!await TrySaveAsync(ct)) continue;
                recovering = true;
            }
            else
            {
                _db.Entry(row).State = EntityState.Detached;
                await DelayAsync(ct);
                continue;
            }

            try
            {
                if (recovering && !await StillBookedAsync(row, ct)) { }
                else await CancelAtStudioAsync(row, ct);
                row.State = StudioBooking.Cancelled; row.UpdatedUtc = _gw.UtcNow; row.Revision++;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Studio {Kind} booking {BookingId} cancelled for user {UserId}", kind, bookingId, user.Id);
                return ToDto(row);
            }
            catch (StudioException ex) when (!ex.WriteMayHaveLanded)
            {
                row.State = StudioBooking.Booked; row.UpdatedUtc = _gw.UtcNow; row.Revision++;   // refused: still booked
                await TrySaveAsync(CancellationToken.None);
                throw;
            }
            catch (StudioException)
            {
                row.UpdatedUtc = _gw.UtcNow - StaleClaim - StaleClaim;   // unknown outcome: let the repeat settle it
                await TrySaveAsync(CancellationToken.None);
                throw;
            }
        }
    }

    private async Task CancelAtStudioAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            if (row.Kind == StudioBooking.ClassKind)
                await _gw.WriteAsync((token, c) => _gw.Client.ClassApi.RemoveClientFromClass(
                    new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        { ClientId = row.MindbodyClientId, ClassId = row.ClassId!.Value, VisitId = checked((int)row.MindbodyBookingId!.Value) },
                    }, MindbodyGateway.WriteOptions, c), ct);
            else
                await _gw.WriteAsync((token, c) => _gw.Client.AppointmentApi.UpdateAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyBookingId!.Value, Execute = "cancel" },
                    }, MindbodyGateway.WriteOptions, c), ct);
        }
        catch (StudioException ex) when (ex.IsProviderRefusal)
        {
            if (await StillBookedAsync(row, ct)) throw;      // refused and still booked => real refusal; gone => done
        }
        catch (StudioOutcomeUnknownException)
        {
            if (await StillBookedAsync(row, ct))
                throw new StudioException(503, "Your cancellation is being confirmed. Please repeat the request.", writeMayHaveLanded: true);
        }
    }

    private async Task<bool> StillBookedAsync(StudioBooking row, CancellationToken ct) =>
        row.Kind == StudioBooking.ClassKind
            ? await FindVisitAsync(row, ct, exactVisit: true) is not null
            : await FindAppointmentAsync(row, ct, exactAppointment: true) is not null;

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.MindbodyBookingId ?? 0, b.Kind, b.State == StudioBooking.Cancelled ? "cancelled" : "booked", b.ClassId, b.SessionTypeId, b.StaffId, b.StartTime, b.EndTime);
}
