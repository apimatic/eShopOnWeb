using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a shopper (or the front desk) gets back for a booking.</summary>
public record StudioBookingDto
{
    public string Kind { get; init; } = string.Empty;
    public long BookingId { get; init; }
    public int? ClassId { get; init; }
    public int? SessionTypeId { get; init; }
    public int? LocationId { get; init; }
    public long? StaffId { get; init; }
    public string? Name { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
}

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class StudioBookingService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private static readonly TimeSpan WaitForInFlight = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleCreateAfter = TimeSpan.FromMinutes(2);

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioReadService _read;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(MindbodyGateway gateway, SiteClock clock, StudioReadService read, AppIdentityDbContext db,
        UserManager<ApplicationUser> users, ILogger<StudioBookingService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _read = read;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ================================================================ identity & client

    public async Task<ApplicationUser> GetUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(404, "The signed-in shopper is not known to the shop.");
    }

    private static string[] MissingFields(FirstBookingDetails d)
    {
        var missing = new List<string>();
        void Need(bool ok, string name)
        {
            if (!ok)
            {
                missing.Add(name);
            }
        }

        Need(d.HomeLocationId is not null, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d.StreetAddress), "streetAddress");
        Need(!string.IsNullOrWhiteSpace(d.City), "city");
        Need(!string.IsNullOrWhiteSpace(d.State), "state");
        Need(!string.IsNullOrWhiteSpace(d.PostalCode), "postalCode");
        Need(d.DateOfBirth is not null, "dateOfBirth");
        Need(!string.IsNullOrWhiteSpace(d.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(d.ReferredBy), "referredBy");
        return [.. missing];
    }

