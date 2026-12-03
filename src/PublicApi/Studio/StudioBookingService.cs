using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio clients, bookings and cancellations. Every write: claim, call Mindbody, record.</summary>
public class StudioBookingService
{
    private static readonly TimeSpan PendingLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollFor = TimeSpan.FromSeconds(10);
    private const string NotesMarkerPrefix = "eShopOnWeb:";

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly StudioCatalogService _catalog;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;
    private readonly TimeProvider _time;

    public StudioBookingService(MindbodyGateway gateway, SiteClock clock, StudioCatalogService catalog, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger, TimeProvider time)
    {
        _gw = gateway;
        _clock = clock;
        _catalog = catalog;
        _db = db;
        _users = users;
        _logger = logger;
        _time = time;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;
    private static string KeyOf(string userName) => userName.Trim().ToUpperInvariant();

    // =================================================================== identity

    private async Task<ApplicationUser> RequireUserAsync(string? userName, bool admin)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null
            : await _users.FindByNameAsync(userName.Trim()) ?? await _users.FindByEmailAsync(userName.Trim());
        if (user is null)
            throw admin
                ? StudioException.NotFound("shopper_not_found", "There is no such shopper.")
                : StudioException.NotFound("user_not_found", "Your account could not be found.");
        return user;
    }

    // ==================================================================== clients

