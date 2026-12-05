using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Bookings and cancellations. Every write follows one order: claim (a row keyed by the deterministic claim key, so a
/// repeated request is refused by the store before it reaches Mindbody) -> Mindbody call -> record the result.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan UnknownLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(8);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly StudioQueryService _query;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, StudioGateway gateway, StudioQueryService query, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _query = query;
        _logger = logger;
    }

    // =====================================================================================================
    // claims
    // =====================================================================================================

    private static bool IsKeyRefusal(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    private async Task<bool> TryInsertAsync<T>(T row, CancellationToken ct) where T : class
    {
        _db.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsKeyRefusal(ex))
        {
            // the primary key refused the second claim of the same write
            _db.Entry(row).State = EntityState.Detached;
            _logger.LogInformation("Studio claim refused by the store: {Type}", typeof(T).Name);
            return false;
        }
    }

    private async Task ReleaseAsync<T>(T row, CancellationToken ct) where T : class
    {
        _db.Remove(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release a studio claim");
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    private async Task<StudioClaim?> LoadClaimAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
    }

    /// <summary>Waits for the claim holder to finish. Null = the claim was released; Pending/Unknown = needs reconciling.</summary>
    private async Task<StudioClaim?> WaitSettledAsync(string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + WaitForOther;
        while (true)
        {
            var row = await LoadClaimAsync(key, ct);
            if (row == null || row.State == StudioStates.Done) return row;
            var age = DateTime.UtcNow - (row.UpdatedUtc ?? row.StartedUtc);
            if (row.State == StudioStates.Unknown)
            {
                if (age < UnknownLease) throw new StudioException(503, "The earlier attempt is still being confirmed with the studio; try again shortly.");
                return row;
            }
            if (age > StaleAfter) return row;
            if (DateTime.UtcNow > until) throw new StudioException(503, "The same request is still being processed; try again shortly.");
            await Task.Delay(300, ct);
        }
    }

    /// <summary>Takes over a stale/unknown claim; false when another caller took it first (optimistic concurrency).</summary>
    private async Task<StudioClaim?> TakeOverAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (row == null || row.State == StudioStates.Done) return null;
        row.State = StudioStates.Pending;
        row.StartedUtc = DateTime.UtcNow;
        row.UpdatedUtc = null;
        try
        {
            await _db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return null;
        }
    }

    private async Task SaveRecordAsync(CancellationToken ct)
    {
        // The Mindbody write already happened: retry the save once before giving up (a later request reconciles it).
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException)
        {
            _logger.LogWarning(ex, "Recording a studio result failed; retrying once");
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static string Reference(string claimKey)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(claimKey)))[..32];

    private static string Norm(string username) => username.Trim().ToLowerInvariant();

    // =====================================================================================================
    // the studio client (created once per eShop identity)
    // =====================================================================================================

    private static string NewIdFor(string username)
        => "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Norm(username))))[..20].ToLowerInvariant();

    private sealed record ValidProfile(StudioClientProfile P, DateTime Dob, string ReferredBy, int LocationId);

    private async Task<ValidProfile> ValidateProfileAsync(string username, StudioClientProfile? p, CancellationToken ct)
    {
        if (p == null)
        {
            throw new StudioException(400, "Your first booking must include your client details: homeLocationId, firstName, lastName, addressLine1, city, state, postalCode, dateOfBirth, mobilePhone and referredBy.");
        }
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        Need("firstName", p.FirstName); Need("lastName", p.LastName); Need("addressLine1", p.AddressLine1);
        Need("city", p.City); Need("state", p.State); Need("postalCode", p.PostalCode);
        Need("dateOfBirth", p.DateOfBirth); Need("mobilePhone", p.MobilePhone); Need("referredBy", p.ReferredBy);
        if (missing.Count > 0) throw new StudioException(400, "Missing client details: " + string.Join(", ", missing) + ".");
        if (!username.Contains('@')) throw new StudioException(400, "Your account has no email address the studio can use.");

        var dob = StudioQueryService.ParseDate(p.DateOfBirth, "dateOfBirth")!.Value;
        if (dob > DateTime.UtcNow.Date || dob < new DateTime(1900, 1, 1)) throw new StudioException(400, "dateOfBirth is not a valid birth date.");
        var phone = new string(p.MobilePhone!.Where(char.IsDigit).ToArray());
        if (phone.Length < 7 || phone.Length > 15) throw new StudioException(400, "mobilePhone is not a valid phone number.");

        var locations = await _query.GetLocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == p.HomeLocationId);
        if (location == null) throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        var referrals = await _query.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null) throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        return new ValidProfile(p, dob, referral, p.HomeLocationId!.Value);
    }

    private async Task<Client?> FindClientByNewIdAsync(string newId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientIDs = [newId],
            RequestIncludeInactive = true,
        }, cancellationToken: c), ct);
        var found = response.Clients?.FirstOrDefault(c => c.Id == newId);
        return found == null ? null : new Client { Id = found.Id, UniqueId = found.UniqueId };
    }

    /// <summary>Returns the shopper's studio client, creating it on the first booking.</summary>
    public async Task<StudioClient> EnsureClientAsync(string username, StudioClientProfile? profile, bool allowCreate, TimeZoneInfo zone, CancellationToken ct)
    {
        var key = Norm(username);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == key, ct);
            if (row?.State == StudioStates.Done) return row;

            if (row == null)
            {
                if (!allowCreate)
                {
                    throw new StudioException(409, "That shopper is not a studio client yet; they must make their first booking themselves.");
                }
                var valid = await ValidateProfileAsync(username, profile, ct);
                var fresh = new StudioClient { Username = key, NewId = NewIdFor(username), State = StudioStates.Pending, StartedUtc = DateTime.UtcNow };
                if (!await TryInsertAsync(fresh, ct)) continue; // somebody else is creating it: look again
                return await CreateClientAsync(fresh, username, valid, zone, ct);
            }

            // Pending/Unknown: another request is creating it, or an earlier attempt's outcome is unsettled.
            var settled = await WaitClientAsync(key, ct);
            if (settled == null) continue;
            if (settled.State == StudioStates.Done) return settled;

            var found = await FindClientByNewIdAsync(settled.NewId, ct);
            if (found != null)
            {
                return await CompleteClientAsync(settled.Username, found, ct);
            }
            // never created: take it over and create it with this caller's details
            if (!allowCreate) throw new StudioException(409, "That shopper is not a studio client yet; they must make their first booking themselves.");
            var validTake = await ValidateProfileAsync(username, profile, ct);
            _db.ChangeTracker.Clear();
            var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == key, ct);
            if (tracked == null || tracked.State == StudioStates.Done) continue;
            tracked.State = StudioStates.Pending;
            tracked.StartedUtc = DateTime.UtcNow;
            tracked.UpdatedUtc = null;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { continue; }
            return await CreateClientAsync(tracked, username, validTake, zone, ct);
        }
        throw new StudioException(503, "Your studio account is being set up; try again shortly.");
    }

    private async Task<StudioClient?> WaitClientAsync(string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + WaitForOther;
        while (true)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == key, ct);
            if (row == null || row.State == StudioStates.Done) return row;
            var age = DateTime.UtcNow - (row.UpdatedUtc ?? row.StartedUtc);
            if (row.State == StudioStates.Unknown)
            {
                if (age < UnknownLease) throw new StudioException(503, "Your studio account is still being confirmed; try again shortly.");
                return row;
            }
            if (age > StaleAfter) return row;
            if (DateTime.UtcNow > until) throw new StudioException(503, "Your studio account is being set up; try again shortly.");
            await Task.Delay(300, ct);
        }
    }

    private async Task<StudioClient> CompleteClientAsync(string key, Client client, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstAsync(c => c.Username == key, CancellationToken.None);
        row.State = StudioStates.Done;
        row.MindbodyClientId = client.Id;
        row.MindbodyUniqueId = client.UniqueId;
        row.UpdatedUtc = DateTime.UtcNow;
        await SaveRecordAsync(ct);
        return row;
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient claim, string username, ValidProfile v, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            // already created under our own deterministic id (a previous run, or a save that failed)?
            var existing = await FindClientByNewIdAsync(claim.NewId, ct);
            if (existing != null) return await CompleteClientAsync(claim.Username, existing, ct);

            var p = v.P;
            var duplicates = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestFirstName = p.FirstName!.Trim(),
                RequestLastName = p.LastName!.Trim(),
                RequestEmail = username,
            }, cancellationToken: c), ct);
            if (duplicates.ClientDuplicates?.Count > 0)
            {
                throw new StudioException(409, "The studio already has a client with your name and email; please ask the front desk to link your account.");
            }

            var response = await _gateway.WriteAsync((token, c) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    NewId = claim.NewId,
                    FirstName = p.FirstName!.Trim(),
                    LastName = p.LastName!.Trim(),
                    Email = username.Trim(),
                    AddressLine1 = p.AddressLine1!.Trim(),
                    City = p.City!.Trim(),
                    State = p.State!.Trim(),
                    PostalCode = p.PostalCode!.Trim(),
                    // noon at the studio, so the calendar date survives the UTC conversion the SDK applies
                    BirthDate = StudioGateway.LocalToOffset(v.Dob.AddHours(12), zone),
                    MobilePhone = p.MobilePhone!.Trim(),
                    ReferredBy = v.ReferredBy,
                    HomeLocation = new Location { Id = v.LocationId },
                    SendScheduleEmails = false,
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                },
            }, requestOptions: StudioGateway.NoRetry, cancellationToken: c), ct);

            if (response.Client?.Id == null)
            {
                var reason = response.Errors?.FirstOrDefault()?.Message ?? "The studio could not create your client record.";
                throw new StudioException(422, reason);
            }
            return await CompleteClientAsync(claim.Username, response.Client, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            return await SettleClientAsync(claim, ct);
        }
        catch (StudioException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
        {
            await ReleaseClientClaimAsync(claim.Username);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode >= 500)
        {
            // the studio may have created it before failing: look before releasing
            using var rc = StudioGateway.StartReconcile();
            try
            {
                var found = await FindClientByNewIdAsync(claim.NewId, rc.Token);
                if (found != null) return await CompleteClientAsync(claim.Username, found, rc.Token);
                await ReleaseClientClaimAsync(claim.Username);
            }
            catch (StudioException) { await MarkClientUnknownAsync(claim.Username); }
            throw;
        }
    }

    private async Task<StudioClient> SettleClientAsync(StudioClient claim, CancellationToken ct)
    {
        using var rc = StudioGateway.StartReconcile();
        try
        {
            var found = await FindClientByNewIdAsync(claim.NewId, rc.Token);
            if (found != null) return await CompleteClientAsync(claim.Username, found, rc.Token);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning("Studio client outcome could not be re-read");
        }
        await MarkClientUnknownAsync(claim.Username);
        throw new StudioException(503, "We could not confirm your studio account yet; please try again in a moment.");
    }

    private async Task ReleaseClientClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == key, CancellationToken.None);
        if (row != null && row.State != StudioStates.Done) await ReleaseAsync(row, CancellationToken.None);
    }

    private async Task MarkClientUnknownAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == key, CancellationToken.None);
        if (row == null || row.State == StudioStates.Done) return;
        row.State = StudioStates.Unknown;
        row.UpdatedUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
    }

    // =====================================================================================================
    // class bookings
    // =====================================================================================================

    public async Task<(StudioBookingResponse Body, bool Created)> BookClassAsync(string username, ClassBookingRequest request, Guid correlationId, CancellationToken requestAborted)
    {
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        // a repeated request finds the booking already made: answer it before any legality check (the class may be full now)
        var done = await ReplayIfDoneAsync(ClassKey(username, request.ClassId), ct);
        if (done != null) return (done, false);
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var cls = await _query.GetClassAsync(request.ClassId, shopperView: true, zone, ct);
        var client = await EnsureClientAsync(username, request.Profile, allowCreate: true, zone, ct);
        return await BookClassCoreAsync(username, client, cls, zone, correlationId, ct);
    }

    public async Task<(StudioBookingResponse Body, bool Created)> AdminBookClassAsync(AdminClassBookingRequest request, Guid correlationId, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' (the eShop username) is required.");
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var done = await ReplayIfDoneAsync(ClassKey(request.Shopper, request.ClassId), ct);
        if (done != null) return (done, false);
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var cls = await _query.GetClassAsync(request.ClassId, shopperView: false, zone, ct);
        var client = await EnsureClientAsync(request.Shopper, null, allowCreate: false, zone, ct);
        return await BookClassCoreAsync(request.Shopper, client, cls, zone, correlationId, ct);
    }

    private static string ClassKey(string username, int classId) => $"{StudioClaimKinds.ClassBooking}:{Norm(username)}:{classId}";

    private async Task<(StudioBookingResponse, bool)> BookClassCoreAsync(string username, StudioClient client, MindbodyPublicApi.Models.Class cls,
        TimeZoneInfo zone, Guid correlationId, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var key = ClassKey(username, classId);
        var start = StudioGateway.FromSiteWallClock(cls.StartDateTime!.Value, zone);
        var response = new StudioBookingResponse(correlationId)
        {
            Kind = StudioClaimKinds.ClassBooking,
            ClassId = classId,
            Name = cls.ClassDescription?.Name,
            StartTime = StudioGateway.Iso(start),
            EndTime = StudioGateway.Iso(StudioGateway.FromSiteWallClock(cls.EndDateTime!.Value, zone)),
            LocationId = cls.Location?.Id,
            TrainerId = cls.Staff?.Id,
        };

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var claim = new StudioClaim
            {
                ClaimKey = key, Kind = StudioClaimKinds.ClassBooking, Username = Norm(username), State = StudioStates.Pending,
                StartedUtc = DateTime.UtcNow, MindbodyClientId = client.MindbodyClientId, ClassId = classId, StartUtc = start.UtcDateTime,
            };
            if (await TryInsertAsync(claim, ct))
            {
                await PerformClassBookingAsync(claim, response, ct);
                return (response, true);
            }

            var existing = await WaitSettledAsync(key, ct);
            if (existing == null) continue;
            if (existing.State == StudioStates.Done) return (Replay(existing, response), false);

            // stale or unknown: did the earlier attempt reach the studio?
            var visit = await FindClassVisitAsync(client.MindbodyClientId!, classId, start, ct);
            if (visit?.Id != null)
            {
                var tracked = await TakeOverAsync(key, ct);
                if (tracked == null) continue;
                response.BookingId = visit.Id.Value;
                Complete(tracked, response);
                await SaveRecordAsync(ct);
                return (response, false);
            }
            var taken = await TakeOverAsync(key, ct);
            if (taken == null) continue;
            await PerformClassBookingAsync(taken, response, ct);
            return (response, true);
        }
        throw new StudioException(503, "The same booking is being processed; try again shortly.");
    }

    private async Task<StudioBookingResponse?> ReplayIfDoneAsync(string key, CancellationToken ct)
    {
        var row = await LoadClaimAsync(key, ct);
        return row is { State: StudioStates.Done, ResponseJson: not null } ? Replay(row, null!) : null;
    }

    private void Complete(StudioClaim claim, StudioBookingResponse response)
    {
        claim.State = StudioStates.Done;
        claim.BookingId = response.BookingId;
        claim.UpdatedUtc = DateTime.UtcNow;
        claim.ResponseJson = JsonSerializer.Serialize(response);
    }

    private static StudioBookingResponse Replay(StudioClaim claim, StudioBookingResponse fallback)
    {
        var stored = claim.ResponseJson == null ? null : JsonSerializer.Deserialize<StudioBookingResponse>(claim.ResponseJson);
        return stored ?? fallback;
    }

    private async Task PerformClassBookingAsync(StudioClaim claim, StudioBookingResponse response, CancellationToken ct)
    {
        var classId = claim.ClassId!.Value;
        try
        {
            var result = await _gateway.WriteAsync((token, c) => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = claim.MindbodyClientId!, ClassId = classId },
            }, requestOptions: StudioGateway.NoRetry, cancellationToken: c), ct);

            if (result.Visit?.Id == null)
            {
                // reply without a booking id: find the booking instead of guessing
                throw new StudioUnknownOutcomeException("The studio's reply carried no booking id.");
            }
            response.BookingId = result.Visit.Id.Value;
            Complete(claim, response);
            _db.Update(claim);
            await SaveRecordAsync(ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            await SettleClassBookingAsync(claim, response, ct);
        }
        catch (StudioException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
        {
            await ReleaseAsync(claim, CancellationToken.None); // the studio refused: the shopper may try again
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode >= 500)
        {
            // a studio 5xx may still have booked: look before letting go
            await SettleClassBookingAsync(claim, response, ct, releaseIfAbsent: true, ex);
        }
    }

    private async Task SettleClassBookingAsync(StudioClaim claim, StudioBookingResponse response, CancellationToken ct,
        bool releaseIfAbsent = false, StudioException? original = null)
    {
        using var rc = StudioGateway.StartReconcile();
        Visit? visit = null;
        var reread = false;
        try
        {
            visit = await FindClassVisitAsync(claim.MindbodyClientId!, claim.ClassId!.Value, new DateTimeOffset(DateTime.SpecifyKind(claim.StartUtc!.Value, DateTimeKind.Utc)), rc.Token);
            reread = true;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning("Class booking outcome could not be re-read");
        }

        if (visit?.Id != null)
        {
            response.BookingId = visit.Id.Value;
            Complete(claim, response);
            _db.Update(claim);
            await SaveRecordAsync(CancellationToken.None);
            return;
        }
        if (reread && releaseIfAbsent)
        {
            await ReleaseAsync(claim, CancellationToken.None);
            throw original!;
        }
        claim.State = StudioStates.Unknown;
        claim.UpdatedUtc = DateTime.UtcNow;
        _db.Update(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
        throw new StudioException(503, "We could not confirm the booking with the studio yet; please try again in a moment.");
    }

    private async Task<Visit?> FindClassVisitAsync(string mindbodyClientId, int classId, DateTimeOffset start, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var day = TimeZoneInfo.ConvertTime(start, zone).Date;
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientId = mindbodyClientId,
            RequestStartDate = StudioGateway.LocalToOffset(day, zone),
            RequestEndDate = StudioGateway.LocalToOffset(day.AddDays(1).AddSeconds(-1), zone),
            RequestLimit = 200,
        }, cancellationToken: c), ct);
        return response.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true &&
            !(v.AppointmentStatus != null && (v.AppointmentStatus.Is("Cancelled") || v.AppointmentStatus.Is("LateCancelled"))));
    }

    // =====================================================================================================
    // appointment bookings
    // =====================================================================================================

    public async Task<(StudioBookingResponse Body, bool Created)> BookAppointmentAsync(string username, AppointmentBookingRequest request, Guid correlationId, CancellationToken requestAborted)
    {
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var zone = await _gateway.GetSiteZoneAsync(ct);

        if (string.IsNullOrWhiteSpace(request.StartTime) || !HasOffset.IsMatch(request.StartTime.Trim()) ||
            !DateTimeOffset.TryParse(request.StartTime.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with a UTC offset.");
        }
        instant = instant.ToUniversalTime();
        var localStart = TimeZoneInfo.ConvertTime(instant, zone);

        var key = $"{StudioClaimKinds.AppointmentBooking}:{Norm(username)}:{request.SessionTypeId}:{request.StaffId}:{request.LocationId}:{instant:yyyyMMddHHmm}";
        var done = await ReplayIfDoneAsync(key, ct);
        if (done != null) return (done, false);

        // legality: the session type, location, start increment and bookable (trainer, location, start) all come from the studio
        var type = await _query.RequireAppointmentTypeAsync(request.SessionTypeId, ct);
        var minutes = StudioQueryService.LengthMinutes(type);
        var locations = await _query.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != request.LocationId)) throw new StudioException(404, "That is not one of the studio's locations.");

        var increments = await _query.GetStartIncrementsAsync(request.SessionTypeId, ct);
        var onIncrement = increments.Any(t => StudioQueryService.TryParseTimeOfDay(t, out var tod) && tod == localStart.TimeOfDay);
        if (!onIncrement) throw new StudioException(422, "That is not a time a session of this type can start.");

        var availabilities = await _query.GetAvailabilitiesAsync(request.SessionTypeId, request.LocationId, request.StaffId, localStart.Date, zone, ct);
        var wall = localStart.DateTime;
        // availability times arrive with the studio's offset, so they are real instants: compare instants
        var offered = availabilities.Any(a =>
            a.Staff?.Id == request.StaffId && a.Location?.Id == request.LocationId && (a.SessionType?.Id ?? request.SessionTypeId) == request.SessionTypeId &&
            a.ShowPublic != false && a.StartDateTime != null &&
            instant >= a.StartDateTime.Value &&
            instant <= (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-minutes) ?? a.StartDateTime).Value);
        if (!offered) throw new StudioException(409, "That trainer is not available at that time and location.");

        var client = await EnsureClientAsync(username, request.Profile, allowCreate: true, zone, ct);

        var reference = Reference(key);
        var response = new StudioBookingResponse(correlationId)
        {
            Kind = StudioClaimKinds.AppointmentBooking,
            Name = type.Name,
            StartTime = StudioGateway.Iso(StudioGateway.LocalToOffset(wall, zone)),
            EndTime = StudioGateway.Iso(StudioGateway.LocalToOffset(wall.AddMinutes(minutes), zone)),
            LocationId = request.LocationId,
            TrainerId = request.StaffId,
            SessionTypeId = request.SessionTypeId,
        };

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var claim = new StudioClaim
            {
                ClaimKey = key, Kind = StudioClaimKinds.AppointmentBooking, Username = Norm(username), State = StudioStates.Pending,
                StartedUtc = DateTime.UtcNow, MindbodyClientId = client.MindbodyClientId, Reference = reference, StartUtc = instant.UtcDateTime,
            };
            if (await TryInsertAsync(claim, ct))
            {
                await PerformAppointmentAsync(claim, request, instant, response, zone, ct);
                return (response, true);
            }

            var existing = await WaitSettledAsync(key, ct);
            if (existing == null) continue;
            if (existing.State == StudioStates.Done) return (Replay(existing, response), false);

            var found = await FindAppointmentAsync(client.MindbodyClientId!, request.StaffId, reference, instant, zone, ct);
            var taken = await TakeOverAsync(key, ct);
            if (taken == null) continue;
            if (found?.Id != null)
            {
                response.BookingId = found.Id.Value;
                Complete(taken, response);
                await SaveRecordAsync(ct);
                return (response, false);
            }
            await PerformAppointmentAsync(taken, request, instant, response, zone, ct);
            return (response, true);
        }
        throw new StudioException(503, "The same booking is being processed; try again shortly.");
    }

    private async Task PerformAppointmentAsync(StudioClaim claim, AppointmentBookingRequest request, DateTimeOffset instant,
        StudioBookingResponse response, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var result = await _gateway.WriteAsync((token, c) => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = claim.MindbodyClientId!,
                    LocationId = request.LocationId,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = request.StaffId,
                    StartDateTime = instant,
                    PartnerExternalId = claim.Reference,
                    ApplyPayment = false,
                },
            }, requestOptions: StudioGateway.NoRetry, cancellationToken: c), ct);

            if (result.Appointment?.Id == null) throw new StudioUnknownOutcomeException("The studio's reply carried no appointment id.");
            response.BookingId = result.Appointment.Id.Value;
            Complete(claim, response);
            _db.Update(claim);
            await SaveRecordAsync(ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            await SettleAppointmentAsync(claim, request.StaffId, instant, response, zone, releaseIfAbsent: false, null);
        }
        catch (StudioException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
        {
            await ReleaseAsync(claim, CancellationToken.None);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode >= 500)
        {
            await SettleAppointmentAsync(claim, request.StaffId, instant, response, zone, releaseIfAbsent: true, ex);
        }
    }

    private async Task SettleAppointmentAsync(StudioClaim claim, long staffId, DateTimeOffset instant, StudioBookingResponse response,
        TimeZoneInfo zone, bool releaseIfAbsent, StudioException? original)
    {
        using var rc = StudioGateway.StartReconcile();
        Appointment? found = null;
        var reread = false;
        try
        {
            found = await FindAppointmentAsync(claim.MindbodyClientId!, staffId, claim.Reference!, instant, zone, rc.Token);
            reread = true;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            _logger.LogWarning("Appointment outcome could not be re-read");
        }
        if (found?.Id != null)
        {
            response.BookingId = found.Id.Value;
            Complete(claim, response);
            _db.Update(claim);
            await SaveRecordAsync(CancellationToken.None);
            return;
        }
        if (reread && releaseIfAbsent)
        {
            await ReleaseAsync(claim, CancellationToken.None);
            throw original!;
        }
        claim.State = StudioStates.Unknown;
        claim.UpdatedUtc = DateTime.UtcNow;
        _db.Update(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
        throw new StudioException(503, "We could not confirm the booking with the studio yet; please try again in a moment.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string mindbodyClientId, long staffId, string reference, DateTimeOffset instant,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTime(instant, zone).Date;
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientId = mindbodyClientId,
            RequestStaffIds = [staffId],
            RequestStartDate = StudioGateway.LocalToOffset(day, zone),
            RequestEndDate = StudioGateway.LocalToOffset(day.AddDays(1).AddSeconds(-1), zone),
            RequestLimit = 200,
        }, cancellationToken: c), ct);
        return response.Appointments?.FirstOrDefault(a => a.PartnerExternalId == reference &&
            !(a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"))));
    }

    // =====================================================================================================
    // cancellations
    // =====================================================================================================

    public Task<StudioCancelResponse> CancelClassBookingAsync(string username, long bookingId, Guid correlationId, CancellationToken requestAborted)
        => CancelAsync(StudioClaimKinds.ClassBooking, StudioClaimKinds.ClassCancel, username, bookingId, correlationId, requestAborted);

    public Task<StudioCancelResponse> CancelAppointmentBookingAsync(string username, long bookingId, Guid correlationId, CancellationToken requestAborted)
        => CancelAsync(StudioClaimKinds.AppointmentBooking, StudioClaimKinds.AppointmentCancel, username, bookingId, correlationId, requestAborted);

    private async Task<StudioCancelResponse> CancelAsync(string bookingKind, string cancelKind, string username, long bookingId, Guid correlationId, CancellationToken requestAborted)
    {
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var owner = Norm(username);
        var cancelKey = $"{cancelKind}:{bookingId}";
        var ok = new StudioCancelResponse(correlationId) { BookingId = bookingId };
        var notFound = new StudioException(404, "No such booking.");

        for (var attempt = 0; attempt < 4; attempt++)
        {
            _db.ChangeTracker.Clear();
            var booking = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c =>
                c.Kind == bookingKind && c.BookingId == bookingId && c.Username == owner && c.State == StudioStates.Done, ct);
            if (booking == null)
            {
                // an earlier cancel of the caller's own booking is answered with success again
                var prior = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == cancelKey && c.Username == owner, ct);
                if (prior?.State == StudioStates.Done) return ok;
                if (prior == null) throw notFound; // unknown id and someone else's booking look the same
            }

            var zone = await _gateway.GetSiteZoneAsync(ct);
            var claim = new StudioClaim
            {
                ClaimKey = cancelKey, Kind = cancelKind, Username = owner, State = StudioStates.Pending, StartedUtc = DateTime.UtcNow,
                BookingId = bookingId, MindbodyClientId = booking?.MindbodyClientId, ClassId = booking?.ClassId, StartUtc = booking?.StartUtc,
                Reference = booking?.ClaimKey is { } k ? Reference(k) : null,
            };
            if (booking != null && await TryInsertAsync(claim, ct))
            {
                await PerformCancelAsync(claim, booking, bookingKind, zone, ct);
                return ok;
            }

            var existing = await WaitSettledAsync(cancelKey, ct);
            if (existing == null) continue;
            if (existing.Username != owner) throw notFound;
            if (existing.State == StudioStates.Done) return ok;

            // stale/unknown cancel: did it reach the studio?
            var cancelled = await IsCancelledAsync(bookingKind, existing, zone, ct);
            var taken = await TakeOverAsync(cancelKey, ct);
            if (taken == null) continue;
            if (cancelled)
            {
                await FinishCancelAsync(taken, bookingKind, ct);
                return ok;
            }
            if (booking == null) throw notFound;
            await PerformCancelAsync(taken, booking, bookingKind, zone, ct);
            return ok;
        }
        throw new StudioException(503, "The same cancellation is being processed; try again shortly.");
    }

    private async Task PerformCancelAsync(StudioClaim claim, StudioClaim booking, string bookingKind, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            if (bookingKind == StudioClaimKinds.ClassBooking)
            {
                await _gateway.WriteAsync((token, c) => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.MindbodyClientId,
                        VisitId = checked((int)booking.BookingId!.Value),
                    },
                }, requestOptions: StudioGateway.NoRetry, cancellationToken: c), ct);
            }
            else
            {
                await _gateway.WriteAsync((token, c) => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = booking.BookingId!.Value, Execute = "cancel" },
                }, requestOptions: StudioGateway.NoRetry, cancellationToken: c), ct);
            }
            await FinishCancelAsync(claim, bookingKind, ct);
        }
        catch (StudioUnknownOutcomeException)
        {
            await SettleCancelAsync(claim, bookingKind, zone, releaseIfStillBooked: false, null, ct);
        }
        catch (StudioException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
        {
            await ReleaseAsync(claim, CancellationToken.None);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode >= 500)
        {
            await SettleCancelAsync(claim, bookingKind, zone, releaseIfStillBooked: true, ex, ct);
        }
    }

    private async Task SettleCancelAsync(StudioClaim claim, string bookingKind, TimeZoneInfo zone, bool releaseIfStillBooked, StudioException? original, CancellationToken ct)
    {
        using var rc = StudioGateway.StartReconcile();
        bool? cancelled = null;
        try { cancelled = await IsCancelledAsync(bookingKind, claim, zone, rc.Token); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { _logger.LogWarning("Cancellation outcome could not be re-read"); }

        if (cancelled == true)
        {
            await FinishCancelAsync(claim, bookingKind, CancellationToken.None);
            return;
        }
        if (cancelled == false && releaseIfStillBooked)
        {
            await ReleaseAsync(claim, CancellationToken.None);
            throw original!;
        }
        claim.State = StudioStates.Unknown;
        claim.UpdatedUtc = DateTime.UtcNow;
        _db.Update(claim);
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
        throw new StudioException(503, "We could not confirm the cancellation with the studio yet; please try again in a moment.");
    }

    private async Task<bool> IsCancelledAsync(string bookingKind, StudioClaim cancelClaim, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(cancelClaim.StartUtc ?? DateTime.UtcNow, DateTimeKind.Utc));
        var day = TimeZoneInfo.ConvertTime(start, zone).Date;
        if (bookingKind == StudioClaimKinds.ClassBooking)
        {
            var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = cancelClaim.MindbodyClientId,
                RequestStartDate = StudioGateway.LocalToOffset(day, zone),
                RequestEndDate = StudioGateway.LocalToOffset(day.AddDays(1).AddSeconds(-1), zone),
                RequestLimit = 200,
            }, cancellationToken: c), ct);
            var visit = response.Visits?.FirstOrDefault(v => v.Id == cancelClaim.BookingId);
            return visit == null || visit.LateCancelled == true ||
                   (visit.AppointmentStatus != null && (visit.AppointmentStatus.Is("Cancelled") || visit.AppointmentStatus.Is("LateCancelled")));
        }
        var appts = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestAppointmentIds = [checked((int)cancelClaim.BookingId!.Value)],
            RequestClientId = cancelClaim.MindbodyClientId,
            RequestStartDate = StudioGateway.LocalToOffset(day, zone),
            RequestEndDate = StudioGateway.LocalToOffset(day.AddDays(1).AddSeconds(-1), zone),
            RequestLimit = 10,
        }, cancellationToken: c), ct);
        var appt = appts.Appointments?.FirstOrDefault(a => a.Id == cancelClaim.BookingId);
        return appt == null || (appt.Status != null && (appt.Status.Is("Cancelled") || appt.Status.Is("LateCancelled")));
    }

    /// <summary>Marks the cancel claim done and frees the booking claim so the shopper can book again.</summary>
    private async Task FinishCancelAsync(StudioClaim cancelClaim, string bookingKind, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.ClaimKey == cancelClaim.ClaimKey, CancellationToken.None);
        if (claim != null)
        {
            claim.State = StudioStates.Done;
            claim.UpdatedUtc = DateTime.UtcNow;
        }
        var booking = await _db.StudioClaims.FirstOrDefaultAsync(c =>
            c.Kind == bookingKind && c.BookingId == cancelClaim.BookingId && c.Username == cancelClaim.Username, CancellationToken.None);
        if (booking != null) _db.StudioClaims.Remove(booking);
        await SaveRecordAsync(ct);
    }
}