    /// <summary>
    /// The shopper's studio client, created exactly once. The claim is the link row keyed by the eShop user id:
    /// it is written before Mindbody is called, so a second request is refused by the store.
    /// </summary>
    public async Task<StudioClientLink> EnsureClientAsync(ApplicationUser user, FirstBookingDetails? details, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
            if (link is { State: StudioClientLink.Ready })
            {
                return link;
            }

            StudioClientLink? mine = null;
            if (link is null)
            {
                var missing = details is null ? ["homeLocationId", "streetAddress", "city", "state", "postalCode", "dateOfBirth", "mobilePhone", "referredBy"] : MissingFields(details);
                if (missing.Length > 0)
                {
                    throw new StudioException(422, "A first booking needs these details for the studio: " + string.Join(", ", missing) + ".");
                }

                var row = new StudioClientLink { UserId = user.Id, State = StudioClientLink.Creating, HomeLocationId = details!.HomeLocationId };
                _db.StudioClientLinks.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    mine = row;
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    // the store refused the second claim: someone else is creating this client
                    _db.Entry(row).State = EntityState.Detached;
                    if (!await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserId == user.Id, ct))
                    {
                        throw;
                    }
                }
            }

            if (mine is null)
            {
                var deadline = DateTime.UtcNow + WaitForInFlight;
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(400, ct);
                    link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
                    if (link is null || link.State == StudioClientLink.Ready)
                    {
                        break;
                    }
                }

                if (link is null)
                {
                    continue; // released by the winner after Mindbody refused it: claim again
                }

                if (link.State == StudioClientLink.Ready)
                {
                    return link;
                }

                if (DateTime.UtcNow - link.CreatedUtc < StaleCreateAfter)
                {
                    throw new StudioException(409, "Your studio profile is still being created; try again in a moment.");
                }

                if (details is null || MissingFields(details).Length > 0)
                {
                    throw new StudioException(422, "A first booking needs the studio's new-client details.");
                }

                var tracked = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
                if (tracked is null || tracked.State != StudioClientLink.Creating)
                {
                    continue;
                }

                tracked.CreatedUtc = DateTime.UtcNow;
                tracked.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    throw new StudioException(409, "Your studio profile is still being created; try again in a moment.");
                }

                mine = tracked;
            }

            return await CreateClientAsync(user, mine, details!, ct);
        }

        throw new StudioException(409, "Your studio profile is still being created; try again in a moment.");
    }

    private async Task<StudioClientLink> CreateClientAsync(ApplicationUser user, StudioClientLink claim, FirstBookingDetails d, CancellationToken ct)
    {
        string firstName, lastName;
        var email = user.Email ?? user.UserName;
        try
        {
            await _read.GetLocationAsync(d.HomeLocationId!.Value, ct);

            var referral = await _gateway.CallAsync("GetClientReferralTypes", (c, token, t) => c.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
            }, cancellationToken: t), ct);
            var referredBy = referral.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (referredBy is null)
            {
                throw new StudioException(422, "referredBy must be one of: " + string.Join(", ", referral.ReferralTypes ?? []) + ".");
            }

            if (d.DateOfBirth!.Value >= DateOnly.FromDateTime(DateTime.UtcNow) || d.DateOfBirth.Value.Year < 1900)
            {
                throw new StudioException(422, "dateOfBirth is not a valid date of birth.");
            }

            var local = (email ?? "shopper").Split('@')[0];
            firstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
            lastName = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();

            // The client may already exist at the studio (an earlier attempt, or a fresh shop database): adopt it.
            var existing = await FindClientAsync(firstName, lastName, email, ct);
            if (existing is not null)
            {
                return await CompleteLinkAsync(claim, existing.Value.Id, existing.Value.UniqueId, d.HomeLocationId, ct);
            }

            AddClientResponse created;
            try
            {
                created = await _gateway.CallAsync("AddClient", (c, token, t) => c.ClientApi.AddClient(new AddClientOperationRequest
                {
                    Authorization = token,
                    SiteId = _gateway.SiteId,
                    Body = new AddClientRequest
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        AddressLine1 = d.StreetAddress!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = SiteClock.WallClockBody(d.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue)),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = referredBy,
                        HomeLocation = new Location { Id = d.HomeLocationId },
                    },
                }, requestOptions: MindbodyGateway.NoRetry, cancellationToken: t), ct);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                // the client may have been created: look for it before reporting anything
                var found = await FindClientAsync(firstName, lastName, email, CancellationToken.None);
                if (found is null)
                {
                    throw;
                }

                return await CompleteLinkAsync(claim, found.Value.Id, found.Value.UniqueId, d.HomeLocationId, CancellationToken.None);
            }

            if (string.IsNullOrEmpty(created.Client?.Id))
            {
                var found = await FindClientAsync(firstName, lastName, email, ct);
                if (found is null)
                {
                    throw new StudioException(424, "The studio did not confirm the new client.") { OutcomeUnknown = true };
                }

                return await CompleteLinkAsync(claim, found.Value.Id, found.Value.UniqueId, d.HomeLocationId, ct);
            }

            return await CompleteLinkAsync(claim, created.Client.Id, created.Client.UniqueId, d.HomeLocationId, ct);
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseLinkAsync(claim);
            throw;
        }
    }

    private async Task<(string Id, long? UniqueId)?> FindClientAsync(string first, string last, string? email, CancellationToken ct)
    {
        var r = await _gateway.CallAsync("GetClientDuplicates", (c, token, t) => c.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            Authorization = token,
            SiteId = _gateway.SiteId,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: t), ct);
        var match = r.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id)
            && string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : (match.Id!, match.UniqueId);
    }

    private async Task<StudioClientLink> CompleteLinkAsync(StudioClientLink claim, string clientId, long? uniqueId, int? homeLocationId, CancellationToken ct)
    {
        claim.State = StudioClientLink.Ready;
        claim.MindbodyClientId = clientId;
        claim.MindbodyUniqueId = uniqueId;
        claim.HomeLocationId = homeLocationId;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio client linked for shopper {UserId}", claim.UserId);
        return claim;
    }

    private async Task ReleaseLinkAsync(StudioClientLink claim)
    {
        try
        {
            _db.StudioClientLinks.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(ex, "Could not release the client claim for {UserId}", claim.UserId);
        }
    }

    private async Task<StudioClientLink> RequireLinkAsync(string userId, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId && l.State == StudioClientLink.Ready, ct);
        return link ?? throw new StudioException(404, "There is no studio profile yet for this shopper.");
    }

    // ================================================================ class booking

    public async Task<StudioBookingDto> BookClassAsync(ApplicationUser user, int classId, FirstBookingDetails? details, CancellationToken ct)
    {
        var cls = await _read.FindClassAsync(classId, ct) ?? throw new StudioException(404, "There is no such class.");

        async Task CheckOpenAsync()
        {
            if (!StudioReadService.CanShopperAttend(cls) || (await EndedAsync(cls, ct)))
            {
                throw new StudioException(409, "This class is not open for booking (cancelled, full, over or not bookable online).");
            }
        }

        // A repeated request must get its booking back even though the class may be full now, so the check runs
        // after the claim; a shopper without a studio profile is checked first so no client is created for nothing.
        if (!await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserId == user.Id && l.State == StudioClientLink.Ready, ct))
        {
            await CheckOpenAsync();
        }

        var link = await EnsureClientAsync(user, details, ct);
        return await BookClassForClientAsync(user.Id, link.MindbodyClientId!, cls, CheckOpenAsync, ct);
    }

    /// <summary>Front desk: place an existing studio client in any class of the timetable.</summary>
    public async Task<StudioBookingDto> BookClassForShopperAsync(string shopper, int classId, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper) ?? await _users.FindByIdAsync(shopper)
            ?? throw new StudioException(404, "There is no such shopper.");
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id && l.State == StudioClientLink.Ready, ct)
            ?? throw new StudioException(422, "This shopper has no studio profile yet; the shopper must make a first booking themselves.");

        var cls = await _read.FindClassAsync(classId, ct) ?? throw new StudioException(404, "There is no such class in the timetable.");
        if (cls.IsCanceled == true)
        {
            throw new StudioException(409, "This class is cancelled.");
        }

        return await BookClassForClientAsync(user.Id, link.MindbodyClientId!, cls, () => Task.CompletedTask, ct);
    }

    private async Task<bool> EndedAsync(MindbodyPublicApi.Models.Class cls, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        return cls.EndDateTime is not null && SiteClock.FromWire(cls.EndDateTime.Value, zone) <= DateTimeOffset.UtcNow;
    }

    private async Task<StudioBookingDto> BookClassForClientAsync(string ownerId, string clientId, MindbodyPublicApi.Models.Class cls, Func<Task> checkOpen, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var dto = StudioReadService.ToDto(cls, zone) ?? throw new StudioException(404, "There is no such class.");
        var day = DateOnly.FromDateTime(cls.StartDateTime!.Value.DateTime);
        var key = string.Create(CultureInfo.InvariantCulture, $"{clientId}|{ClassKind}|{cls.Id}");

        StudioBookingDto ToBooking(long visitId) => new()
        {
            Kind = ClassKind,
            BookingId = visitId,
            ClassId = dto.Id,
            LocationId = dto.LocationId,
            Name = dto.Name,
            StartTime = dto.StartTime,
            EndTime = dto.EndTime,
        };

        async Task<StudioBookingDto?> Find(CancellationToken t)
        {
            var visits = await ReadScheduleAsync(clientId, day, day, t);
            var visit = visits.FirstOrDefault(v => v.ClassId == dto.Id && IsClassVisit(v) && v.LateCancelled != true && v.Id is not null);
            return visit is null ? null : ToBooking(visit.Id!.Value);
        }

        return await BookWithClaimAsync(ownerId, key, ClassKind, Find, async t =>
        {
            await checkOpen();
            var r = await _gateway.CallAsync("AddClientToClass", (c, token, tt) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = dto.Id },
            }, requestOptions: MindbodyGateway.NoRetry, cancellationToken: tt), t);

            if (r.Visit?.WaitlistEntryId is not null && r.Visit.Id is null)
            {
                throw new StudioException(409, "This class is full.");
            }

            if (r.Visit?.Id is null)
            {
                throw new StudioException(424, "The studio did not confirm the booking.") { OutcomeUnknown = true };
            }

            return ToBooking(r.Visit.Id.Value);
        }, ct);
    }

    private static bool IsClassVisit(VisitWithWaitlistInfo v) => v.AppointmentId is null or 0;

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var (visits, partial) = await StudioReadService.ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetClientSchedule", (c, token, t) => c.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(from, zone),
                RequestEndDate = SiteClock.DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

        if (partial)
        {
            throw new StudioException(424, "The studio's schedule could not be read completely.");
        }

        return visits;
    }

    // ================================================================ appointment booking

    public async Task<StudioBookingDto> BookAppointmentAsync(ApplicationUser user, int sessionTypeId, int locationId, long staffId,
        DateTimeOffset startTime, FirstBookingDetails? details, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var start = SiteClock.ToSite(startTime, zone);
        if (start <= DateTimeOffset.UtcNow)
        {
            throw new StudioException(422, "The session must start in the future.");
        }

        var sessionType = await _read.GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        await _read.GetLocationAsync(locationId, ct);

        async Task CheckBookableAsync()
        {
            if (!await _read.IsBookableAsync(sessionTypeId, locationId, staffId, start, zone, ct))
            {
                throw new StudioException(409, "That trainer is not available for this session at that time.");
            }
        }

        // A repeated request must get its booking back even though the slot is taken now, so the availability check
        // runs after the claim; a shopper without a studio profile is checked first so no client is created for nothing.
        if (!await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserId == user.Id && l.State == StudioClientLink.Ready, ct))
        {
            await CheckBookableAsync();
        }

        var link = await EnsureClientAsync(user, details, ct);
        var clientId = link.MindbodyClientId!;
        var minutes = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
        var key = string.Create(CultureInfo.InvariantCulture, $"{clientId}|{AppointmentKind}|{staffId}|{sessionTypeId}|{locationId}|{start.UtcDateTime:yyyyMMddHHmm}");
        var day = DateOnly.FromDateTime(start.DateTime);

        StudioBookingDto ToBooking(long id, DateTimeOffset begin, DateTimeOffset? end) => new()
        {
            Kind = AppointmentKind,
            BookingId = id,
            SessionTypeId = sessionTypeId,
            LocationId = locationId,
            StaffId = staffId,
            Name = sessionType.Name,
            StartTime = begin,
            EndTime = end ?? (minutes is > 0 ? begin.AddMinutes(minutes.Value) : begin),
        };

        async Task<StudioBookingDto?> Find(CancellationToken t)
        {
            var appointments = await ReadAppointmentsAsync(clientId, day, day, t);
            foreach (var a in appointments)
            {
                if (a.Id is null || a.StartDateTime is null || a.StaffId != staffId || a.SessionTypeId != sessionTypeId || IsCancelled(a))
                {
                    continue;
                }

                var begin = SiteClock.FromWire(a.StartDateTime.Value, zone);
                if (begin == start)
                {
                    return ToBooking(a.Id.Value, begin, a.EndDateTime is null ? null : SiteClock.FromWire(a.EndDateTime.Value, zone));
                }
            }

            return null;
        }

        return await BookWithClaimAsync(user.Id, key, AppointmentKind, Find, async t =>
        {
            await CheckBookableAsync();
            var r = await _gateway.CallAsync("AddAppointment", (c, token, tt) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = staffId,
                    StartDateTime = SiteClock.WallClockBody(start.DateTime),
                    PartnerExternalId = Guid.NewGuid().ToString("N"),
                },
            }, requestOptions: MindbodyGateway.NoRetry, cancellationToken: tt), t);

            if (r.Appointment?.Id is null)
            {
                throw new StudioException(424, "The studio did not confirm the booking.") { OutcomeUnknown = true };
            }

            // the times in this answer are not studio wall-clock like the reads are; report what was booked instead
            return ToBooking(r.Appointment.Id.Value, start, null);
        }, ct);
    }

    private static bool IsCancelled(MindbodyPublicApi.Models.Appointment a) =>
        a.Status?.Value?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<List<MindbodyPublicApi.Models.Appointment>> ReadAppointmentsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var (items, partial) = await StudioReadService.ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetStaffAppointments", (c, token, t) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(from, zone),
                RequestEndDate = SiteClock.DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });

        if (partial)
        {
            throw new StudioException(424, "The studio's appointments could not be read completely.");
        }

        return items;
    }

    // ================================================================ claim handling

    /// <summary>
    /// claim -> Mindbody call -> record the result. The claim (primary key) is written before Mindbody is called, so a
    /// retry or a racing request is refused by the store; it then gets the booking that already exists.
    /// </summary>
    private async Task<StudioBookingDto> BookWithClaimAsync(string ownerId, string key, string kind,
        Func<CancellationToken, Task<StudioBookingDto?>> find, Func<CancellationToken, Task<StudioBookingDto>> write, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            StudioBookingClaim? mine = null;
            var row = new StudioBookingClaim { Key = key, OwnerUserId = ownerId, Kind = kind };
            _db.StudioBookingClaims.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                mine = row;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(row).State = EntityState.Detached;
                if (!await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c => c.Key == key, ct))
                {
                    throw;
                }
            }

            if (mine is null)
            {
                var existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                var deadline = DateTime.UtcNow + WaitForInFlight;
                while (existing is { State: StudioBookingClaim.Pending } && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(400, ct);
                    existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                }

                if (existing is null)
                {
                    continue; // released after a refusal: claim again
                }

                // What does the studio hold? A repeated request gets that booking back as a success.
                var found = await find(ct);
                if (found is not null)
                {
                    await MarkDoneAsync(key, found, ct);
                    return found;
                }

                if (existing.State == StudioBookingClaim.Pending && DateTime.UtcNow - existing.UpdatedUtc < StaleAfter)
                {
                    throw new StudioException(409, "This booking is still being processed; try again in a moment.");
                }

                // Cancelled earlier, cancelled at the studio, or a request that never finished: take the claim over.
                var tracked = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (tracked is null)
                {
                    continue;
                }

                tracked.State = StudioBookingClaim.Pending;
                tracked.OwnerUserId = ownerId;
                tracked.BookingId = null;
                tracked.UpdatedUtc = DateTime.UtcNow;
                tracked.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    throw new StudioException(409, "This booking is still being processed; try again in a moment.");
                }

                mine = tracked;
            }

            try
            {
                var booking = await write(ct);
                await MarkDoneAsync(key, booking, CancellationToken.None);
                return booking;
            }
            catch (Exception ex) when (ex is StudioException { OutcomeUnknown: true } or OperationCanceledException)
            {
                // The booking may exist. Settle it here, before answering, so a retry finds a success.
                try
                {
                    var found = await find(CancellationToken.None);
                    if (found is not null)
                    {
                        await MarkDoneAsync(key, found, CancellationToken.None);
                        return found;
                    }
                }
                catch (Exception inner)
                {
                    _logger.LogWarning(inner, "Could not settle booking {Key}; the claim stays pending", key);
                }

                throw; // claim stays Pending: the retry settles it
            }
            catch (StudioException)
            {
                await ReleaseClaimAsync(mine);
                throw;
            }
        }

        throw new StudioException(409, "This booking is still being processed; try again in a moment.");
    }

    private async Task MarkDoneAsync(string key, StudioBookingDto booking, CancellationToken ct)
    {
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null)
        {
            return;
        }

        claim.State = StudioBookingClaim.Done;
        claim.BookingId = booking.BookingId.ToString(CultureInfo.InvariantCulture);
        claim.ResultJson = JsonSerializer.Serialize(booking);
        claim.UpdatedUtc = DateTime.UtcNow;
        claim.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
        }
    }

    private async Task ReleaseClaimAsync(StudioBookingClaim claim)
    {
        try
        {
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogError(ex, "Could not release booking claim {Key}", claim.Key);
        }
    }

    // ================================================================ cancel

    public async Task CancelClassAsync(ApplicationUser user, long bookingId, CancellationToken ct)
    {
        if (await WasCancelledAsync(user.Id, ClassKind, bookingId, ct))
        {
            return;
        }

        var link = await RequireLinkAsync(user.Id, ct);
        var clientId = link.MindbodyClientId!;
        var today = await _clock.TodayAsync(ct);

        async Task<VisitWithWaitlistInfo?> FindVisit(CancellationToken t) =>
            (await ReadScheduleAsync(clientId, today.AddDays(-1), today.AddDays(StudioReadService.MaxRangeDays), t))
                .FirstOrDefault(v => v.Id == bookingId && IsClassVisit(v));

        var visit = await FindVisit(ct) ?? throw new StudioException(404, "There is no such class booking for you.");
        if (visit.LateCancelled == true || visit.ClassId is null)
        {
            await RecordCancelledAsync(user.Id, ClassKind, bookingId, ct);
            return;
        }

        try
        {
            await _gateway.CallAsync("RemoveClientFromClass", (c, token, t) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                Body = new RemoveClientFromClassRequest { ClassId = visit.ClassId.Value, ClientId = clientId, VisitId = (int)bookingId },
            }, requestOptions: MindbodyGateway.NoRetry, cancellationToken: t), ct);
        }
        catch (StudioException)
        {
            // refused, or the answer was lost: if the booking is gone the cancel did happen
            var still = await FindVisit(CancellationToken.None);
            if (still is { LateCancelled: not true })
            {
                throw;
            }
        }

        await RecordCancelledAsync(user.Id, ClassKind, bookingId, ct);
    }

    public async Task CancelAppointmentAsync(ApplicationUser user, long bookingId, CancellationToken ct)
    {
        if (await WasCancelledAsync(user.Id, AppointmentKind, bookingId, ct))
        {
            return;
        }

        var link = await RequireLinkAsync(user.Id, ct);
        var clientId = link.MindbodyClientId!;
        var today = await _clock.TodayAsync(ct);

        async Task<MindbodyPublicApi.Models.Appointment?> FindAppointment(CancellationToken t) =>
            (await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(StudioReadService.MaxRangeDays), t))
                .FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);

        var appointment = await FindAppointment(ct) ?? throw new StudioException(404, "There is no such appointment booking for you.");
        if (IsCancelled(appointment))
        {
            await RecordCancelledAsync(user.Id, AppointmentKind, bookingId, ct);
            return;
        }

        try
        {
            await _gateway.CallAsync("UpdateAppointment", (c, token, t) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, requestOptions: MindbodyGateway.NoRetry, cancellationToken: t), ct);
        }
        catch (StudioException)
        {
            var still = await FindAppointment(CancellationToken.None);
            if (still is not null && !IsCancelled(still))
            {
                throw;
            }
        }

        await RecordCancelledAsync(user.Id, AppointmentKind, bookingId, ct);
    }

    private async Task<bool> WasCancelledAsync(string userId, string kind, long bookingId, CancellationToken ct)
    {
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        return await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c =>
            c.OwnerUserId == userId && c.BookingId == id && c.State == StudioBookingClaim.Cancelled && c.Kind.StartsWith(kind), ct);
    }

    private async Task RecordCancelledAsync(string userId, string kind, long bookingId, CancellationToken ct)
    {
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.OwnerUserId == userId && c.BookingId == id && c.Kind == kind, ct);
        try
        {
            if (claim is not null)
            {
                claim.State = StudioBookingClaim.Cancelled;
                claim.UpdatedUtc = DateTime.UtcNow;
                claim.Version++;
            }
            else
            {
                _db.StudioBookingClaims.Add(new StudioBookingClaim
                {
                    Key = $"cancel|{kind}|{id}|{userId}",
                    OwnerUserId = userId,
                    Kind = kind + "-cancel",
                    State = StudioBookingClaim.Cancelled,
                    BookingId = id,
                });
            }

            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // a concurrent cancel recorded it first: that is the same outcome
            _logger.LogInformation("Cancellation of {Kind} {BookingId} was already recorded", kind, bookingId);
        }
    }
}
