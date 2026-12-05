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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Write-side studio features. Every write follows: claim (a write to our own store, refused for a second caller)
/// → studio call → record the result.
/// </summary>
public class StudioBookings
{
    private static readonly TimeSpan WaitForOtherRequest = TimeSpan.FromSeconds(6);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly StudioCatalog _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookings> _logger;

    public StudioBookings(CatalogContext db, StudioGateway gateway, StudioCatalog catalog,
        UserManager<ApplicationUser> users, ILogger<StudioBookings> logger)
    {
        _db = db;
        _gateway = gateway;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    private string SiteId => _catalog.SiteId;

    public static string Key(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>Deterministic studio client id for an identity: the real idempotency key of AddClient.</summary>
    public static string NewClientId(string identityKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityKey));
        return "ESW" + Convert.ToHexString(hash)[..20];
    }

    private static bool IsDuplicateClaim(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    // =====================================================================================================
    // Studio client, created once per identity
    // =====================================================================================================

    /// <summary>Returns the studio client id for the caller, creating the studio client at the first booking.</summary>
    public async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, Guid correlationId, CancellationToken ct)
    {
        var key = Key(userName);
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
        if (row is { State: StudioClient.StateCreated, MindbodyClientId: not null })
            return row.MindbodyClientId;

        var owner = false;
        if (row is null)
        {
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email))
                throw new StudioException(422, "Your eShop account has no email address, which the studio needs.");
            var checkedDetails = await ValidateDetailsAsync(details, email, ct);

