using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; given with the shopper's first booking.</summary>
public class NewClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public record StudioBookingResult(string Kind, long BookingId, DateTimeOffset StartTime, DateTimeOffset EndTime,
    string? Name, int? LocationId, string Status);

public record StudioCancelResult(string Kind, long BookingId, string Status);

/// <summary>
/// Studio clients, bookings and cancellations. Every write follows the same order: claim (a row whose primary key the
/// store refuses to insert twice), the one SDK call, then the result recorded on the claim. A second request for the
/// same thing waits for the first and answers with its result.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(8);

    private readonly StudioGateway _gw;
    private readonly StudioCatalogService _catalog;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(StudioGateway gw, StudioCatalogService catalog, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger)
    {
        _gw = gw;
        _catalog = catalog;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // =====================================================================================================
    // Shoppers
    // =====================================================================================================

    private async Task<ApplicationUser> ResolveShopperAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw new StudioException(401, "The signed-in user no longer exists.");
        return user;
    }

    // ---------------------------------------------------------------- 3a. book a class

    public async Task<StudioBookingResult> BookClassAsync(string userName, int classId, NewClientDetails? details, CancellationToken ct)
    {
        var user = await ResolveShopperAsync(userName);
        var clientId = await EnsureClientAsync(user, details, ct);
        return await BookClassForClientAsync(user.Id, clientId, classId, adminBooking: false, ct);
    }

    // ---------------------------------------------------------------- 6. book for a shopper (front desk)

    public async Task<StudioBookingResult> AdminBookClassAsync(string shopper, int classId, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (user is null) throw new StudioException(404, $"There is no shopper '{shopper}'.");
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
        if (client is null || client.Status != StudioStatus.Ready || client.MindbodyClientId is null)
            throw new StudioException(422, "The shopper has no studio profile yet; they must make a first booking themselves (it carries the details the studio asks of every new client).");
        return await BookClassForClientAsync(user.Id, client.MindbodyClientId, classId, adminBooking: true, ct);
    }

    private async Task<StudioBookingResult> BookClassForClientAsync(string userId, string clientId, int classId, bool adminBooking, CancellationToken ct)
    {
        var site = await _gw.GetTimeZoneAsync(ct);
        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, site);
        var today = SiteTime.Today(site);

        // The class must be one the studio offers: re-read it by id, never trust the caller's copy.
        // A shopper may only book what the listing shows; the front desk may place a shopper in any class in the timetable.
        var from = adminBooking ? today.AddDays(-366) : today.AddDays(-1);
        var to = today.AddDays(366);
        var (classes, _) = await _catalog.ReadClassesAsync(from, to, [classId], hideCanceled: !adminBooking, schedulingWindow: !adminBooking, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId && c.StartDateTime is not null);
        if (cls is null) throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
        var start = SiteTime.FromWire(cls.StartDateTime!.Value, site);
        var end = SiteTime.FromWire(cls.EndDateTime ?? cls.StartDateTime.Value.AddHours(1), site);
        if (!adminBooking)
        {
            if (cls.IsCanceled == true || cls.Active == false) throw new StudioException(409, "That class is cancelled.");
            if (end <= nowSite) throw new StudioException(409, "That class has already taken place.");
            if (cls.IsAvailable == false) throw new StudioException(409, "That class cannot be booked.");
            if (cls.MaxCapacity is int max && cls.TotalBooked is int booked && booked >= max) throw new StudioException(409, "That class is full.");
        }

        var key = $"class:{userId}:{classId}";
        var claim = await ClaimBookingAsync(key, "class", userId, clientId, classId, start, ct);
        if (!claim.Owner) return Result(claim.Row);

        var row = claim.Row;
        try
        {
            var resp = await _gw.RunAsync(token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId }
            }, StudioGateway.WriteOptions, ct), ct);

            var visit = resp.Visit;
            if (visit?.Id is null) throw new StudioException(502, "The studio did not confirm the booking.");
            if (visit.WaitlistEntryId is not null)
                throw new StudioException(409, "That class is full.");

            var result = new StudioBookingResult("class", visit.Id.Value, start, end, cls.ClassDescription?.Name, cls.Location?.Id, "Booked");
            await CompleteBookingAsync(row, visit.Id.Value, result, CancellationToken.None);
            return result;
        }
        catch (Exception ex)
        {
            return await SettleBookingFailureAsync(row, ex, () => ReconcileClassBookingAsync(row, site, start, end, cls.ClassDescription?.Name, cls.Location?.Id));
        }
    }

    // ---------------------------------------------------------------- 3b. book an appointment

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, int sessionTypeId, int locationId,
        DateTimeOffset startTime, long? staffId, NewClientDetails? details, CancellationToken ct)
    {
        var user = await ResolveShopperAsync(userName);

        // Input the studio defines the legal set for: checked before anything is written.
        var type = (await _gw.GetSessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null || type.Type?.Value != "Appointment")
            throw new StudioException(404, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
        if ((await _gw.GetLocationsAsync(ct)).All(l => l.Id != locationId))
            throw new StudioException(404, $"The studio has no location {locationId}.");

        var site = await _gw.GetTimeZoneAsync(ct);
        var start = TimeZoneInfo.ConvertTime(startTime, site);
        if (start <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, site))
            throw new StudioException(400, "The session must start in the future.");
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength!.Value : 60;

        var clientId = await EnsureClientAsync(user, details, ct);

        // A start time is bookable only if it falls inside an availability (an active increment is not availability).
        var chosenStaff = await FindBookableStaffAsync(sessionTypeId, locationId, start, staffId, site, ct)
            ?? throw new StudioException(409, "No trainer is free at that time.");

        var key = $"appt:{user.Id}:{locationId}:{sessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
        var claim = await ClaimBookingAsync(key, "appt", user.Id, clientId, null, start, ct);
        if (!claim.Owner) return Result(claim.Row);

        var row = claim.Row;
        var reference = PartnerReference(key);
        var end = start.AddMinutes(minutes);
        try
        {
            var resp = await _gw.RunAsync(token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = chosenStaff,
                    StartDateTime = start,
                    Duration = minutes,
                    ApplyPayment = false,
                    PartnerExternalId = reference
                }
            }, StudioGateway.WriteOptions, ct), ct);

            var appt = resp.Appointment;
            if (appt?.Id is null) throw new StudioException(502, "The studio did not confirm the booking.");
            var result = new StudioBookingResult("appointment", appt.Id.Value, start, end, type.Name, locationId, "Booked");
            await CompleteBookingAsync(row, appt.Id.Value, result, CancellationToken.None);
            return result;
        }
        catch (Exception ex)
        {
            return await SettleBookingFailureAsync(row, ex, () => ReconcileAppointmentBookingAsync(row, reference, site, start, end, type.Name, locationId));
        }
    }

    private async Task<long?> FindBookableStaffAsync(int sessionTypeId, int locationId, DateTimeOffset start, long? staffId, TimeZoneInfo site, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            var r = await _gw.RunAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestStartDate = SiteTime.DateFilter(day, site),
                RequestEndDate = SiteTime.DateFilter(day, site),
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            foreach (var a in r.Availabilities ?? [])
            {
                if (a.StartDateTime is null || a.Staff?.Id is null) continue;
                var from = SiteTime.FromWire(a.StartDateTime.Value, site);
                var until = SiteTime.FromWire(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, site);
                if (start >= from && start <= until && (staffId is null || a.Staff.Id == staffId)) return a.Staff.Id;
            }
            var total = r.PaginationResponse?.TotalResults;
            var got = r.Availabilities?.Count ?? 0;
            if (got == 0 || (total is not null ? offset + StudioGateway.PageSize >= total : got < StudioGateway.PageSize)) return null;
        }
        // Could not read all of it: do not book on partial data.
        throw new StudioException(503, "Could not confirm availability right now, please try again.");
    }

    private static string PartnerReference(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "eshop-" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    // ---------------------------------------------------------------- 4. cancel

    public Task<StudioCancelResult> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync("class", userName, bookingId, async (booking, clientId, site) =>
        {
            await _gw.RunAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = booking.ClassId!.Value,
                    ClientId = clientId,
                    VisitId = checked((int)bookingId)
                }
            }, StudioGateway.WriteOptions, ct), ct);
        }, async (booking, clientId, site) =>
        {
            var visits = await ReadVisitsAsync(clientId, booking.StartTime!.Value, CancellationToken.None);
            var v = visits.FirstOrDefault(x => x.Id == bookingId);
            return v is null || v.LateCancelled == true;
        }, ct);

    public Task<StudioCancelResult> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync("appt", userName, bookingId, async (booking, clientId, site) =>
        {
            await _gw.RunAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" }
            }, StudioGateway.WriteOptions, ct), ct);
        }, async (booking, clientId, site) =>
        {
            var appt = await FindAppointmentAsync(clientId, booking.StartTime!.Value, a => a.Id == bookingId, CancellationToken.None);
            // The studio's appointment list leaves cancelled appointments out; one still listed as booked is not cancelled.
            return appt is null || appt.Status?.Value is "Cancelled" or "LateCancelled";
        }, ct);

    private async Task<StudioCancelResult> CancelAsync(string kind, string userName, long bookingId,
        Func<StudioBooking, string, TimeZoneInfo, Task> providerCancel,
        Func<StudioBooking, string, TimeZoneInfo, Task<bool>> isCancelledAtProvider, CancellationToken ct)
    {
        var user = await ResolveShopperAsync(userName);
        var apiKind = kind == "appt" ? "appointment" : "class";
        var cancelKey = $"{kind}:{bookingId}";

        var booking = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.Kind == kind && b.ProviderBookingId == bookingId && b.UserId == user.Id && b.Status == StudioStatus.Booked, ct);
        if (booking is null)
        {
            // Already cancelled by an earlier (or racing) identical request: the same success.
            var done = await _db.StudioCancels.AsNoTracking().FirstOrDefaultAsync(c => c.CancelKey == cancelKey && c.UserId == user.Id && c.Status == StudioStatus.Done, ct);
            if (done is not null) return new StudioCancelResult(apiKind, bookingId, "Cancelled");
            throw new StudioException(404, "No such booking.");
        }
        var site = await _gw.GetTimeZoneAsync(ct);
        var clientId = booking.MindbodyClientId!;

        // claim -> SDK call -> record
        while (true)
        {
            var existing = await _db.StudioCancels.AsNoTracking().FirstOrDefaultAsync(c => c.CancelKey == cancelKey, ct);
            if (existing is null)
            {
                try
                {
                    _db.StudioCancels.Add(new StudioCancel { CancelKey = cancelKey, UserId = user.Id, Status = StudioStatus.Pending });
                    await _db.SaveChangesAsync(ct);
                    break;
                }
                catch (Exception ex) when (IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); await WaitAsync(ct); continue; }
            }
            if (existing.Status == StudioStatus.Done) return new StudioCancelResult(apiKind, bookingId, "Cancelled");
            if (existing.Status == StudioStatus.Unknown || DateTime.UtcNow - existing.CreatedUtc > StaleAfter)
            {
                // The first attempt never settled: settle it from the studio's own records.
                bool gone;
                try { gone = await isCancelledAtProvider(booking, clientId, site); }
                catch (Exception ex) { throw StudioErrors.Translate(ex, _logger); }
                if (gone) { await FinishCancelAsync(booking, cancelKey, CancellationToken.None); return new StudioCancelResult(apiKind, bookingId, "Cancelled"); }
                await DeleteAsync(_db.StudioCancels.Where(c => c.CancelKey == cancelKey));
                continue;
            }
            await WaitAsync(ct);
        }

        try
        {
            await providerCancel(booking, clientId, site);
            await FinishCancelAsync(booking, cancelKey, CancellationToken.None);
            return new StudioCancelResult(apiKind, bookingId, "Cancelled");
        }
        catch (Exception ex) when (StudioErrors.IsUnknownOutcome(ex) || (ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // The studio may have acted: settle it here, before answering.
            _logger.LogWarning(ex, "Cancel outcome unknown for {Key}; re-reading the studio", cancelKey);
            await UpdateAsync(_db.StudioCancels.Where(c => c.CancelKey == cancelKey), e => e.Status = StudioStatus.Unknown);
            try
            {
                using var settle = new CancellationTokenSource(SettleBudget);
                if (await isCancelledAtProvider(booking, clientId, site))
                {
                    await FinishCancelAsync(booking, cancelKey, CancellationToken.None);
                    return new StudioCancelResult(apiKind, bookingId, "Cancelled");
                }
                await DeleteAsync(_db.StudioCancels.Where(c => c.CancelKey == cancelKey));
                throw new StudioException(504, "The studio did not confirm the cancellation; the booking is still in place.", ex);
            }
            catch (StudioException) { throw; }
            catch (Exception) { throw new StudioException(409, "The cancellation is still being confirmed with the studio; ask again shortly."); }
        }
        catch (Exception ex)
        {
            await DeleteAsync(_db.StudioCancels.Where(c => c.CancelKey == cancelKey));
            throw StudioErrors.Translate(ex, _logger);
        }
    }

    private async Task FinishCancelAsync(StudioBooking booking, string cancelKey, CancellationToken ct)
    {
        await DeleteAsync(_db.StudioBookings.Where(b => b.ClaimKey == booking.ClaimKey)); // frees the slot to be booked again
        await UpdateAsync(_db.StudioCancels.Where(c => c.CancelKey == cancelKey), e => e.Status = StudioStatus.Done);
    }

    // =====================================================================================================
    // Find-or-create of the shopper's studio client
    // =====================================================================================================

    private async Task<string> EnsureClientAsync(ApplicationUser user, NewClientDetails? d, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
            if (row is { Status: StudioStatus.Ready, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row is null)
            {
                var (request, homeLocation) = await BuildNewClientAsync(user, d, ct);
                try
                {
                    _db.StudioClients.Add(new StudioClient
                    {
                        UserId = user.Id,
                        Status = StudioStatus.Pending,
                        HomeLocationId = homeLocation,
                        Email = request.Email!,
                        FirstName = request.FirstName,
                        LastName = request.LastName
                    });
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); await WaitAsync(ct); continue; }
                return await CreateClientAsync(user, request, ct);
            }

            if (row.Status == StudioStatus.Unknown || DateTime.UtcNow - row.CreatedUtc > StaleAfter)
            {
                // The creating request never settled: look the client up before anyone creates it again.
                var found = await FindClientByEmailAsync(row.Email, row.FirstName, row.LastName, ct);
                if (found is not null) { await MarkClientReadyAsync(user.Id, found, CancellationToken.None); return found; }
                await DeleteAsync(_db.StudioClients.Where(c => c.UserId == user.Id && c.Status != StudioStatus.Ready));
                continue;
            }
            await WaitAsync(ct);
        }
    }

    private async Task<(AddClientRequest Request, int HomeLocation)> BuildNewClientAsync(ApplicationUser user, NewClientDetails? d, CancellationToken ct)
    {
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(400, "Your account has no email address, which the studio needs to create your profile.");
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking must include the details the studio asks of every new client; missing: " + string.Join(", ", missing) + ".");
        if (d!.BirthDate!.Value >= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be in the past.");

        // The studio defines the legal set for these.
        var site = await _gw.GetTimeZoneAsync(ct);
        var locations = await _gw.GetLocationsAsync(ct);
        var loc = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (loc is null) throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");
        var referrals = await _gw.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referrals.Count > 0 && referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var local = email.Split('@')[0];
        return (new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = SiteTime.DateFilter(d.BirthDate.Value, site),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral ?? d.ReferredBy!.Trim(),
            HomeLocation = new Location { Id = loc.Id }
        }, d.HomeLocationId!.Value);
    }

    private async Task<string> CreateClientAsync(ApplicationUser user, AddClientRequest request, CancellationToken ct)
    {
        try
        {
            var resp = await _gw.RunAsync(token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = request
            }, StudioGateway.WriteOptions, ct), ct);
            var id = resp.Client?.Id;
            if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "The studio did not return the new client.");
            await MarkClientReadyAsync(user.Id, id, CancellationToken.None);
            return id;
        }
        catch (Exception ex) when (ex is ApiException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError } && ex is not ResponseDeserializationException)
        {
            // The studio refused the create. If the reason is that the client already exists (another instance, the front
            // desk), what the caller asked for exists: read it back by the same reference and carry on.
            var existing = await FindClientByEmailAsync(request.Email!, request.FirstName, request.LastName, CancellationToken.None, requireNames: false);
            if (existing is not null && await _users.IsEmailConfirmedAsync(user))
            {
                await MarkClientReadyAsync(user.Id, existing, CancellationToken.None);
                return existing;
            }
            await DeleteAsync(_db.StudioClients.Where(c => c.UserId == user.Id && c.Status != StudioStatus.Ready));
            if (existing is not null)
                throw new StudioException(409, "A studio profile already exists for this email; confirm your email address to link it.", ex);
            throw StudioErrors.Translate(ex, _logger);
        }
        catch (Exception ex) when (StudioErrors.IsUnknownOutcome(ex) || (ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "AddClient outcome unknown; re-reading the studio");
            await UpdateAsync(_db.StudioClients.Where(c => c.UserId == user.Id && c.Status != StudioStatus.Ready), e => e.Status = StudioStatus.Unknown);
            try
            {
                using var settle = new CancellationTokenSource(SettleBudget);
                var found = await FindClientByEmailAsync(request.Email!, request.FirstName, request.LastName, settle.Token);
                if (found is not null) { await MarkClientReadyAsync(user.Id, found, CancellationToken.None); return found; }
                await DeleteAsync(_db.StudioClients.Where(c => c.UserId == user.Id && c.Status != StudioStatus.Ready));
            }
            catch (Exception) { throw new StudioException(409, "Your studio profile is still being created; try again shortly."); }
            throw new StudioException(504, "The studio did not confirm your profile; nothing was created, please try again.", ex);
        }
        catch (Exception ex)
        {
            await DeleteAsync(_db.StudioClients.Where(c => c.UserId == user.Id && c.Status != StudioStatus.Ready));
            throw StudioErrors.Translate(ex, _logger);
        }
    }

    private Task MarkClientReadyAsync(string userId, string clientId, CancellationToken ct) =>
        UpdateAsync(_db.StudioClients.Where(c => c.UserId == userId), e => { e.Status = StudioStatus.Ready; e.MindbodyClientId = clientId; });

    private async Task<string?> FindClientByEmailAsync(string email, string firstName, string lastName, CancellationToken ct, bool requireNames = true)
    {
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            GetClientsResponse r;
            try
            {
                r = await _gw.RunAsync(token => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSearchText = email,
                    RequestIncludeInactive = true,
                    RequestLimit = StudioGateway.PageSize,
                    RequestOffset = offset
                }, cancellationToken: ct), ct);
            }
            catch (Exception ex) { throw StudioErrors.Translate(ex, _logger); }
            var hit = (r.Clients ?? []).FirstOrDefault(c => !string.IsNullOrEmpty(c.Id)
                && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
                && (!requireNames || (string.Equals(c.FirstName, firstName, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(c.LastName, lastName, StringComparison.OrdinalIgnoreCase))));
            if (hit is not null) return hit.Id;
            var total = r.PaginationResponse?.TotalResults;
            var got = r.Clients?.Count ?? 0;
            if (got == 0 || (total is not null ? offset + StudioGateway.PageSize >= total : got < StudioGateway.PageSize)) return null;
        }
        return null;
    }

    // =====================================================================================================
    // Booking claims
    // =====================================================================================================

    private async Task<(StudioBooking Row, bool Owner)> ClaimBookingAsync(string key, string kind, string userId, string clientId,
        int? classId, DateTimeOffset start, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == key, ct);
            if (row is null)
            {
                var fresh = new StudioBooking
                {
                    ClaimKey = key, Kind = kind, UserId = userId, Status = StudioStatus.Pending,
                    MindbodyClientId = clientId, ClassId = classId, StartTime = start
                };
                try
                {
                    _db.StudioBookings.Add(fresh);
                    await _db.SaveChangesAsync(ct);
                    _db.Entry(fresh).State = EntityState.Detached;
                    return (fresh, true);
                }
                catch (Exception ex) when (IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); await WaitAsync(ct); continue; }
            }
            if (row.Status == StudioStatus.Booked) return (row, false);
            if (row.Status == StudioStatus.Unknown || DateTime.UtcNow - row.CreatedUtc > StaleAfter)
            {
                // The first request never settled: settle it from the studio's records, then decide again.
                var site = await _gw.GetTimeZoneAsync(ct);
                StudioBookingResult? found;
                try
                {
                    found = kind == "class"
                        ? await ReconcileClassBookingAsync(row, site, row.StartTime!.Value, row.StartTime.Value.AddHours(1), null, null)
                        : await ReconcileAppointmentBookingAsync(row, PartnerReference(key), site, row.StartTime!.Value, row.StartTime.Value.AddMinutes(60), null, null);
                }
                catch (Exception ex) { throw StudioErrors.Translate(ex, _logger); }
                if (found is null)
                    await DeleteAsync(_db.StudioBookings.Where(b => b.ClaimKey == key && b.Status != StudioStatus.Booked));
                continue;
            }
            await WaitAsync(ct);
        }
    }

    private static StudioBookingResult Result(StudioBooking row) =>
        JsonSerializer.Deserialize<StudioBookingResult>(row.ResultJson!)!;

    private async Task CompleteBookingAsync(StudioBooking row, long providerId, StudioBookingResult result, CancellationToken ct)
    {
        row.Status = StudioStatus.Booked;
        row.ProviderBookingId = providerId;
        row.ResultJson = JsonSerializer.Serialize(result);
        await UpdateAsync(_db.StudioBookings.Where(b => b.ClaimKey == row.ClaimKey),
            e => { e.Status = row.Status; e.ProviderBookingId = row.ProviderBookingId; e.ResultJson = row.ResultJson; });
    }

    /// <summary>The write failed. A refusal releases the claim; an unknown outcome is settled right here.</summary>
    private async Task<StudioBookingResult> SettleBookingFailureAsync(StudioBooking row, Exception ex, Func<Task<StudioBookingResult?>> reconcile)
    {
        if (StudioErrors.IsUnknownOutcome(ex) || (ex is OperationCanceledException))
        {
            _logger.LogWarning(ex, "Booking outcome unknown for {Key}; re-reading the studio", row.ClaimKey);
            await UpdateAsync(_db.StudioBookings.Where(b => b.ClaimKey == row.ClaimKey), e => e.Status = StudioStatus.Unknown);
            StudioBookingResult? found;
            try { found = await reconcile(); }
            catch (Exception) { throw new StudioException(409, "Your booking is still being confirmed with the studio; ask again shortly."); }
            if (found is not null) return found;
            await DeleteAsync(_db.StudioBookings.Where(b => b.ClaimKey == row.ClaimKey));
            throw new StudioException(504, "The studio did not confirm the booking; nothing was booked, please try again.", ex);
        }
        await DeleteAsync(_db.StudioBookings.Where(b => b.ClaimKey == row.ClaimKey));
        throw StudioErrors.Translate(ex, _logger);
    }

    private async Task<StudioBookingResult?> ReconcileClassBookingAsync(StudioBooking row, TimeZoneInfo site, DateTimeOffset start,
        DateTimeOffset end, string? name, int? locationId)
    {
        var visits = await ReadVisitsAsync(row.MindbodyClientId!, start, CancellationToken.None);
        var v = visits.FirstOrDefault(x => x.ClassId == row.ClassId && x.ClientId == row.MindbodyClientId && x.Id is not null && x.LateCancelled != true);
        if (v is null) return null;
        var result = new StudioBookingResult("class", v.Id!.Value, start, end, name, locationId, "Booked");
        await CompleteBookingAsync(row, v.Id.Value, result, CancellationToken.None);
        return result;
    }

    private async Task<StudioBookingResult?> ReconcileAppointmentBookingAsync(StudioBooking row, string reference, TimeZoneInfo site,
        DateTimeOffset start, DateTimeOffset end, string? name, int? locationId)
    {
        var a = await FindAppointmentAsync(row.MindbodyClientId!, start,
            x => x.PartnerExternalId == reference && x.Status?.Value is not ("Cancelled" or "LateCancelled"), CancellationToken.None);
        if (a?.Id is null) return null;
        var result = new StudioBookingResult("appointment", a.Id.Value, start, end, name, locationId ?? a.LocationId, "Booked");
        await CompleteBookingAsync(row, a.Id.Value, result, CancellationToken.None);
        return result;
    }

    private async Task<List<Visit>> ReadVisitsAsync(string clientId, DateTimeOffset around, CancellationToken ct)
    {
        var all = new List<Visit>();
        var site = await _gw.GetTimeZoneAsync(ct);
        var day = DateOnly.FromDateTime(around.DateTime);
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            using var settle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            settle.CancelAfter(SettleBudget);
            var r = await _gw.RunAsync(token => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.DateFilter(day.AddDays(-1), site),
                RequestEndDate = SiteTime.DateFilter(day.AddDays(1), site),
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset
            }, cancellationToken: settle.Token), settle.Token);
            all.AddRange(r.Visits ?? []);
            var total = r.PaginationResponse?.TotalResults;
            var got = r.Visits?.Count ?? 0;
            if (got == 0 || (total is not null ? offset + StudioGateway.PageSize >= total : got < StudioGateway.PageSize)) break;
        }
        return all;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateTimeOffset around, Func<Appointment, bool> match, CancellationToken ct)
    {
        var site = await _gw.GetTimeZoneAsync(ct);
        var day = DateOnly.FromDateTime(around.DateTime);
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            using var settle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            settle.CancelAfter(SettleBudget);
            var r = await _gw.RunAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteTime.DateFilter(day, site),
                RequestEndDate = SiteTime.DateFilter(day, site),
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset
            }, cancellationToken: settle.Token), settle.Token);
            var hit = (r.Appointments ?? []).FirstOrDefault(match);
            if (hit is not null) return hit;
            var total = r.PaginationResponse?.TotalResults;
            var got = r.Appointments?.Count ?? 0;
            if (got == 0 || (total is not null ? offset + StudioGateway.PageSize >= total : got < StudioGateway.PageSize)) break;
        }
        return null;
    }

    // =====================================================================================================

    // Updates and deletes load the rows and save them (portable across SQL Server and the in-memory store the tests use).
    // A row another request already removed is not an error here.
    private async Task UpdateAsync<T>(IQueryable<T> rows, Action<T> change) where T : class
    {
        try
        {
            foreach (var e in await rows.ToListAsync(CancellationToken.None)) change(e);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); }
        finally { _db.ChangeTracker.Clear(); }
    }

    private async Task DeleteAsync<T>(IQueryable<T> rows) where T : class
    {
        try
        {
            _db.RemoveRange(await rows.ToListAsync(CancellationToken.None));
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); }
        finally { _db.ChangeTracker.Clear(); }
    }

    /// <summary>The store refused a second claim for the same primary key.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    /// <summary>Waits for the request that holds a claim; when our own time is up the answer is "still in progress", not "failed".</summary>
    private static async Task WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(PollInterval, ct); }
        catch (OperationCanceledException)
        {
            throw new StudioException(409, "The same request is still in progress; ask again shortly.");
        }
    }
}