    /// <summary>The studio client of this eShop identity, created once (with the profile) when there is none.</summary>
    private async Task<string> EnsureClientAsync(ApplicationUser user, StudioProfile? profile, CancellationToken ct)
    {
        var key = KeyOf(user.UserName!);
        var email = user.Email ?? (user.UserName!.Contains('@') ? user.UserName : null);

        for (var round = 0; round < 24; round++)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserKey == key, ct);
            if (row is { State: StudioClient.Active, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row is null)
            {
                // a client this application created earlier (the store may have been lost): recognised by its marker
                var known = await FindOwnClientAsync(key, email, ct);
                if (known is not null)
                {
                    await TryInsertAsync(new StudioClient { UserKey = key, MindbodyClientId = known.Id, HomeLocationId = known.HomeLocation?.Id ?? 0, State = StudioClient.Active, ClaimedAtUtc = UtcNow });
                    return known.Id!;
                }

                var checkedProfile = await ValidateProfileAsync(profile, ct);

                // claim: the primary key refuses the second creator
                var claim = new StudioClient { UserKey = key, State = StudioClient.Pending, HomeLocationId = checkedProfile.HomeLocationId, ClaimedAtUtc = UtcNow };
                if (!await TryInsertAsync(claim)) continue;

                try
                {
                    var created = await CreateClientAsync(user, email, key, checkedProfile, ct);
                    claim.MindbodyClientId = created;
                    claim.State = StudioClient.Active;
                    await _db.SaveChangesAsync(ct);
                    return created;
                }
                catch (UnknownOutcomeException)
                {
                    var found = await ReconcileClientAsync(key, email, ct);
                    if (found is not null)
                    {
                        claim.MindbodyClientId = found;
                        claim.State = StudioClient.Active;
                        await _db.SaveChangesAsync(ct);
                        return found;
                    }
                    _logger.LogWarning("Studio client creation for a shopper has an unconfirmed outcome");
                    throw StudioException.Conflict("outcome_unconfirmed", "The studio did not confirm the registration; try again shortly.");
                }
                catch (StudioException)
                {
                    _db.StudioClients.Remove(claim); // the studio refused: release the claim
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
            }

            // somebody else's pending claim: wait for it, or settle it once it is stale
            if (UtcNow - row.ClaimedAtUtc > PendingLease)
            {
                var found = await ReconcileClientAsync(key, email, ct);
                if (found is not null)
                {
                    row.MindbodyClientId = found;
                    row.State = StudioClient.Active;
                }
                else
                {
                    _db.StudioClients.Remove(row);
                }
                await _db.SaveChangesAsync(ct);
                continue;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
            _db.Entry(row).State = EntityState.Detached;
            if (round == 23)
                throw StudioException.Conflict("registration_in_progress", "Your studio registration is being created; try again shortly.");
        }
        throw StudioException.Conflict("registration_in_progress", "Your studio registration is being created; try again shortly.");
    }

    private async Task<bool> TryInsertAsync(StudioClient row)
    {
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    private sealed record ValidProfile(int HomeLocationId, string AddressLine1, string City, string State, string PostalCode,
        DateTime BirthDate, string MobilePhone, string ReferredBy);

    private async Task<ValidProfile> ValidateProfileAsync(StudioProfile? p, CancellationToken ct)
    {
        var missing = new List<string>();
        if (p?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p?.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(p?.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(p?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p?.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("profile_required",
                "Your first booking needs these details for the studio: " + string.Join(", ", missing) + ".");

        if (!DateTimeOffset.TryParse(p!.BirthDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var born)
            || born.Year < 1900 || born.UtcDateTime.Date >= UtcNow.Date)
            throw StudioException.BadRequest("invalid_birth_date", "birthDate must be a date in the past (yyyy-MM-dd).");

        var locations = await _gw.ReadAllAsync<Location>("GetLocations", true, 20, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (locations.All(l => l.Id != p.HomeLocationId))
            throw StudioException.BadRequest("invalid_home_location", "homeLocationId is not one of the studio's locations.");

        var referrals = await _gw.ReadAsync("GetClientReferralTypes", true, (token, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: c), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("invalid_referral",
                "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        return new ValidProfile(p.HomeLocationId!.Value, p.AddressLine1!.Trim(), p.City!.Trim(), p.State!.Trim(),
            p.PostalCode!.Trim(), born.UtcDateTime.Date, p.MobilePhone!.Trim(), referral);
    }

    private async Task<string> CreateClientAsync(ApplicationUser user, string? email, string key, ValidProfile p, CancellationToken ct)
    {
        var local = user.UserName!.Split('@')[0];
        var birthParam = await _clock.DateParamAsync(p.BirthDate, ct);
        var response = await _gw.WriteAsync("AddClient", (token, c) => _gw.WriteClient.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                LastName = "Shopper",
                Email = email,
                AddressLine1 = p.AddressLine1,
                City = p.City,
                State = p.State,
                PostalCode = p.PostalCode,
                BirthDate = birthParam,
                MobilePhone = p.MobilePhone,
                ReferredBy = p.ReferredBy,
                HomeLocation = new Location { Id = p.HomeLocationId },
                Notes = NotesMarkerPrefix + key,
            },
        }, cancellationToken: c));

        if (response.Client?.Id is { Length: > 0 } id && response.Errors is not { Count: > 0 })
            return id;

        // the studio already has this person (or refused part of it): adopt only a client carrying our own marker
        var own = await FindOwnClientAsync(key, email, ct);
        if (own?.Id is not null) return own.Id;
        throw StudioException.Conflict("studio_client_exists",
            "The studio already has a client for this e-mail; ask the front desk to link it to your account.");
    }

    private async Task<ClientWithSuspensionInfo?> FindOwnClientAsync(string key, string? email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var clients = await _gw.ReadAllAsync<ClientWithSuspensionInfo>("GetClients", true, 5, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);
        var marker = NotesMarkerPrefix + key;
        return clients.FirstOrDefault(c => c.Id is not null && string.Equals(c.Notes?.Trim(), marker, StringComparison.Ordinal)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string?> ReconcileClientAsync(string key, string? email, CancellationToken ct)
    {
        try { return (await FindOwnClientAsync(key, email, ct))?.Id; }
        catch (StudioException) { return null; }
    }

    // ==================================================================== claims

    private sealed record Claim(StudioBooking Row, bool AlreadyBooked, bool Stale);

    private async Task<Claim> ClaimAsync(string kind, string clientId, string target, string ownerKey, Action<StudioBooking> fill, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        for (var round = 0; round < 40; round++)
        {
            var latest = await _db.StudioBookings
                .Where(b => b.Kind == kind && b.MindbodyClientId == clientId && b.Target == target)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            var generation = 0;
            if (latest is not null)
            {
                if (latest.State == StudioBooking.Booked) return new Claim(latest, true, false);
                if (latest.State is StudioBooking.Pending or StudioBooking.Cancelling)
                {
                    if (UtcNow - latest.ClaimedAtUtc > PendingLease) return new Claim(latest, false, true);
                    if (waited >= PollFor)
                        throw StudioException.Conflict("booking_in_progress", "This booking is already being processed; try again shortly.");
                    await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
                    waited += TimeSpan.FromMilliseconds(400);
                    _db.Entry(latest).State = EntityState.Detached;
                    continue;
                }
                generation = latest.Generation + 1; // after a cancellation the same target can be booked again
            }

            var row = new StudioBooking
            {
                Kind = kind, MindbodyClientId = clientId, Target = target, Generation = generation,
                State = StudioBooking.Pending, OwnerUserKey = ownerKey, ClaimedAtUtc = UtcNow,
            };
            fill(row);
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(row, false, false);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(row).State = EntityState.Detached; // the second caller: look at what the first one did
            }
        }
        throw StudioException.Conflict("booking_in_progress", "This booking is already being processed; try again shortly.");
    }

    private async Task ReleaseIfPendingAsync(StudioBooking row)
    {
        if (_db.Entry(row).State == EntityState.Detached || row.State != StudioBooking.Pending) return;
        try { await ReleaseAsync(row); } catch (DbUpdateException) { }
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static StudioBookingDto ToDto(StudioBooking b) => new(b.Kind, b.BookingId ?? 0, b.ClassId, b.SessionTypeId, b.LocationId,
        DateTimeOffset.TryParse(b.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : null,
        DateTimeOffset.TryParse(b.EndTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : null);

    private static string Iso(DateTimeOffset? t) => t?.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture) ?? "";

    // ============================================================== class booking

    /// <summary>Books a place in a class. <paramref name="admin"/>: any non-cancelled class in the timetable.</summary>
    public async Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string? userName, int? classId,
        StudioProfile? profile, bool admin, CancellationToken ct)
    {
        if (classId is null or <= 0) throw StudioException.BadRequest("class_required", "classId is required.");
        var user = await RequireUserAsync(userName, admin);
        var zone = await _clock.GetZoneAsync(ct);
        var now = await _clock.NowAsync(ct);

        // the class must be one the timetable shows
        var today = DateOnly.FromDateTime(now);
        var found = (await _catalog.ReadClassesAsync(today, today.AddDays(365), hideCanceled: false, schedulingWindow: !admin,
            new[] { classId.Value }, ct)).FirstOrDefault(c => c.Id == classId);
        if (found is null)
            throw StudioException.NotFound("class_not_found", "That class is not in the timetable.");
        if (found.IsCanceled == true)
            throw StudioException.Conflict("class_cancelled", "That class has been cancelled.");
        if (found.StartDateTime is null || found.EndDateTime is null || StudioCatalogService.WallOf(found.EndDateTime) <= now)
            throw StudioException.Conflict("class_over", "That class is already over.");
        if (!admin && (found.Active != true || found.IsAvailable != true))
            throw StudioException.Conflict("class_not_bookable", "That class cannot be booked.");
        if (found.MaxCapacity is int max && found.TotalBooked is int booked && booked >= max)
            throw StudioException.Conflict("class_full", "That class is full.");

        var clientId = await EnsureClientAsync(user, profile, ct);
        var ownerKey = KeyOf(user.UserName!);
        var start = SiteClock.FromWire(found.StartDateTime, zone);
        var end = SiteClock.FromWire(found.EndDateTime, zone);
        var id = classId.Value;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = await ClaimAsync(StudioBooking.KindClass, clientId, id.ToString(CultureInfo.InvariantCulture), ownerKey, r =>
            {
                r.ClassId = id; r.LocationId = found.Location?.Id; r.StartTime = Iso(start); r.EndTime = Iso(end);
            }, ct);
            if (claim.AlreadyBooked) return (ToDto(claim.Row), false);

            if (claim.Stale)
            {
                // an earlier attempt never finished: settle it from the studio before doing anything else
                var visit = await FindClassVisitAsync(clientId, id, found.StartDateTime, ct);
                if (visit?.Id is not null) return (await RecordClassBookedAsync(claim.Row, visit.Id.Value, ct), false);
                await ReleaseAsync(claim.Row);
                continue;
            }

            try
            {
                // already in the class at the studio (booked before this store existed or was lost)? then it is done
                var present = await FindClassVisitAsync(clientId, id, found.StartDateTime, ct);
                if (present?.Id is not null) return (await RecordClassBookedAsync(claim.Row, present.Id.Value, ct), false);

                var response = await _gw.WriteAsync("AddClientToClass", (token, c) => _gw.WriteClient.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = id },
                }, cancellationToken: c));
                var v = response.Visit;
                if (v?.Id is null || v.WaitlistEntryId is not null)
                {
                    await ReleaseAsync(claim.Row);
                    throw StudioException.Conflict("class_full", "That class is full.");
                }
                return (await RecordClassBookedAsync(claim.Row, v.Id.Value, ct), true);
            }
            catch (UnknownOutcomeException)
            {
                Visit? visit;
                try { visit = await FindClassVisitAsync(clientId, id, found.StartDateTime, ct); }
                catch (StudioException)
                {
                    throw StudioException.Conflict("outcome_unconfirmed", "The studio did not confirm the booking; check again shortly.");
                }
                if (visit?.Id is not null) return (await RecordClassBookedAsync(claim.Row, visit.Id.Value, ct), true);
                await ReleaseAsync(claim.Row); // the studio has nothing: it was not booked
                throw StudioException.Dependency("studio_unavailable", "The booking did not go through; please try again.");
            }
            catch (StudioException)
            {
                await ReleaseIfPendingAsync(claim.Row);
                // a booking the studio says already exists is a success for a repeat of the same request
                var existing = await TryFindClassVisitAsync(clientId, id, found.StartDateTime, ct);
                if (existing?.Id is not null)
                {
                    var again = await ClaimAsync(StudioBooking.KindClass, clientId, id.ToString(CultureInfo.InvariantCulture), ownerKey, r =>
                    {
                        r.ClassId = id; r.LocationId = found.Location?.Id; r.StartTime = Iso(start); r.EndTime = Iso(end);
                    }, ct);
                    if (again.AlreadyBooked) return (ToDto(again.Row), false);
                    return (await RecordClassBookedAsync(again.Row, existing.Id.Value, ct), false);
                }
                throw;
            }
        }
        throw StudioException.Conflict("booking_in_progress", "This booking is already being processed; try again shortly.");
    }

    private async Task<StudioBookingDto> RecordClassBookedAsync(StudioBooking row, long visitId, CancellationToken ct)
    {
        row.BookingId = visitId;
        row.State = StudioBooking.Booked;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(row);
    }

    private async Task<Visit?> TryFindClassVisitAsync(string clientId, int classId, DateTimeOffset? start, CancellationToken ct)
    {
        try { return await FindClassVisitAsync(clientId, classId, start, ct); }
        catch (StudioException) { return null; }
    }

    /// <summary>The client's live visit in a class, read back from the studio.</summary>
    private async Task<Visit?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset? classStart, CancellationToken ct)
    {
        var day = classStart is null ? DateTime.UtcNow.Date : StudioCatalogService.WallOf(classStart).Date;
        var visits = await _gw.ReadAllAsync<Visit>("GetClientVisits", true, 5, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = await _clock.DateParamAsync(day, c),
                RequestEndDate = await _clock.DateParamAsync(day, c),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && !IsCancelled(v.AppointmentStatus));
    }

    private static bool IsCancelled(AppointmentStatus? s)
        => s is not null && (s == AppointmentStatus.Cancelled || s == AppointmentStatus.LateCancelled);

    // ========================================================= appointment booking

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string? userName, int? sessionTypeId,
        DateTimeOffset? startTime, int? locationId, StudioProfile? profile, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("session_type_required", "sessionTypeId is required.");
        if (startTime is null) throw StudioException.BadRequest("start_time_required", "startTime is required (ISO-8601 with offset).");
        var user = await RequireUserAsync(userName, false);
        var zone = await _clock.GetZoneAsync(ct);
        var now = await _clock.NowAsync(ct);

        var type = await _catalog.RequireSessionTypeAsync(sessionTypeId.Value, ct);
        if (type.ResourceRequired == true)
            throw StudioException.Conflict("resource_required", "That session needs a room or equipment and cannot be booked online here.");

        var wall = SiteClock.ToWall(startTime.Value, zone);
        if (wall <= now) throw StudioException.BadRequest("start_in_the_past", "startTime must be in the future.");
        var grid = await _catalog.ReadStartGridAsync(sessionTypeId.Value, ct);
        if (wall.Second != 0 || wall.Millisecond != 0 || !grid.Contains(wall.TimeOfDay))
            throw StudioException.BadRequest("not_a_session_time", "The session cannot start at that time; see /api/studio/slots.");

        var length = TimeSpan.FromMinutes(StudioCatalogService.LengthMinutes(type));
        var wallEnd = wall + length;

        // a trainer (and place) that is actually free for the whole session
        var date = DateOnly.FromDateTime(wall);
        var items = await _gw.ReadAllAsync<Availability>("GetBookableItems", true, 20, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
                RequestStartDate = await _clock.DateParamAsync(date.ToDateTime(TimeOnly.MinValue), c),
                RequestEndDate = await _clock.DateParamAsync(date.ToDateTime(TimeOnly.MinValue), c),
                RequestLocationIds = locationId is null ? null : new[] { locationId.Value },
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        var free = items
            .Where(a => a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is not null && a.EndDateTime is not null)
            // availabilities come back as real instants (they carry the studio's offset)
            .Where(a => SiteClock.ToWall(a.StartDateTime!.Value, zone) <= wall
                        && wall <= SiteClock.ToWall((a.BookableEndDateTime ?? a.EndDateTime)!.Value, zone)
                        && wallEnd <= SiteClock.ToWall(a.EndDateTime!.Value, zone))
            .OrderBy(a => a.Staff!.Id).FirstOrDefault();
        if (free is null)
            throw StudioException.Conflict("no_trainer_available", "No trainer is free at that time.");

        var clientId = await EnsureClientAsync(user, profile, ct);
        var ownerKey = KeyOf(user.UserName!);
        var startOffset = SiteClock.WallToOffset(wall, zone);
        var endOffset = TimeZoneInfo.ConvertTime(startOffset.Add(length), zone);
        var sessionId = sessionTypeId.Value;
        var staffId = free.Staff!.Id!.Value;
        var location = free.Location!.Id!.Value;
        var target = $"{sessionId}:{wall.Ticks}";
        _logger.LogInformation("Booking session type {SessionType} at {Start:o} with staff {Staff} at location {Location}", sessionId, startOffset, staffId, location);
        void Fill(StudioBooking r) { r.SessionTypeId = sessionId; r.LocationId = location; r.StartTime = Iso(startOffset); r.EndTime = Iso(endOffset); }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = await ClaimAsync(StudioBooking.KindAppointment, clientId, target, ownerKey, Fill, ct);
            if (claim.AlreadyBooked) return (ToDto(claim.Row), false);
            if (claim.Stale)
            {
                var existing = await FindAppointmentAsync(clientId, sessionId, wall, ct);
                if (existing?.Id is not null) return (await RecordAppointmentBookedAsync(claim.Row, existing.Id.Value), false);
                await ReleaseAsync(claim.Row);
                continue;
            }

            try
            {
                var present = await FindAppointmentAsync(clientId, sessionId, wall, ct);
                if (present?.Id is not null) return (await RecordAppointmentBookedAsync(claim.Row, present.Id.Value), false);

                var response = await _gw.WriteAsync("AddAppointment", (token, c) => _gw.WriteClient.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = location,
                        SessionTypeId = sessionId,
                        StaffId = staffId,
                        StartDateTime = startOffset.ToUniversalTime(),
                    },
                }, UtcStartTimeAsZ, cancellationToken: c));
                if (response.Appointment?.Id is null)
                    throw new UnknownOutcomeException("AddAppointment", new InvalidOperationException("no appointment in the answer"));
                return (await RecordAppointmentBookedAsync(claim.Row, response.Appointment.Id.Value), true);
            }
            catch (UnknownOutcomeException)
            {
                Appointment? existing;
                try { existing = await FindAppointmentAsync(clientId, sessionId, wall, ct); }
                catch (StudioException)
                {
                    throw StudioException.Conflict("outcome_unconfirmed", "The studio did not confirm the booking; check again shortly.");
                }
                if (existing?.Id is not null) return (await RecordAppointmentBookedAsync(claim.Row, existing.Id.Value), true);
                await ReleaseAsync(claim.Row);
                throw StudioException.Dependency("studio_unavailable", "The booking did not go through; please try again.");
            }
            catch (StudioException)
            {
                await ReleaseIfPendingAsync(claim.Row);
                throw;
            }
        }
        throw StudioException.Conflict("booking_in_progress", "This booking is already being processed; try again shortly.");
    }


    /// <summary>
    /// Mindbody reads a start time written with a numeric offset ("+00:00") wrongly when it checks the trainer's
    /// availability, but reads the same instant written with "Z" correctly. The SDK writes the offset form, so the
    /// body's start time is rewritten to the "Z" form (the same instant) for this one call.
    /// </summary>
    private static readonly MindbodyPublicApi.Core.RequestOptions UtcStartTimeAsZ = new()
    {
        Hooks = new[]
        {
            MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest(async (request, _, ct) =>
            {
                if (request.Content is null) return;
                var json = await request.Content.ReadAsStringAsync(ct);
                var rewritten = System.Text.RegularExpressions.Regex.Replace(json,
                    @"(""StartDateTime"":""[^""+]+)\+00:00""", @"$1Z""");
                if (rewritten == json) return;
                request.Content = new System.Net.Http.StringContent(rewritten, System.Text.Encoding.UTF8, "application/json");
            }),
        },
    };

    private async Task<StudioBookingDto> RecordAppointmentBookedAsync(StudioBooking row, long appointmentId)
    {
        row.BookingId = appointmentId;
        row.State = StudioBooking.Booked;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(row);
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var all = await ReadClientAppointmentsAsync(clientId, wall.Date, wall.Date, null, ct);
        return all.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime is not null
            && StudioCatalogService.WallOf(a.StartDateTime) == wall && !IsCancelled(a.Status));
    }

    private static bool IsCancelled(Status? s) => s is not null && (s == Status.Cancelled || s == Status.LateCancelled);

    private Task<List<Appointment>> ReadClientAppointmentsAsync(string clientId, DateTime from, DateTime to, IReadOnlyList<int>? ids, CancellationToken ct)
        => _gw.ReadAllAsync<Appointment>("GetStaffAppointments", true, 5, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = await _clock.DateParamAsync(from, c),
                RequestEndDate = await _clock.DateParamAsync(to, c),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);

    // ========================================================================= cancel

    public async Task CancelClassBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName, false);
        var key = KeyOf(user.UserName!);
        var row = await FindOwnedAsync(StudioBooking.KindClass, bookingId, key, ct);
        if (row.State == StudioBooking.Cancelled) return; // a repeat of a cancellation that went through
        try { await BeginCancelAsync(row, ct); }
        catch (AlreadyCancelled) { return; }

        try
        {
            await _gw.WriteAsync("RemoveClientFromClass", (token, c) => _gw.WriteClient.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, VisitId = (int)bookingId },
            }, cancellationToken: c));
            await FinishCancelAsync(row);
        }
        catch (UnknownOutcomeException)
        {
            bool? gone = null;
            try
            {
                DateTimeOffset.TryParse(row.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s);
                var day = s == default ? DateTime.UtcNow.Date : s.DateTime.Date;
                var visits = await _gw.ReadAllAsync<Visit>("GetClientVisits", true, 5, async (token, limit, offset, c) =>
                {
                    var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                    {
                        SiteId = _gw.SiteId, Authorization = token, RequestClientId = row.MindbodyClientId,
                        RequestStartDate = await _clock.DateParamAsync(day, c), RequestEndDate = await _clock.DateParamAsync(day, c),
                        RequestLimit = limit, RequestOffset = offset,
                    }, cancellationToken: c);
                    return (r.Visits, r.PaginationResponse?.TotalResults);
                }, ct);
                var visit = visits.FirstOrDefault(v => v.Id == bookingId);
                gone = visit is null || visit.LateCancelled == true || IsCancelled(visit.AppointmentStatus);
            }
            catch (StudioException) { }

            if (gone == true) { await FinishCancelAsync(row); return; }
            if (gone == false)
            {
                await RevertCancelAsync(row);
                throw StudioException.Dependency("studio_unavailable", "The cancellation did not go through; please try again.");
            }
            throw StudioException.Conflict("outcome_unconfirmed", "The studio did not confirm the cancellation; check again shortly.");
        }
        catch (StudioException)
        {
            await RevertCancelAsync(row);
            throw;
        }
    }

    public async Task CancelAppointmentBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName, false);
        var key = KeyOf(user.UserName!);
        var row = await FindOwnedAsync(StudioBooking.KindAppointment, bookingId, key, ct);
        if (row.State == StudioBooking.Cancelled) return;
        try { await BeginCancelAsync(row, ct); }
        catch (AlreadyCancelled) { return; }

        try
        {
            await _gw.WriteAsync("UpdateAppointment", (token, c) => _gw.WriteClient.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, cancellationToken: c));
            await FinishCancelAsync(row);
        }
        catch (UnknownOutcomeException)
        {
            bool? gone = null;
            try
            {
                var found = await ReadClientAppointmentsAsync(row.MindbodyClientId, DateTime.UtcNow.Date.AddDays(-2), DateTime.UtcNow.Date.AddYears(2),
                    new[] { checked((int)bookingId) }, ct);
                var appt = found.FirstOrDefault(a => a.Id == bookingId);
                gone = appt is null || IsCancelled(appt.Status);
            }
            catch (StudioException) { }

            if (gone == true) { await FinishCancelAsync(row); return; }
            if (gone == false)
            {
                await RevertCancelAsync(row);
                throw StudioException.Dependency("studio_unavailable", "The cancellation did not go through; please try again.");
            }
            throw StudioException.Conflict("outcome_unconfirmed", "The studio did not confirm the cancellation; check again shortly.");
        }
        catch (StudioException)
        {
            await RevertCancelAsync(row);
            throw;
        }
    }

    /// <summary>The booking, only when it was made for this shopper; anything else is "not found".</summary>
    private async Task<StudioBooking> FindOwnedAsync(string kind, long bookingId, string ownerKey, CancellationToken ct)
    {
        var row = await _db.StudioBookings.Where(b => b.Kind == kind && b.BookingId == bookingId)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
        if (row is null || row.OwnerUserKey != ownerKey)
            throw StudioException.NotFound("booking_not_found", "There is no such booking of yours.");
        return row;
    }

    /// <summary>Booked to Cancelling, only from Booked: the second of two simultaneous cancels is refused by the store.</summary>
    private async Task BeginCancelAsync(StudioBooking row, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            if (row.State == StudioBooking.Cancelled) throw new AlreadyCancelled();
            if (row.State == StudioBooking.Booked)
            {
                row.State = StudioBooking.Cancelling;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _db.Entry(row).ReloadAsync(ct);
                    continue;
                }
            }
            if (waited >= PollFor || UtcNow - row.ClaimedAtUtc > PendingLease)
                throw StudioException.Conflict("cancel_in_progress", "This booking is already being changed; try again shortly.");
            await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
            waited += TimeSpan.FromMilliseconds(400);
            await _db.Entry(row).ReloadAsync(ct);
        }
    }

    private sealed class AlreadyCancelled : Exception { }

    private async Task FinishCancelAsync(StudioBooking row)
    {
        row.State = StudioBooking.Cancelled;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RevertCancelAsync(StudioBooking row)
    {
        row.State = StudioBooking.Booked;
        await _db.SaveChangesAsync(CancellationToken.None);
    }
}