            var claim = new StudioClient
            {
                IdentityKey = key,
                HomeLocationId = checkedDetails.HomeLocationId!.Value,
                State = StudioClient.StateClaimed,
                CorrelationId = correlationId.ToString("N"),
                ClaimedUtc = DateTime.UtcNow,
            };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                owner = true;
            }
            catch (Exception ex) when (IsDuplicateClaim(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                _logger.LogInformation("Studio client for {Identity} is already being created; waiting ({Correlation})", key, correlationId);
            }

            if (owner)
                return await CreateAtStudioAsync(key, email, checkedDetails, ct);
        }

        // Another request owns (or owned) the creation: wait for it to finish.
        var deadline = DateTime.UtcNow + WaitForOtherRequest;
        while (DateTime.UtcNow < deadline)
        {
            row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
            if (row is { State: StudioClient.StateCreated, MindbodyClientId: not null })
                return row.MindbodyClientId;
            await Task.Delay(300, ct);
        }

        // Still not created: the other request died or its outcome is unknown. NewId makes AddClient safe to repeat:
        // the studio refuses a reused id and the refusal is settled by a re-read.
        if (details is null)
            throw new StudioException(409, "Your studio profile is still being set up; try again in a moment.");
        var email2 = (await _users.FindByNameAsync(userName))?.Email
            ?? throw new StudioException(422, "Your eShop account has no email address, which the studio needs.");
        var again = await ValidateDetailsAsync(details, email2, ct);
        return await CreateAtStudioAsync(key, email2, again, ct);
    }

    private async Task<StudioClientDetails> ValidateDetailsAsync(StudioClientDetails? d, string email, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d is null) d = new StudioClientDetails();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", d.HomeLocationId is > 0);
        Need("firstName", !string.IsNullOrWhiteSpace(d.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d.LastName));
        Need("addressLine1", !string.IsNullOrWhiteSpace(d.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("birthDate", d.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referralSource", !string.IsNullOrWhiteSpace(d.ReferralSource));
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details in 'client': " + string.Join(", ", missing) + ".");

        if (d.BirthDate!.Value >= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be in the past.");

        // Cross-operation invariants: the home location and referral source must be ones the studio offers.
        if (!await _catalog.LocationExistsAsync(d.HomeLocationId!.Value, ct))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        var referrals = await _gateway.CallAsync("GetClientReferralTypes", token => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct);
        if (referrals.ReferralTypes is null || !referrals.ReferralTypes.Contains(d.ReferralSource!, StringComparer.OrdinalIgnoreCase))
            throw new StudioException(400, "referralSource must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        // Anything else the studio requires of a new client that we do not collect is refused with its name.
        var required = await _gateway.CallAsync("GetRequiredClientFields", token => _gateway.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = token }, cancellationToken: ct), ct);
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !collected.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ", which this app does not collect.");
        return d;
    }

    private async Task<string> CreateAtStudioAsync(string key, string email, StudioClientDetails d, CancellationToken ct)
    {
        var newId = NewClientId(key);
        string? clientId = null;
        try
        {
            var r = await _gateway.CallAsync("AddClient", token => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    NewId = newId,
                    FirstName = d.FirstName!.Trim(),
                    LastName = d.LastName!.Trim(),
                    Email = email,
                    AddressLine1 = d.AddressLine1,
                    City = d.City,
                    State = d.State,
                    PostalCode = d.PostalCode,
                    BirthDate = new DateTimeOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone,
                    ReferredBy = d.ReferralSource,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, cancellationToken: ct), ct);
            clientId = r.Client?.Id;
            if (string.IsNullOrEmpty(clientId))
                clientId = await FindExistingClientAsync(newId, d, email, ct);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown || ex.ProviderStatus is >= 400 and < 500)
        {
            // Refusal remedy ("already exists") and unknown-outcome settle are the same move: re-read by the reference we sent.
            string? found = null;
            try { found = await FindExistingClientAsync(newId, d, email, ct); }
            catch (StudioProviderException) { /* the re-read failed too: the original failure stands */ }

            if (found is null)
            {
                if (!ex.OutcomeUnknown)
                    await ReleaseClientClaimAsync(key); // refused and nothing exists: let the shopper correct and retry
                throw;
            }
            clientId = found;
        }

        if (string.IsNullOrEmpty(clientId))
        {
            await ReleaseClientClaimAsync(key);
            throw new StudioException(422, "The studio did not create your client record.");
        }

        var row = await _db.StudioClients.FirstAsync(c => c.IdentityKey == key, ct);
        row.MindbodyClientId = clientId;
        row.State = StudioClient.StateCreated;
        row.HomeLocationId = d.HomeLocationId!.Value;
        await _db.SaveChangesAsync(ct);
        return clientId;
    }

    private async Task ReleaseClientClaimAsync(string key)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.IdentityKey == key);
        if (row is { State: StudioClient.StateClaimed })
        {
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync();
        }
    }

    private async Task<string?> FindExistingClientAsync(string newId, StudioClientDetails d, string email, CancellationToken ct)
    {
        var byId = await _gateway.CallAsync("GetClients", token => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = token, RequestClientIDs = [newId],
        }, cancellationToken: ct), ct);
        var hit = byId.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase));
        if (hit?.Id is not null) return hit.Id;

        var dup = await _gateway.CallAsync("GetClientDuplicates", token => _gateway.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = SiteId, Authorization = token,
            RequestFirstName = d.FirstName!.Trim(), RequestLastName = d.LastName!.Trim(), RequestEmail = email,
        }, cancellationToken: ct), ct);
        return dup.ClientDuplicates?
            .FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    public async Task<string> RequireExistingClientAsync(string userName, CancellationToken ct)
    {
        var key = Key(userName);
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
        return row is { State: StudioClient.StateCreated, MindbodyClientId: not null }
            ? row.MindbodyClientId
            : throw new StudioException(404, "No studio booking was found for you.");
    }

    // =====================================================================================================
    // Claims
    // =====================================================================================================

    private async Task<(StudioBookingClaim Claim, bool Owner)> TryClaimAsync(string key, string kind, string target, Guid correlationId, CancellationToken ct)
    {
        var claim = new StudioBookingClaim
        {
            IdentityKey = key, Kind = kind, Target = target,
            State = StudioBookingClaim.StateClaimed, CorrelationId = correlationId.ToString("N"), ClaimedUtc = DateTime.UtcNow,
        };
        _db.StudioBookingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (IsDuplicateClaim(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.IdentityKey == key && c.Kind == kind && c.Target == target, ct);
            return existing is null ? throw new StudioException(409, "This booking is being processed; try again.", ex) : (existing, false);
        }
    }

    /// <summary>Waits for the claim's owner to finish. Returns the claim as it then stands.</summary>
    private async Task<StudioBookingClaim> WaitForOwnerAsync(StudioBookingClaim claim, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + WaitForOtherRequest;
        var current = claim;
        while (current.State != StudioBookingClaim.StateBooked && DateTime.UtcNow < deadline)
        {
            await Task.Delay(300, ct);
            var fresh = await _db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.IdentityKey == claim.IdentityKey && c.Kind == claim.Kind && c.Target == claim.Target, ct);
            if (fresh is null) break; // released by a refused owner: we may take it over
            current = fresh;
        }
        return current;
    }

    private async Task RecordBookedAsync(string key, string kind, string target, long bookingId, Guid correlationId, CancellationToken ct)
    {
        var row = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.IdentityKey == key && c.Kind == kind && c.Target == target, ct);
        if (row is null)
        {
            _db.StudioBookingClaims.Add(new StudioBookingClaim
            {
                IdentityKey = key, Kind = kind, Target = target, MindbodyBookingId = bookingId,
                State = StudioBookingClaim.StateBooked, CorrelationId = correlationId.ToString("N"), ClaimedUtc = DateTime.UtcNow,
            });
        }
        else
        {
            row.MindbodyBookingId = bookingId;
            row.State = StudioBookingClaim.StateBooked;
        }
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaimAsync(string key, string kind, string target)
    {
        var row = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.IdentityKey == key && c.Kind == kind && c.Target == target);
        if (row is not null)
        {
            _db.StudioBookingClaims.Remove(row);
            await _db.SaveChangesAsync();
        }
    }


    /// <summary>Frees the booking's claim (so the shopper may book again) and leaves a tombstone so a repeated cancel is a success.</summary>
    private async Task MarkCancelledAsync(string key, string kind, long bookingId, CancellationToken ct)
    {
        var claims = await _db.StudioBookingClaims.Where(c => c.IdentityKey == key && c.Kind == kind && c.MindbodyBookingId == bookingId).ToListAsync(ct);
        _db.StudioBookingClaims.RemoveRange(claims);
        _db.StudioBookingClaims.Add(new StudioBookingClaim
        {
            IdentityKey = key,
            Kind = kind == StudioBookingClaim.KindClass ? StudioBookingClaim.KindCancelledClass : StudioBookingClaim.KindCancelledAppointment,
            Target = bookingId.ToString(CultureInfo.InvariantCulture),
            MindbodyBookingId = bookingId, State = StudioBookingClaim.StateBooked, CorrelationId = Guid.NewGuid().ToString("N"), ClaimedUtc = DateTime.UtcNow,
        });
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsDuplicateClaim(ex)) { _db.ChangeTracker.Clear(); /* a concurrent cancel already recorded it */ }
    }

    private Task<bool> WasCancelledAsync(string key, string kind, long bookingId, CancellationToken ct)
    {
        var tomb = kind == StudioBookingClaim.KindClass ? StudioBookingClaim.KindCancelledClass : StudioBookingClaim.KindCancelledAppointment;
        var target = bookingId.ToString(CultureInfo.InvariantCulture);
        return _db.StudioBookingClaims.AnyAsync(c => c.IdentityKey == key && c.Kind == tomb && c.Target == target, ct);
    }

    // =====================================================================================================
    // Classes
    // =====================================================================================================

    public async Task<StudioBookingResponse> BookClassAsync(string userName, BookClassRequest request, CancellationToken ct)
    {
        var cls = await _catalog.FindClassAsync(request.ClassId, shopper: true, ct)
            ?? throw new StudioException(404, "No such class.");
        if (!StudioCatalog.Attendable(cls))
            throw new StudioException(409, "That class is not open for booking (cancelled, full or outside the booking window).");
        var clientId = await EnsureClientAsync(userName, request.Client, request.CorrelationId(), ct);
        return await BookClassForClientAsync(Key(userName), clientId, cls, request.CorrelationId(), ct);
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw new StudioException(400, "'shopper' is required.");
        var key = Key(request.Shopper);
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
        if (row is not { State: StudioClient.StateCreated, MindbodyClientId: not null })
            throw new StudioException(409, "That shopper is not a studio client yet; they become one with their first booking.");
        var cls = await _catalog.FindClassAsync(request.ClassId, shopper: false, ct)
            ?? throw new StudioException(404, "No such class in the timetable.");
        return await BookClassForClientAsync(key, row.MindbodyClientId, cls, request.CorrelationId(), ct);
    }

    private async Task<StudioBookingResponse> BookClassForClientAsync(string key, string clientId, Class cls, Guid correlationId, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var target = classId.ToString(CultureInfo.InvariantCulture);
        var zone = await _catalog.Clock.GetZoneAsync(ct);

        var (claim, owner) = await TryClaimAsync(key, StudioBookingClaim.KindClass, target, correlationId, ct);
        if (!owner)
        {
            claim = await WaitForOwnerAsync(claim, ct);
            if (claim is { State: StudioBookingClaim.StateBooked, MindbodyBookingId: not null })
                return ClassResponse(cls, zone, clientId, claim.MindbodyBookingId.Value);

            // The earlier request never finished: settle from the studio's own records, otherwise take the booking over.
            var visit = await FindVisitAsync(clientId, cls, zone, ct);
            if (visit?.Id is not null)
            {
                await RecordBookedAsync(key, StudioBookingClaim.KindClass, target, visit.Id.Value, correlationId, ct);
                return ClassResponse(cls, zone, clientId, visit.Id.Value);
            }
        }

        try
        {
            var r = await _gateway.CallAsync("AddClientToClass", token => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = SiteId, Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
            }, cancellationToken: ct), ct);
            var visitId = r.Visit?.Id ?? throw new StudioException(503, "The studio did not confirm the booking.");
            await RecordBookedAsync(key, StudioBookingClaim.KindClass, target, visitId, correlationId, ct);
            return ClassResponse(cls, zone, clientId, visitId);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed. Settle by looking for the visit before answering.
            Visit? visit = null;
            try { visit = await FindVisitAsync(clientId, cls, zone, ct); }
            catch (StudioException) { /* still unknown */ }
            if (visit?.Id is null) throw; // claim stays: the caller's retry settles it again
            await RecordBookedAsync(key, StudioBookingClaim.KindClass, target, visit.Id.Value, correlationId, ct);
            return ClassResponse(cls, zone, clientId, visit.Id.Value);
        }
        catch (StudioProviderException ex) when (string.Equals(ex.Code, "ClientNotFound", StringComparison.OrdinalIgnoreCase))
        {
            await ReleaseClaimAsync(key, StudioBookingClaim.KindClass, target);
            throw await StaleClientAsync(key, clientId, ex, ct);
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(key, StudioBookingClaim.KindClass, target);
            throw;
        }
    }

    /// <summary>The studio no longer knows the stored client: forget the link so the next first-booking creates it again.</summary>
    private async Task<StudioException> StaleClientAsync(string key, string clientId, StudioProviderException original, CancellationToken ct)
    {
        try
        {
            var r = await _gateway.CallAsync("GetClients", token => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestClientIDs = [clientId],
            }, cancellationToken: ct), ct);
            if (r.Clients?.Any(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase)) == true)
                return original; // the client exists after all: the refusal stands
        }
        catch (StudioException) { return original; }

        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
        if (row is not null) { _db.StudioClients.Remove(row); await _db.SaveChangesAsync(ct); }
        return new StudioException(409, "Your studio profile no longer exists; book again with your details to set it up again.");
    }

    private StudioBookingResponse ClassResponse(Class cls, TimeZoneInfo zone, string clientId, long bookingId)
    {
        var s = SiteClock.FromWall(zone, SiteClock.Wall(cls.StartDateTime!.Value))!.Value;
        var e = SiteClock.FromWall(zone, SiteClock.Wall(cls.EndDateTime!.Value)) ?? s;
        return new StudioBookingResponse(Guid.NewGuid())
        {
            BookingId = bookingId, Kind = "class", ClassId = cls.Id, StartTime = SiteClock.Iso(s), EndTime = SiteClock.Iso(e), StudioClientId = clientId,
        };
    }

    private static bool Live(Visit v) =>
        v.LateCancelled != true && v.AppointmentStatus?.Value is not ("Cancelled" or "LateCancelled");

    private async Task<Visit?> FindVisitAsync(string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(SiteClock.Wall(cls.StartDateTime!.Value));
        var visits = await ListVisitsAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == cls.Id && Live(v));
    }

    private async Task<List<Visit>> ListVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (items, truncated, _) = await StudioCatalog.ReadAllAsync<Visit>(async offset =>
        {
            var r = await _gateway.CallAsync("GetClientVisits", token => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = Utc(from), RequestEndDate = Utc(to), RequestLimit = StudioCatalog.PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        if (truncated) throw new StudioException(503, "Your bookings could not be fully read; try again.");
        return items;
    }

    private static DateTimeOffset Utc(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public async Task CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var key = Key(userName);
        var clientId = await RequireExistingClientAsync(userName, ct);
        var zone = await _catalog.Clock.GetZoneAsync(ct);
        var today = _catalog.Clock.Today(zone);
        var visits = await ListVisitsAsync(clientId, today.AddYears(-1), today.AddYears(2), ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);

        if (visit is null || !Live(visit))
        {
            // Not there (or already cancelled): a repeat of our own cancel is a success, anything else is not theirs.
            if (await WasCancelledAsync(key, StudioBookingClaim.KindClass, bookingId, ct)) return;
            var own = await _db.StudioBookingClaims.AnyAsync(c =>
                c.IdentityKey == key && c.Kind == StudioBookingClaim.KindClass && c.MindbodyBookingId == bookingId, ct);
            if (!own && visit is null) throw new StudioException(404, "No such booking.");
            await MarkCancelledAsync(key, StudioBookingClaim.KindClass, bookingId, ct);
            return;
        }

        try
        {
            await _gateway.CallAsync("RemoveClientFromClass", token => _gateway.Client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    SiteId = SiteId, Authorization = token,
                    Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = visit.ClassId!.Value, VisitId = (int?)visit.Id },
                }, cancellationToken: ct), ct);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            var after = await ListVisitsAsync(clientId, today.AddYears(-1), today.AddYears(2), ct);
            if (after.Any(v => v.Id == bookingId && Live(v))) throw; // still booked: we cannot tell the caller it is cancelled
        }

        await MarkCancelledAsync(key, StudioBookingClaim.KindClass, bookingId, ct);
    }

    // =====================================================================================================
    // Appointments
    // =====================================================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, BookAppointmentRequest request, CancellationToken ct)
    {
        var type = await _catalog.FindSessionTypeAsync(request.SessionTypeId, ct)
            ?? throw new StudioException(404, "Unknown session type.");
        if (type.Type?.Value != "Appointment")
            throw new StudioException(422, "That session type is not a one-to-one session.");
        var length = StudioCatalog.LengthMinutes(type);
        if (!await _catalog.LocationExistsAsync(request.LocationId, ct))
            throw new StudioException(400, "locationId is not one of the studio's locations.");

        var zone = await _catalog.Clock.GetZoneAsync(ct);
        var start = SiteClock.ToZone(zone, request.StartTime);
        if (start <= _catalog.Clock.UtcNow)
            throw new StudioException(422, "That start time is in the past.");
        var grid = await _catalog.GetGridAsync(request.SessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(start.DateTime)))
            throw new StudioException(422, "That is not a time this session can start.");
        var staffId = await _catalog.PickTrainerAsync(request.SessionTypeId, request.LocationId, request.StaffId, start.DateTime, ct)
            ?? throw new StudioException(409, "No trainer is available at that time.");

        var clientId = await EnsureClientAsync(userName, request.Client, request.CorrelationId(), ct);
        var key = Key(userName);
        var target = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
        var corr = request.CorrelationId();

        var (claim, owner) = await TryClaimAsync(key, StudioBookingClaim.KindAppointment, target, corr, ct);
        if (!owner)
        {
            claim = await WaitForOwnerAsync(claim, ct);
            if (claim is { State: StudioBookingClaim.StateBooked, MindbodyBookingId: not null })
                return AppointmentResponse(zone, clientId, claim.MindbodyBookingId.Value, request.SessionTypeId, start, start.AddMinutes(length));
            var found = await FindAppointmentAsync(clientId, request, start, claim.CorrelationId, ct);
            if (found?.Id is not null)
            {
                await RecordBookedAsync(key, StudioBookingClaim.KindAppointment, target, found.Id.Value, corr, ct);
                return AppointmentResponse(zone, clientId, found.Id.Value, request.SessionTypeId, start, start.AddMinutes(length));
            }
        }

        try
        {
            var r = await _gateway.CallAsync("AddAppointment", token => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = SiteId, Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId, LocationId = request.LocationId, SessionTypeId = request.SessionTypeId, StaffId = staffId,
                    // The studio reads the digits of the time as its own local wall clock and ignores the offset
                    // (verified against the sandbox), so the wall clock goes out with a zero offset.
                    StartDateTime = new DateTimeOffset(start.DateTime, TimeSpan.Zero), PartnerExternalId = claim.CorrelationId,
                },
            }, cancellationToken: ct), ct);
            var id = r.Appointment?.Id ?? throw new StudioException(503, "The studio did not confirm the booking.");
            await RecordBookedAsync(key, StudioBookingClaim.KindAppointment, target, id, corr, ct);
            return AppointmentResponse(zone, clientId, id, request.SessionTypeId, start, start.AddMinutes(length));
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            Appointment? found = null;
            try { found = await FindAppointmentAsync(clientId, request, start, claim.CorrelationId, ct); }
            catch (StudioException) { /* still unknown */ }
            if (found?.Id is null) throw;
            await RecordBookedAsync(key, StudioBookingClaim.KindAppointment, target, found.Id.Value, corr, ct);
            return AppointmentResponse(zone, clientId, found.Id.Value, request.SessionTypeId, start, start.AddMinutes(length));
        }
        catch (StudioProviderException ex) when (string.Equals(ex.Code, "ClientNotFound", StringComparison.OrdinalIgnoreCase))
        {
            await ReleaseClaimAsync(key, StudioBookingClaim.KindAppointment, target);
            throw await StaleClientAsync(key, clientId, ex, ct);
        }
        catch (StudioException)
        {
            await ReleaseClaimAsync(key, StudioBookingClaim.KindAppointment, target);
            throw;
        }
    }

    private StudioBookingResponse AppointmentResponse(TimeZoneInfo zone, string clientId, long id, int sessionTypeId, DateTimeOffset start, DateTimeOffset end) => new(Guid.NewGuid())
    {
        BookingId = id, Kind = "appointment", SessionTypeId = sessionTypeId,
        StartTime = SiteClock.Iso(start), EndTime = SiteClock.Iso(TimeZoneInfo.ConvertTime(end, zone)), StudioClientId = clientId,
    };

    private async Task<Appointment?> FindAppointmentAsync(string clientId, BookAppointmentRequest request, DateTimeOffset start, string correlationRef, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var list = await ListAppointmentsAsync(clientId, day.AddDays(-1), day.AddDays(1), null, ct);
        return list.FirstOrDefault(a => a.PartnerExternalId == correlationRef && Active(a))
            ?? list.FirstOrDefault(a => a.SessionTypeId == request.SessionTypeId && a.StartDateTime is not null
                && a.StartDateTime.Value.DateTime == start.DateTime && Active(a));
    }

    private static bool Active(Appointment a) => a.Status?.Value is not ("Cancelled" or "LateCancelled");

    private async Task<List<Appointment>> ListAppointmentsAsync(string clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var (items, truncated, _) = await StudioCatalog.ReadAllAsync<Appointment>(async offset =>
        {
            var r = await _gateway.CallAsync("GetStaffAppointments", token => _gateway.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId, Authorization = token, RequestClientId = clientId, RequestAppointmentIds = ids,
                    RequestStartDate = Utc(from), RequestEndDate = Utc(to), RequestLimit = StudioCatalog.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        if (truncated) throw new StudioException(503, "Your bookings could not be fully read; try again.");
        return items;
    }

    public async Task CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var key = Key(userName);
        var clientId = await RequireExistingClientAsync(userName, ct);
        if (bookingId is < 1 or > int.MaxValue) throw new StudioException(404, "No such booking.");
        var zone = await _catalog.Clock.GetZoneAsync(ct);
        var today = _catalog.Clock.Today(zone);
        IReadOnlyList<int> ids = [(int)bookingId];

        var found = (await ListAppointmentsAsync(clientId, today.AddYears(-1), today.AddYears(2), ids, ct))
            .FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
        if (found is null || !Active(found))
        {
            if (await WasCancelledAsync(key, StudioBookingClaim.KindAppointment, bookingId, ct)) return;
            var own = await _db.StudioBookingClaims.AnyAsync(c =>
                c.IdentityKey == key && c.Kind == StudioBookingClaim.KindAppointment && c.MindbodyBookingId == bookingId, ct);
            if (!own && found is null) throw new StudioException(404, "No such booking.");
            await MarkCancelledAsync(key, StudioBookingClaim.KindAppointment, bookingId, ct);
            return;
        }

        try
        {
            await _gateway.CallAsync("UpdateAppointment", token => _gateway.Client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    SiteId = SiteId, Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: ct), ct);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            var after = (await ListAppointmentsAsync(clientId, today.AddYears(-1), today.AddYears(2), ids, ct))
                .FirstOrDefault(a => a.Id == bookingId);
            if (after is not null && Active(after)) throw;
        }

        await MarkCancelledAsync(key, StudioBookingClaim.KindAppointment, bookingId, ct);
    }
}
