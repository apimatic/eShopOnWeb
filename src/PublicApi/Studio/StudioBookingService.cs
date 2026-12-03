using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails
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
    public string? HowDidYouHear { get; set; }
}

public record StudioBookingDto(Guid BookingId, string Kind, string Status, int? ClassId, int? LocationId, int? SessionTypeId,
    long? TrainerId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

/// <summary>
/// Booking, cancelling and the studio client. Every write follows: claim (a primary-key insert in our
/// store) -> Mindbody call -> record the result on the claim. A second identical request waits for the
/// first and answers with the first one's result.
/// </summary>
public sealed class StudioBookingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(22);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private const string UnknownState = "Unknown";

    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteContext _site;
    private readonly StudioReadService _read;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioSiteContext site, StudioReadService read, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _site = site;
        _read = read;
        _logger = logger;
    }

    public static string Normalise(string userName) => userName.Trim().ToUpperInvariant();

    /// <summary>
/// What a refused claim looks like depends on the store (SQL Server: DbUpdateException; the in-memory provider
/// throws other types). Any failure of the claim write is treated as a possible refusal and checked by re-reading
/// the row; a failure that leaves no row behind is rethrown after a few tries.
/// </summary>
private static bool IsDuplicateKey(Exception ex) => ex is not OperationCanceledException;
private const int MaxClaimMisses = 3;

    /// <summary>The studio client id of a shopper who is already a client, else null (no provider call).</summary>
    public async Task<string?> FindClientIdAsync(string userName, CancellationToken ct) =>
        (await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == Normalise(userName) && c.State == StudioClient.Ready, ct))?.MindbodyClientId;

    private async Task<T> WithBudget<T>(CancellationToken requestCt, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- the studio client

    public async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, DateTimeOffset deadline, CancellationToken ct)
    {
        var id = Normalise(userName);
        var misses = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (row is { State: StudioClient.Ready, MindbodyClientId: { } ready })
                return ready;

            if (row is null)
            {
                var (request, email) = await ValidateNewClientAsync(userName, details, ct);
                var claim = new StudioClient { Id = id, State = StudioClient.Pending };
                try
                {
                    _db.StudioClients.Add(claim);
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    _db.ChangeTracker.Clear(); // a second request claimed it first: wait for its result
                    if (++misses > MaxClaimMisses && !await _db.StudioClients.AnyAsync(c => c.Id == id, ct)) throw;
                    continue;
                }
                return await CreateOrAdoptAsync(claim, request, email, ct);
            }

            if (DateTimeOffset.UtcNow - row.UpdatedAt > StaleAfter)
            {
                await TryDeleteAsync(await _db.StudioClients.FirstOrDefaultAsync(c => c.Id == id && c.UpdatedAt == row.UpdatedAt, ct), ct);
                continue;
            }
            await WaitAsync(deadline, "Your studio profile is still being created; please retry shortly.", ct);
        }
    }

    private async Task<string> CreateOrAdoptAsync(StudioClient claim, AddClientRequest request, string email, CancellationToken ct)
    {
        string? clientId;
        try
        {
            clientId = await FindDuplicateAsync(request, email, ct);
            if (clientId is null)
            {
                try
                {
                    var r = await _gateway.WriteAsync((tok, ro, c) => _gateway.Client.ClientApi.AddClient(
                        new AddClientOperationRequest { SiteId = _gateway.SiteId, Authorization = tok, Body = request }, ro, c), ct);
                    clientId = r.Client?.Id;
                }
                catch (StudioOutcomeUnknownException)
                {
                    clientId = await FindDuplicateAsync(request, email, ct); // settle: did the create land?
                    if (clientId is null) throw; // claim stays; a later request settles it
                }
                catch (StudioException ex) when (ex is not StudioOutcomeUnknownException && ex.StatusCode == 422)
                {
                    // refused because the client exists now (another instance or system created it): adopt it
                    clientId = await FindDuplicateAsync(request, email, ct);
                    if (clientId is null) throw;
                }
            }
            if (string.IsNullOrEmpty(clientId))
                throw new StudioException(502, "The studio did not return the new client.");
        }
        catch (StudioException ex) when (ex is not StudioOutcomeUnknownException)
        {
            await TryDeleteAsync(claim, ct); // refused: release the claim
            throw;
        }
        claim.State = StudioClient.Ready;
        claim.MindbodyClientId = clientId;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return clientId;
    }

    private async Task<string?> FindDuplicateAsync(AddClientRequest request, string email, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
            RequestFirstName = request.FirstName,
            RequestLastName = request.LastName,
            RequestEmail = email,
        }, ro, c), ct);
        var match = r.ClientDuplicates?.FirstOrDefault(d => string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase));
        return match?.Id?.ToString();
    }

    private async Task<(AddClientRequest Request, string Email)> ValidateNewClientAsync(string userName, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", d.FirstName); Need("lastName", d.LastName);
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need("addressLine1", d.AddressLine1); Need("city", d.City); Need("state", d.State); Need("postalCode", d.PostalCode);
        if (d.BirthDate is null) missing.Add("birthDate");
        Need("mobilePhone", d.MobilePhone); Need("howDidYouHear", d.HowDidYouHear);
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs your details. Missing: " + string.Join(", ", missing) + ".");

        var user = await _users.FindByNameAsync(userName) ?? throw new StudioException(404, "Unknown shopper.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(400, "Your account has no email address, which the studio needs.");

        var locations = await _site.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        var referrals = await _site.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.HowDidYouHear!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "howDidYouHear must be one of: " + string.Join(", ", referrals) + ".");
        var required = await _site.GetRequiredClientFieldsAsync(ct);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" };
        var uncovered = required.Where(f => !covered.Contains(f)).ToList();
        if (uncovered.Count > 0)
            throw new StudioException(422, "The studio asks for details the app cannot collect: " + string.Join(", ", uncovered) + ".");

        var zone = await _site.GetZoneAsync(ct);
        var request = new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = user.Email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioSiteContext.AttachSiteOffset(d.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), zone), // a calendar day in studio time
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
            ReactivateInactiveClient = true,
            SendAccountEmails = false,
            SendPromotionalEmails = false,
            SendScheduleEmails = false,
        };
        return (request, user.Email);
    }

    // ---------------------------------------------------------------- booking a class

    public Task<StudioBookingDto> BookClassAsync(string userName, int classId, StudioClientDetails? details, bool adminForShopper, CancellationToken requestCt) =>
        WithBudget(requestCt, async ct =>
        {
            var deadline = DateTimeOffset.UtcNow + WaitBudget;
            string clientId;
            if (adminForShopper)
            {
                clientId = await FindClientIdAsync(userName, ct)
                    ?? throw new StudioException(409, "That shopper has no studio profile yet; they must make a first booking themselves.");
            }
            else
            {
                clientId = await EnsureClientAsync(userName, details, deadline, ct);
            }

            var zone = await _site.GetZoneAsync(ct);
            var cls = await LookupClassAsync(classId, clientId, zone, ct);
            if (!adminForShopper && !StudioReadService.IsOfferedToShoppers(cls))
                throw new StudioException(409, "That class is not open for booking.");
            if (cls.IsCanceled == true)
                throw new StudioException(409, "That class has been cancelled.");
            var dto = StudioReadService.ToDto(cls, zone) ?? throw new StudioException(502, "The studio returned an incomplete class.");
            if (dto.EndTime <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "That class has already taken place.");
            if (dto.IsFull)
                throw new StudioException(409, "That class is full.");

            var buyer = Normalise(userName);
            var generation = await NextGenerationAsync(buyer, "class", b => b.ClassId == classId, ct);
            var template = new StudioBooking
            {
                ClaimKey = $"class|{buyer}|{classId}|{generation}",
                Buyer = buyer,
                Kind = "class",
                MindbodyClientId = clientId,
                ClassId = classId,
                LocationId = dto.LocationId,
                StartTime = dto.StartTime,
                EndTime = dto.EndTime,
            };
            var booking = await ClaimAndBookAsync(template, deadline, ct,
                call: async c =>
                {
                    var r = await _gateway.WriteAsync((tok, ro, cc) => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = tok,
                        Body = new AddClientToClassRequest { ClassId = classId, ClientId = clientId, RequirePayment = false, SendEmail = false, Waitlist = false },
                    }, ro, cc), c);
                    if (r.Visit?.WaitlistEntryId is not null)
                        throw new StudioException(409, "That class is full.");
                    return r.Visit?.Id;
                },
                reconcile: async c => await FindClassVisitAsync(clientId, classId, dto.StartTime, zone, c) is { } visit ? visit.Id ?? 0 : null);
            return ToDto(booking);
        });

    private async Task<Class> LookupClassAsync(int classId, string clientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
            RequestClassIds = [classId],
            RequestClientId = clientId,
            RequestStartDateTime = StudioSiteContext.AttachSiteOffset(today, zone),
            RequestEndDateTime = StudioSiteContext.AttachSiteOffset(today.AddDays(90), zone),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = true,
        }, ro, c), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, "The studio has no such class in its upcoming timetable.");
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = start.DateTime.Date;
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
            RequestClientId = clientId,
            RequestStartDate = StudioSiteContext.AttachSiteOffset(day, zone),
            RequestEndDate = StudioSiteContext.AttachSiteOffset(day.AddDays(1), zone),
        }, ro, c), ct);
        return r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
    }

    // ---------------------------------------------------------------- booking an appointment

    public Task<StudioBookingDto> BookAppointmentAsync(string userName, int sessionTypeId, int locationId, DateTimeOffset startTime,
        long? staffId, StudioClientDetails? details, CancellationToken requestCt) =>
        WithBudget(requestCt, async ct =>
        {
            var deadline = DateTimeOffset.UtcNow + WaitBudget;
            var zone = await _site.GetZoneAsync(ct);
            var type = await _read.RequireSessionTypeAsync(sessionTypeId, ct);
            var locations = await _site.GetLocationsAsync(ct);
            if (!locations.Any(l => l.Id == locationId))
                throw new StudioException(400, "locationId is not one of the studio's locations.");

            var wall = TimeZoneInfo.ConvertTime(startTime, zone).DateTime;
            if (zone.IsInvalidTime(wall) || StudioSiteContext.AttachSiteOffset(wall, zone) <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "That time is not available to book.");
            var grid = await _read.GetGridAsync(sessionTypeId, ct);
            if (!grid.Contains(wall.TimeOfDay))
                throw new StudioException(409, "The studio does not start sessions of that type at that time.");
            var start = StudioSiteContext.AttachSiteOffset(wall, zone);
            var end = start.AddMinutes(type.DefaultTimeLength ?? 60);

            var trainer = await FindFreeTrainerAsync(sessionTypeId, locationId, wall, staffId, zone, ct)
                ?? throw new StudioException(409, "No trainer is free at that time.");

            var clientId = await EnsureClientAsync(userName, details, deadline, ct);
            var buyer = Normalise(userName);
            var generation = await NextGenerationAsync(buyer, "appointment",
                b => b.LocationId == locationId && b.SessionTypeId == sessionTypeId && b.StartTime == start, ct);
            var template = new StudioBooking
            {
                ClaimKey = $"appt|{buyer}|{locationId}|{sessionTypeId}|{start.UtcTicks}|{generation}",
                Buyer = buyer,
                Kind = "appointment",
                MindbodyClientId = clientId,
                LocationId = locationId,
                SessionTypeId = sessionTypeId,
                StaffId = trainer,
                StartTime = start,
                EndTime = end,
            };
            var booking = await ClaimAndBookAsync(template, deadline, ct,
                call: async c =>
                {
                    var r = await _gateway.WriteAsync((tok, ro, cc) => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = tok,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId,
                            SessionTypeId = sessionTypeId,
                            StaffId = trainer,
                            StartDateTime = start,
                            EndDateTime = end,
                            ApplyPayment = false,
                            SendEmail = false,
                            StaffRequested = staffId is not null,
                        },
                    }, ro, cc), c);
                    return r.Appointment?.Id;
                },
                reconcile: async c => await FindAppointmentAsync(clientId, sessionTypeId, locationId, wall, zone, c) is { } a ? a.Id ?? 0 : null);
            return ToDto(booking);
        });

    private async Task<long?> FindFreeTrainerAsync(int sessionTypeId, int locationId, DateTime wall, long? staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = wall.Date;
        var walk = await Paging.WalkAsync<Availability>(async (offset, c) =>
        {
            var p = await _gateway.ReadAsync((tok, ro, cc) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId is { } s ? [s] : null,
                RequestStartDate = StudioSiteContext.AttachSiteOffset(day, zone),
                RequestEndDate = StudioSiteContext.AttachSiteOffset(day, zone),
                RequestOffset = offset,
            }, ro, cc), c);
            return (p.Availabilities ?? [], p.PaginationResponse?.TotalResults ?? 0);
        }, ct);
        var match = walk.Items.FirstOrDefault(a => a.Staff?.Id is not null && a.StartDateTime is not null
            && (staffId is null || a.Staff.Id == staffId)
            && wall >= a.StartDateTime.Value.DateTime
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        return match?.Staff?.Id;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, int locationId, DateTime wall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = wall.Date;
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = tok,
            RequestClientId = clientId,
            RequestStartDate = StudioSiteContext.AttachSiteOffset(day, zone),
            RequestEndDate = StudioSiteContext.AttachSiteOffset(day, zone),
        }, ro, c), ct);
        return r.Appointments?.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.LocationId == locationId
            && a.StartDateTime?.DateTime == wall && !IsCancelledStatus(a.Status));
    }

    private static bool IsCancelledStatus(object? status) =>
        status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true;

    // ---------------------------------------------------------------- the booking claim

    private async Task<int> NextGenerationAsync(string buyer, string kind, System.Linq.Expressions.Expression<Func<StudioBooking, bool>> same, CancellationToken ct)
    {
        var rows = await _db.StudioBookings.AsNoTracking().Where(b => b.Buyer == buyer && b.Kind == kind).Where(same)
            .Select(b => new { b.ClaimKey, b.Status }).ToListAsync(ct);
        var latest = rows.Select(r => (Gen: int.Parse(r.ClaimKey[(r.ClaimKey.LastIndexOf('|') + 1)..], CultureInfo.InvariantCulture), r.Status))
            .OrderByDescending(r => r.Gen).FirstOrDefault();
        if (latest == default) return 1;
        return latest.Status == StudioBooking.Cancelled ? latest.Gen + 1 : latest.Gen;
    }

    private async Task<StudioBooking> ClaimAndBookAsync(StudioBooking template, DateTimeOffset deadline, CancellationToken ct,
        Func<CancellationToken, Task<long?>> call, Func<CancellationToken, Task<long?>> reconcile)
    {
        var misses = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            template.BookingId = Guid.NewGuid();
            template.Status = StudioBooking.Pending;
            template.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                _db.StudioBookings.Add(template);
                await _db.SaveChangesAsync(ct); // the claim
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == template.ClaimKey, ct);
                if (existing is null)
                {
                    if (++misses > MaxClaimMisses) throw; // no row behind the failure: it was not a refusal
                    continue; // released meanwhile: claim again
                }
                if (existing.Status == StudioBooking.Booked) return existing;
                if (existing.Status == StudioBooking.Cancelled)
                    throw new StudioException(409, "That booking was cancelled; please book again.");
                if (existing.Status == StudioBooking.Pending && DateTimeOffset.UtcNow - existing.UpdatedAt <= StaleAfter)
                {
                    await WaitAsync(deadline, "That booking is still being made; please retry shortly.", ct);
                    continue;
                }
                // Unknown, or abandoned: settle with the studio before ever calling it again.
                var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == template.ClaimKey, ct);
                if (tracked is null) continue;
                var found = await reconcile(ct);
                if (found is not null)
                {
                    Finish(tracked, found);
                    await _db.SaveChangesAsync(ct);
                    return tracked;
                }
                await TryDeleteAsync(tracked, ct);
                continue;
            }

            try
            {
                var id = await call(ct);
                Finish(template, id);
                await _db.SaveChangesAsync(ct); // record the result on the claim
                return template;
            }
            catch (StudioOutcomeUnknownException)
            {
                var found = await TryReconcileAsync(reconcile, ct);
                if (found is not null)
                {
                    Finish(template, found);
                    await _db.SaveChangesAsync(ct);
                    return template;
                }
                template.Status = UnknownState;
                template.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (StudioException)
            {
                await TryDeleteAsync(template, CancellationToken.None); // refused: release the claim
                throw;
            }
        }
    }

    private static void Finish(StudioBooking row, long? mindbodyId)
    {
        row.Status = StudioBooking.Booked;
        row.MindbodyId = mindbodyId;
        row.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static async Task<long?> TryReconcileAsync(Func<CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        try { return await reconcile(ct); }
        catch (StudioException) { return null; } // still unknown
    }

    private async Task TryDeleteAsync<T>(T? entity, CancellationToken ct) where T : class
    {
        if (entity is null) return;
        try
        {
            if (_db.Entry(entity).State == EntityState.Detached) _db.Attach(entity);
            _db.Remove(entity);
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); } // already gone
    }

    private static async Task WaitAsync(DateTimeOffset deadline, string reason, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow >= deadline) throw new StudioException(409, reason);
        await Task.Delay(PollEvery, ct);
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.BookingId, b.Kind, b.Status, b.ClassId, b.LocationId, b.SessionTypeId, b.StaffId, b.StartTime, b.EndTime);

    // ---------------------------------------------------------------- cancelling

    public Task<StudioBookingDto> CancelAsync(string userName, Guid bookingId, string kind, CancellationToken requestCt) =>
        WithBudget(requestCt, async ct =>
        {
            var deadline = DateTimeOffset.UtcNow + WaitBudget;
            var buyer = Normalise(userName);
            // Ownership: only a booking this shopper made, of this kind, is visible; anything else is a 404.
            var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId && b.Buyer == buyer && b.Kind == kind, ct)
                ?? throw new StudioException(404, "No such booking.");
            if (booking.Status == StudioBooking.Cancelled) return ToDto(booking);
            if (booking.Status != StudioBooking.Booked)
                throw new StudioException(409, "That booking is not confirmed yet.");
            if (booking.StartTime is { } s && s <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "That booking has already started and can no longer be cancelled here.");
            var zone = await _site.GetZoneAsync(ct);

            var misses = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var claim = new StudioCancellation { BookingId = bookingId, State = StudioCancellation.Pending };
                try
                {
                    _db.StudioCancellations.Add(claim);
                    await _db.SaveChangesAsync(ct); // the claim
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    _db.ChangeTracker.Clear();
                    var existing = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.BookingId == bookingId, ct);
                    if (existing is null)
                    {
                        if (++misses > MaxClaimMisses) throw;
                        continue;
                    }
                    if (existing.State == StudioCancellation.Done)
                    {
                        var done = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.BookingId == bookingId, ct);
                        return ToDto(done);
                    }
                    if (existing.State == StudioCancellation.Pending && DateTimeOffset.UtcNow - existing.UpdatedAt <= StaleAfter)
                    {
                        await WaitAsync(deadline, "That cancellation is still in progress; please retry shortly.", ct);
                        continue;
                    }
                    // Unknown or abandoned: settle with the studio before calling it again.
                    if (await TryIsCancelledAsync(booking, zone, ct))
                        return await CompleteCancelAsync(booking, existing, ct);
                    await TryDeleteAsync(existing, ct);
                    continue;
                }

                try
                {
                    await CancelAtStudioAsync(booking, ct);
                    return await CompleteCancelAsync(booking, claim, ct);
                }
                catch (StudioOutcomeUnknownException)
                {
                    if (await TryIsCancelledAsync(booking, zone, ct))
                        return await CompleteCancelAsync(booking, claim, ct);
                    claim.State = UnknownState;
                    claim.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                catch (StudioException)
                {
                    await TryDeleteAsync(claim, CancellationToken.None); // refused: release the claim
                    throw;
                }
            }
        });

    private async Task<StudioBookingDto> CompleteCancelAsync(StudioBooking booking, StudioCancellation claim, CancellationToken ct)
    {
        _db.Attach(booking).State = EntityState.Unchanged;
        booking.Status = StudioBooking.Cancelled;
        booking.UpdatedAt = DateTimeOffset.UtcNow;
        _db.Attach(claim).State = EntityState.Unchanged;
        claim.State = StudioCancellation.Done;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return ToDto(booking);
    }

    private async Task CancelAtStudioAsync(StudioBooking booking, CancellationToken ct)
    {
        if (booking.Kind == "class")
        {
            await _gateway.WriteAsync((tok, ro, c) => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                Body = new RemoveClientFromClassRequest { ClassId = booking.ClassId!.Value, ClientId = booking.MindbodyClientId, SendEmail = false },
            }, ro, c), ct);
        }
        else
        {
            await _gateway.WriteAsync((tok, ro, c) => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                Body = new UpdateAppointmentRequest { AppointmentId = booking.MindbodyId!.Value, Execute = "cancel", SendEmail = false },
            }, ro, c), ct);
        }
    }

    private async Task<bool> TryIsCancelledAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            if (booking.Kind == "class")
                return await FindClassVisitAsync(booking.MindbodyClientId!, booking.ClassId!.Value, booking.StartTime!.Value, zone, ct) is null;
            return await FindAppointmentAsync(booking.MindbodyClientId!, booking.SessionTypeId!.Value, booking.LocationId!.Value, booking.StartTime!.Value.DateTime, zone, ct) is null;
        }
        catch (StudioException) { return false; } // cannot tell: still unknown
    }
}
