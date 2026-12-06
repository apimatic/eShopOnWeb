using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyStatus = MindbodyPublicApi.Models.Enums.Status;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What a shopper tells the studio the first time they book.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public int? HomeLocationId { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioBookingDto(string Kind, long BookingId, int? ClassId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record StudioCancelDto(string Kind, long BookingId, bool Cancelled);

/// <summary>Booking and cancelling, with the application's own ledger standing between a shopper and Mindbody.</summary>
public class StudioBookingService
{
    private readonly MindbodyGateway _gateway;
    private readonly StudioCatalogService _catalog;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(MindbodyGateway gateway, StudioCatalogService catalog, SiteClock clock,
        CatalogContext db, ILogger<StudioBookingService> logger)
    {
        _gateway = gateway;
        _catalog = catalog;
        _clock = clock;
        _db = db;
        _logger = logger;
    }

    public static string NormalizeUser(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw StudioException.BadRequest("The token carries no user name.");
        return name.Trim().ToLowerInvariant();
    }

    // ================================================================= clients

    /// <summary>The shopper's Mindbody client id, created once from their eShop identity at the home location they chose.</summary>
    public async Task<string> EnsureClientAsync(string username, StudioClientDetails? details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);
            if (row is { State: StudioClient.Ready, MindbodyClientId: { } readyId }) return readyId;

            if (row is null)
            {
                // First booking: everything the studio asks of a new client is checked before anything is claimed.
                await ValidateDetailsAsync(username, details, ct);
                row = new StudioClient { Username = username, State = StudioClient.Creating, ClaimedAt = _gateway.Time.GetUtcNow() };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);   // the primary key refuses the second concurrent first booking
                }
                catch (DbUpdateException)
                {
                    await Task.Delay(300, ct);
                    continue;   // someone else claimed it: wait for their result
                }
                return await CreateClientAsync(row, details!, ct);
            }

            // Creating: another request is on it, unless it has outlived the budget.
            if (_gateway.Time.GetUtcNow() - row.ClaimedAt < MindbodyGateway.Budget)
            {
                await Task.Delay(500, ct);
                continue;
            }
            row.ClaimedAt = _gateway.Time.GetUtcNow();
            _db.StudioClients.Update(row);
            await _db.SaveChangesAsync(ct);
            return await CreateClientAsync(row, details, ct);
        }
        throw new MindbodyUnreachableException("Your studio profile is still being created; please try again.");
    }

    /// <summary>The client id already stored for a shopper, or null (used by the staff path, which never creates).</summary>
    public async Task<string?> FindStoredClientAsync(string username, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);
        return row is { State: StudioClient.Ready } ? row.MindbodyClientId : null;
    }

    private async Task ValidateDetailsAsync(string username, StudioClientDetails? d, CancellationToken ct)
    {
        try
        {
            _ = new MailAddress(username);
        }
        catch (FormatException)
        {
            throw StudioException.BadRequest("Your eShop user name is not an e-mail address, so the studio cannot create a client from it.");
        }
        var missing = new List<string>();
        if (d is null || string.IsNullOrWhiteSpace(d.FirstName)) missing.Add("firstName");
        if (d is null || string.IsNullOrWhiteSpace(d.LastName)) missing.Add("lastName");
        if (d is null || string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (d is null || string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (d is null || string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (d is null || string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d?.BirthDate is null) missing.Add("birthDate");
        if (d is null || string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (d is null || string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking with the studio; please also give: " + string.Join(", ", missing) + ".");
        if (d!.BirthDate > DateOnly.FromDateTime(_gateway.Time.GetUtcNow().UtcDateTime))
            throw StudioException.BadRequest("birthDate is in the future.");
        if (!await _catalog.LocationExistsAsync(d.HomeLocationId!.Value, ct))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not a studio location.");
        if (await _catalog.MatchReferralTypeAsync(d.ReferredBy!, ct) is null)
            throw StudioException.BadRequest($"referredBy '{d.ReferredBy}' is not one of the studio's referral types.");
    }

    private async Task<string> CreateClientAsync(StudioClient row, StudioClientDetails? d, CancellationToken ct)
    {
        string? id = null;
        // A request that crashed (or timed out) after the studio created the client left no id behind: look first.
        id = await FindClientByEmailAsync(row.Username, ct);
        if (id is null)
        {
            if (d is null || string.IsNullOrWhiteSpace(d.FirstName))
                throw StudioException.BadRequest("Your studio profile was not completed; please send your details with the booking again.");
            var referral = await _catalog.MatchReferralTypeAsync(d.ReferredBy ?? "", ct) ?? d.ReferredBy;
            try
            {
                var added = await _gateway.WriteAsync((token, options, c) => _gateway.Client.ClientApi.AddClient(
                    new AddClientOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = d.FirstName!.Trim(),
                            LastName = d.LastName!.Trim(),
                            Email = row.Username,
                            AddressLine1 = d.AddressLine1,
                            City = d.City,
                            State = d.State,
                            PostalCode = d.PostalCode,
                            BirthDate = d.BirthDate is null ? null : new DateTimeOffset(d.BirthDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = d.MobilePhone,
                            ReferredBy = referral,
                            HomeLocation = d.HomeLocationId is null ? null : new Location { Id = d.HomeLocationId },
                            ReactivateInactiveClient = true,
                            SendAccountEmails = false,
                            SendScheduleEmails = false,
                            SendPromotionalEmails = false,
                        },
                    }, options, c), ct);
                id = added.Client?.Id;
                // "PartialSuccess" or an empty body: the client may exist, so settle it by looking it up.
                id ??= await FindClientByEmailAsync(row.Username, ct);
            }
            catch (MindbodyRefusalException ex) when (ex.ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429)
            {
                // The client already exists (a duplicate, or made by another request just now): use it.
                id = await FindClientByEmailAsync(row.Username, ct);
                if (id is null)
                {
                    await ReleaseClientClaimAsync(row, ct);
                    throw;
                }
                _logger.LogInformation("Client already existed at the studio; reusing it.");
            }
            catch (MindbodyUnreachableException)
            {
                // The write may have landed: settle it by lookup; otherwise the claim stays for the next request to settle.
                id = await FindClientByEmailAsync(row.Username, ct);
                if (id is null) throw;
            }
        }
        if (string.IsNullOrWhiteSpace(id))
        {
            await ReleaseClientClaimAsync(row, ct);
            throw new StudioException(System.Net.HttpStatusCode.BadGateway, "The studio did not return a client id.");
        }
        row.State = StudioClient.Ready;
        row.MindbodyClientId = id;
        _db.ChangeTracker.Clear();
        _db.StudioClients.Update(row);
        await _db.SaveChangesAsync(ct);
        return id;
    }

    private async Task ReleaseClientClaimAsync(StudioClient row, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var offset = 0;
        var matches = new List<string>();
        for (var page = 0; page < 5; page++)
        {
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClientApi.GetClients(
                new GetClientsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestSearchText = email,
                    RequestIncludeInactive = true,
                    RequestLimit = 100,
                    RequestOffset = offset,
                }, options, c), ct);
            var clients = response.Clients ?? [];
            matches.AddRange(clients.Where(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && c.Id is not null).Select(c => c.Id!));
            offset += clients.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (clients.Count == 0 || (total is not null && offset >= total)) break;
        }
        matches = matches.Distinct().ToList();
        if (matches.Count > 1)
            throw StudioException.Conflict("The studio holds more than one client with your e-mail address; please ask the front desk to merge them.");
        return matches.FirstOrDefault();
    }

    // ================================================================= class bookings

    public async Task<StudioBookingDto> BookClassAsync(string username, BookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId is null) throw StudioException.BadRequest("'classId' is required.");
        var clientId = await EnsureClientAsync(username, request, ct);
        var cls = await _catalog.FindClassAsync(request.ClassId.Value, ct)
            ?? throw StudioException.NotFound($"The timetable has no class {request.ClassId}.");
        var zone = await _clock.GetZoneAsync(ct);
        var now = _gateway.Time.GetUtcNow();
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (cls.Active == false) throw StudioException.NotFound($"The timetable has no class {request.ClassId} open to shoppers.");
        return await BookClassCoreAsync(username, clientId, cls, zone, now, shopperRules: true, ct);
    }

    public async Task<StudioBookingDto> BookClassForShopperAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId is null) throw StudioException.BadRequest("'classId' is required.");
        var username = NormalizeUser(request.Shopper);
        var clientId = await FindStoredClientAsync(username, ct);
        if (clientId is null)
        {
            // Staff may register the shopper at the same time, by giving the first-booking details.
            if (string.IsNullOrWhiteSpace(request.FirstName))
                throw StudioException.NotFound($"'{username}' is not yet a studio client; send their first-booking details with the request to register them.");
            clientId = await EnsureClientAsync(username, request, ct);
        }
        var cls = await _catalog.FindClassAsync(request.ClassId.Value, ct)
            ?? throw StudioException.NotFound($"The timetable has no class {request.ClassId}.");
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        var zone = await _clock.GetZoneAsync(ct);
        return await BookClassCoreAsync(username, clientId, cls, zone, _gateway.Time.GetUtcNow(), shopperRules: false, ct);
    }

    private async Task<StudioBookingDto> BookClassCoreAsync(string username, string clientId, Class cls, TimeZoneInfo zone,
        DateTimeOffset now, bool shopperRules, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = SiteClock.FromWire(cls.StartDateTime!.Value, zone);
        var end = SiteClock.FromWire(cls.EndDateTime!.Value, zone);

        var (row, existing) = await ClaimBookingAsync(username, StudioBooking.ClassKind, classId.ToString(), clientId, classId, start, end,
            settleStale: r => SettleClassBookingAsync(r, ct), ct);
        if (existing) return ToDto(row);   // a repeated request: the same success again

        // Rules are checked after the claim lookup so a repeat of a booked class stays a success even once it is full or under way.
        try
        {
            if (shopperRules)
            {
                if (start <= now) throw StudioException.Conflict("That class has already started.");
                if (!StudioCatalogService.IsAttendable(cls)) throw StudioException.Conflict("That class is full or not open for booking.");
            }
            else if (end <= now)
            {
                throw StudioException.Conflict("That class is over.");
            }

            long visitId;
            try
            {
                // Already in this class (booked elsewhere, or by an earlier request whose record was lost)?
                // Answer with that visit rather than booking a second place.
                var held = await FindClassVisitAsync(clientId, classId, start, ct);
                visitId = held?.Id ?? await AddToClassAsync(clientId, classId, ct);
            }
            catch (MindbodyRefusalException ex) when (IsClientNotFound(ex))
            {
                // The stored client no longer resolves: re-read it (by id, then by e-mail), then send once more.
                clientId = await RepairClientIdAsync(username, clientId, ct);
                row.MindbodyClientId = clientId;
                visitId = await AddToClassAsync(clientId, classId, ct);
            }
            catch (MindbodyRefusalException ex) when (IsAlreadyBooked(ex))
            {
                // Already booked in this class: answer with the visit the studio holds.
                var visit = await FindClassVisitAsync(clientId, classId, start, ct);
                if (visit is null) throw;
                visitId = visit.Id!.Value;
            }
            catch (MindbodyUnreachableException)
            {
                // The write may have landed: settle it by reading the client's schedule.
                var visit = await FindClassVisitAsync(clientId, classId, start, ct);
                if (visit is null) throw;   // still unknown: the claim stays Pending and the retry settles it
                visitId = visit.Id!.Value;
            }

            row.State = StudioBooking.Completed;
            row.BookingId = visitId;
            await SaveBookingAsync(row, ct);
            return ToDto(row);
        }
        catch (Exception ex) when (ex is not MindbodyUnreachableException)
        {
            await ReleaseBookingAsync(row);   // the provider (or a rule) refused: free the claim
            throw;
        }
    }

    private async Task<long> AddToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var response = await _gateway.WriteAsync((token, options, c) => _gateway.Client.ClassApi.AddClientToClass(
            new AddClientToClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId,
                    BookAsDropIn = true,
                    SendEmail = false,
                },
            }, options, c), ct);
        var visit = response.Visit;
        if (visit?.WaitlistEntryId is not null)
            throw StudioException.Conflict("That class is full; waitlisting is not offered.");
        if (visit?.Id is null)
            throw new MindbodyUnreachableException("The studio's answer carried no booking id.");
        return visit.Id.Value;
    }

    private async Task<bool> SettleClassBookingAsync(StudioBooking row, CancellationToken ct)
    {
        if (row.ClassId is null || row.StartTime is null) return false;
        var visit = await FindClassVisitAsync(row.MindbodyClientId, row.ClassId.Value, row.StartTime.Value, ct);
        if (visit is null) return false;
        row.State = StudioBooking.Completed;
        row.BookingId = visit.Id;
        await SaveBookingAsync(row, ct);
        return true;
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var zone = await _clock.GetZoneAsync(ct);
        var offset = 0;
        for (var page = 0; page < 5; page++)
        {
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = StudioCatalogService.AsDate(day, zone),
                    RequestEndDate = StudioCatalogService.AsDate(day.AddDays(1), zone),
                    RequestLimit = 100,
                    RequestOffset = offset,
                }, options, c), ct);
            var visits = response.Visits ?? [];
            var match = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && v.WaitlistInfo is null
                && v.LateCancelled != true && !IsCancelledText(v.AppointmentStatus?.ToString()));
            if (match is not null) return match;
            offset += visits.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (visits.Count == 0 || (total is not null && offset >= total)) break;
        }
        return null;
    }

    private static bool IsCancelledText(string? status) =>
        status is not null && status.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    // ================================================================= appointment bookings

    public async Task<StudioBookingDto> BookAppointmentAsync(string username, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (request.StartTime is null) throw StudioException.BadRequest("'startTime' (ISO-8601 with offset) is required.");
        var clientId = await EnsureClientAsync(username, request, ct);

        var sessionTypeId = request.SessionTypeId.Value;
        var type = await _catalog.FindSessionTypeAsync(sessionTypeId, ct)
            ?? throw StudioException.NotFound($"The studio offers no session type {sessionTypeId} for online booking.");
        var zone = await _clock.GetZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone).DateTime;
        var start = SiteClock.FromLocal(wall, zone);
        var now = _gateway.Time.GetUtcNow();
        if (start <= now) throw StudioException.BadRequest("That start time has already passed.");

        var grid = await _catalog.GetStartGridAsync(sessionTypeId, ct);
        if (!grid.Contains(new TimeSpan(wall.Hour, wall.Minute, wall.Second)))
            throw StudioException.BadRequest("That is not a time a session of this type can start.");
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var end = SiteClock.FromLocal(wall + length, zone);

        var target = $"{sessionTypeId}@{start.UtcDateTime:yyyyMMddTHHmm}";
        var (row, existing) = await ClaimBookingAsync(username, StudioBooking.AppointmentKind, target, clientId, null, start, end,
            settleStale: r => SettleAppointmentBookingAsync(r, sessionTypeId, ct), ct);
        if (existing) return ToDto(row);

        try
        {
            var candidates = await FindAvailabilitiesAsync(sessionTypeId, wall, request.LocationId, request.StaffId, ct);
            if (candidates.Count == 0) throw StudioException.Conflict("No trainer is free for a session starting then.");
            var reference = Reference(username, target);

            long appointmentId = 0;
            try
            {
                // Already booked (elsewhere, or by an earlier request whose record was lost)? Answer with that appointment.
                var held = await FindAppointmentAsync(clientId, wall, sessionTypeId, reference, ct);
                if (held is not null)
                {
                    appointmentId = held.Id!.Value;
                }
                else
                {
                    // An availability block does not say whether the trainer is already taken at that minute:
                    // the studio refuses a taken trainer, so offer the slot to each free trainer in turn.
                    MindbodyRefusalException? lastRefusal = null;
                    foreach (var candidate in candidates.Take(10))
                    {
                        try
                        {
                            appointmentId = await AddAppointmentAsync(clientId, sessionTypeId, candidate.Location!.Id!.Value,
                                candidate.Staff!.Id!.Value, wall, start, reference, ct);
                            lastRefusal = null;
                            break;
                        }
                        catch (MindbodyRefusalException ex) when (IsClientNotFound(ex))
                        {
                            clientId = await RepairClientIdAsync(username, clientId, ct);
                            row.MindbodyClientId = clientId;
                            appointmentId = await AddAppointmentAsync(clientId, sessionTypeId, candidate.Location!.Id!.Value,
                                candidate.Staff!.Id!.Value, wall, start, reference, ct);
                            lastRefusal = null;
                            break;
                        }
                        catch (MindbodyRefusalException ex) when (ex.ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429)
                        {
                            // Refused, so nothing was booked: this client may already hold it, else try the next trainer.
                            var found = await FindAppointmentAsync(clientId, wall, sessionTypeId, reference, ct);
                            if (found is not null)
                            {
                                appointmentId = found.Id!.Value;
                                lastRefusal = null;
                                break;
                            }
                            lastRefusal = ex;
                        }
                    }
                    if (lastRefusal is not null)
                    {
                        if (request.StaffId is null && candidates.Count > 1)
                            throw StudioException.Conflict("No trainer is free for a session starting then.");
                        throw lastRefusal;
                    }
                }
            }
            catch (MindbodyUnreachableException)
            {
                var found = await FindAppointmentAsync(clientId, wall, sessionTypeId, reference, ct);
                if (found is null) throw;   // still unknown: the claim stays Pending and the retry settles it
                appointmentId = found.Id!.Value;
            }

            row.State = StudioBooking.Completed;
            row.BookingId = appointmentId;
            await SaveBookingAsync(row, ct);
            return ToDto(row);
        }
        catch (Exception ex) when (ex is not MindbodyUnreachableException)
        {
            await ReleaseBookingAsync(row);
            throw;
        }
    }

    /// <summary>Every trainer/location whose availability covers the start (a block does not say a trainer is not already booked).</summary>
    private async Task<IReadOnlyList<Availability>> FindAvailabilitiesAsync(int sessionTypeId, DateTime wall, int? locationId, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var zone = await _clock.GetZoneAsync(ct);
        var matches = new List<Availability>();
        var offset = 0;
        for (var page = 0; page < 5; page++)
        {
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioCatalogService.AsDate(day, zone),
                    RequestEndDate = StudioCatalogService.AsDate(day, zone),
                    RequestLocationIds = locationId is null ? null : [locationId.Value],
                    RequestStaffIds = staffId is null ? null : [staffId.Value],
                    RequestLimit = 100,
                    RequestOffset = offset,
                }, options, c), ct);
            var items = response.Availabilities ?? [];
            matches.AddRange(items.Where(a => a.Staff?.Id is not null && a.Location?.Id is not null
                && a.StartDateTime is not null
                && a.StartDateTime.Value.DateTime <= wall
                && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime
                && (locationId is null || a.Location.Id == locationId)
                && (staffId is null || a.Staff.Id == staffId)));
            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total is not null && offset >= total)) break;
        }
        return matches;
    }

    private async Task<long> AddAppointmentAsync(string clientId, int sessionTypeId, int locationId, long staffId,
        DateTime wall, DateTimeOffset start, string reference, CancellationToken ct)
    {
        var response = await _gateway.WriteAsync((token, options, c) => _gateway.Client.AppointmentApi.AddAppointment(
            new AddAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = staffId,
                    StartDateTime = start,
                    ApplyPayment = false,
                    PartnerExternalId = reference,
                    SendEmail = false,
                },
            }, options, c), ct);
        return response.Appointment?.Id
            ?? throw new MindbodyUnreachableException("The studio's answer carried no appointment id.");
    }

    private async Task<bool> SettleAppointmentBookingAsync(StudioBooking row, int sessionTypeId, CancellationToken ct)
    {
        if (row.StartTime is null) return false;
        var found = await FindAppointmentAsync(row.MindbodyClientId, row.StartTime.Value.DateTime, sessionTypeId,
            Reference(row.Username, row.Target), ct);
        if (found is null) return false;
        row.State = StudioBooking.Completed;
        row.BookingId = found.Id;
        await SaveBookingAsync(row, ct);
        return true;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateTime wall, int sessionTypeId, string reference, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var zone = await _clock.GetZoneAsync(ct);
        var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioCatalogService.AsDate(day, zone),
                RequestEndDate = StudioCatalogService.AsDate(day, zone),
                RequestLimit = 100,
            }, options, c), ct);
        return (response.Appointments ?? []).FirstOrDefault(a => a.Id is not null && !IsCancelledText(a.Status?.ToString())
            && (a.PartnerExternalId == reference
                || (a.SessionTypeId == sessionTypeId && a.StartDateTime is not null && a.StartDateTime.Value.DateTime == wall)));
    }

    /// <summary>The reference carried on an appointment: stable for the shopper and the session, and free of personal data.</summary>
    private static string Reference(string username, string target) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username + "|" + target)))[..24].ToLowerInvariant();

    // ================================================================= cancel

    public async Task<StudioCancelDto> CancelClassBookingAsync(string username, long bookingId, CancellationToken ct) =>
        await CancelAsync(username, StudioBooking.ClassKind, bookingId, ct);

    public async Task<StudioCancelDto> CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken ct) =>
        await CancelAsync(username, StudioBooking.AppointmentKind, bookingId, ct);

    private async Task<StudioCancelDto> CancelAsync(string username, string kind, long bookingId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        // Ownership: only the shopper's own ledger rows count; anyone else's id is "not found".
        var booking = await _db.StudioBookings.AsNoTracking()
            .Where(b => b.Username == username && b.Kind == kind && b.BookingId == bookingId)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct)
            ?? throw StudioException.NotFound($"You have no {kind} booking {bookingId}.");
        if (booking.State == StudioBooking.Cancelled) return new StudioCancelDto(kind, bookingId, true);   // repeat of a done cancel
        if (booking.State != StudioBooking.Completed) throw StudioException.Conflict("That booking is not confirmed yet.");

        // Claim the cancel: the primary key (kind, booking id) refuses a second one in flight.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId, ct);
            if (claim is { State: StudioCancellation.Done })
            {
                await MarkCancelledAsync(booking, ct);
                return new StudioCancelDto(kind, bookingId, true);
            }
            if (claim is not null)
            {
                if (_gateway.Time.GetUtcNow() - claim.ClaimedAt < MindbodyGateway.Budget)
                {
                    await Task.Delay(500, ct);
                    continue;
                }
                claim.ClaimedAt = _gateway.Time.GetUtcNow();   // stale: take over (the re-read below settles what happened)
                _db.StudioCancellations.Update(claim);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                _db.StudioCancellations.Add(new StudioCancellation { Kind = kind, BookingId = bookingId, ClaimedAt = _gateway.Time.GetUtcNow() });
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    continue;
                }
            }
            await DoCancelAsync(booking, ct);
            return new StudioCancelDto(kind, bookingId, true);
        }
        throw new MindbodyUnreachableException("That cancellation is already being processed; please try again.");
    }

    private async Task DoCancelAsync(StudioBooking booking, CancellationToken ct)
    {
        var kind = booking.Kind;
        var bookingId = booking.BookingId!.Value;
        try
        {
            if (kind == StudioBooking.ClassKind) await CancelClassAtStudioAsync(booking, ct);
            else await CancelAppointmentAtStudioAsync(booking, ct);
        }
        catch (Exception ex) when (ex is not MindbodyUnreachableException)
        {
            // Refused for a reason the caller must see: free the claim so they can try again.
            _db.ChangeTracker.Clear();
            _db.StudioCancellations.Remove(new StudioCancellation { Kind = kind, BookingId = bookingId });
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        _db.ChangeTracker.Clear();
        _db.StudioCancellations.Update(new StudioCancellation { Kind = kind, BookingId = bookingId, State = StudioCancellation.Done, ClaimedAt = _gateway.Time.GetUtcNow() });
        await _db.SaveChangesAsync(ct);
        await MarkCancelledAsync(booking, ct);
    }

    private async Task CancelClassAtStudioAsync(StudioBooking booking, CancellationToken ct)
    {
        var classId = booking.ClassId!.Value;
        var clientId = booking.MindbodyClientId;
        var start = booking.StartTime ?? _gateway.Time.GetUtcNow();
        try
        {
            await _gateway.WriteAsync((token, options, c) => _gateway.Client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = classId,
                        ClientId = clientId,
                        VisitId = checked((int)booking.BookingId!.Value),
                        SendEmail = false,
                    },
                }, options, c), ct);
        }
        catch (MindbodyRefusalException ex) when (ex.ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429)
        {
            // Not in the class any more / already removed: the schedule says whether the work is done.
            if (await FindClassVisitAsync(clientId, classId, start, ct) is not null) throw;
            _logger.LogInformation("Class visit {Visit} was already gone at the studio.", booking.BookingId);
        }
        catch (MindbodyUnreachableException)
        {
            if (await FindClassVisitAsync(clientId, classId, start, ct) is not null) throw;   // still booked: outcome unknown
        }
    }

    private async Task CancelAppointmentAtStudioAsync(StudioBooking booking, CancellationToken ct)
    {
        var appointmentId = booking.BookingId!.Value;
        try
        {
            await _gateway.WriteAsync((token, options, c) => _gateway.Client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
                }, options, c), ct);
        }
        catch (MindbodyRefusalException ex) when (ex.ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429)
        {
            if (!await AppointmentIsCancelledAsync(booking, ct)) throw;
        }
        catch (MindbodyUnreachableException)
        {
            if (!await AppointmentIsCancelledAsync(booking, ct)) throw;
        }
    }

    private async Task<bool> AppointmentIsCancelledAsync(StudioBooking booking, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime((booking.StartTime ?? _gateway.Time.GetUtcNow()).DateTime);
        var zone = await _clock.GetZoneAsync(ct);
        var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestAppointmentIds = [checked((int)booking.BookingId!.Value)],
                RequestStartDate = StudioCatalogService.AsDate(day, zone),
                RequestEndDate = StudioCatalogService.AsDate(day, zone),
            }, options, c), ct);
        var found = response.Appointments?.FirstOrDefault(a => a.Id == booking.BookingId);
        return found is null || found.Status == MindbodyStatus.Cancelled || found.Status == MindbodyStatus.LateCancelled;
    }

    private async Task MarkCancelledAsync(StudioBooking booking, CancellationToken ct)
    {
        booking.State = StudioBooking.Cancelled;
        await SaveBookingAsync(booking, ct);
    }

    // ================================================================= ledger helpers

    /// <summary>
    /// Takes the claim on a booking (insert-or-refuse on the primary key), or returns the booking a
    /// repeated request already made.
    /// </summary>
    private async Task<(StudioBooking Row, bool Existing)> ClaimBookingAsync(string username, string kind, string target, string clientId,
        int? classId, DateTimeOffset start, DateTimeOffset end, Func<StudioBooking, Task<bool>> settleStale, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            _db.ChangeTracker.Clear();
            var latest = await _db.StudioBookings.AsNoTracking()
                .Where(b => b.Username == username && b.Kind == kind && b.Target == target)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);

            if (latest is { State: StudioBooking.Completed }) return (latest, true);
            if (latest is { State: StudioBooking.Pending })
            {
                if (_gateway.Time.GetUtcNow() - latest.ClaimedAt < MindbodyGateway.Budget)
                {
                    await Task.Delay(500, ct);   // another request is booking it: wait for its result
                    continue;
                }
                if (await settleStale(latest)) continue;   // it did land; the next lap returns it
                latest.ClaimedAt = _gateway.Time.GetUtcNow();   // it did not: take the claim over
                await SaveBookingAsync(latest, ct);
                return (latest, false);
            }

            var row = new StudioBooking
            {
                Username = username,
                Kind = kind,
                Target = target,
                Generation = latest is null ? 1 : latest.Generation + 1,
                State = StudioBooking.Pending,
                MindbodyClientId = clientId,
                ClassId = classId,
                StartTime = start,
                EndTime = end,
                ClaimedAt = _gateway.Time.GetUtcNow(),
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (row, false);
            }
            catch (DbUpdateException)
            {
                // The primary key refused: a concurrent request holds the claim. Look again.
            }
        }
        throw new MindbodyUnreachableException("That booking is already being processed; please try again.");
    }

    private async Task SaveBookingAsync(StudioBooking row, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Update(row);
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static StudioBookingDto ToDto(StudioBooking row) =>
        new(row.Kind, row.BookingId ?? 0, row.ClassId, row.StartTime, row.EndTime);

    private async Task<string> RepairClientIdAsync(string username, string oldId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClientApi.GetClients(
            new GetClientsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientIDs = [oldId],
                RequestIncludeInactive = true,
            }, options, c), ct);
        var id = response.Clients?.FirstOrDefault(c => c.Id == oldId)?.Id ?? await FindClientByEmailAsync(username, ct)
            ?? throw StudioException.NotFound("The studio no longer holds a client for you; please contact the front desk.");
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstAsync(c => c.Username == username, ct);
        row.MindbodyClientId = id;
        await _db.SaveChangesAsync(ct);
        return id;
    }

    private static bool IsClientNotFound(MindbodyRefusalException ex) =>
        ex.Code?.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase) == true
        || ex.Message.Contains("client", StringComparison.OrdinalIgnoreCase) && ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase);

    private static bool IsAlreadyBooked(MindbodyRefusalException ex) =>
        ex.ProviderStatus is >= 400 and < 500 and not 401 and not 403 and not 429
        && (ex.Code?.Contains("Already", StringComparison.OrdinalIgnoreCase) == true
            || ex.Code?.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) == true
            || ex.Message.Contains("already", StringComparison.OrdinalIgnoreCase));
}
