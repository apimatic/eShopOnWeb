using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Write side. Every write follows one order: claim (a row with a primary key in our own database, refused to the second
/// caller) -> studio call -> record the result. A refused call releases the claim; an unknown outcome is settled by
/// re-reading the studio before the endpoint answers, and otherwise recorded as Unknown so the app's retry settles it first.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteContext _site;
    private readonly StudioCatalogService _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway gateway, StudioSiteContext site,
        StudioCatalogService catalog, UserManager<ApplicationUser> users, TimeProvider time,
        ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _site = site;
        _catalog = catalog;
        _users = users;
        _time = time;
        _logger = logger;
    }

    // ------------------------------------------------------------------ class bookings

    /// <param name="admin">An operator booking <paramref name="userName"/>: any timetable class, and the shopper must already be a studio client.</param>
    public async Task<StudioBookingDto> BookClassAsync(string userName, int classId, StudioClientDetails? details, bool admin, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var ct = budget.Token;
        var key = $"class|{userName}|{classId}";

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key, CancellationToken.None);
        if (existing is { State: StudioBooking.Booked })
            return ToDto(existing); // the app retried after a timeout: same booking, still a success

        var found = await _catalog.FindClassAsync(classId, shopperView: !admin, ct);
        if (found is null || found.Class.IsCanceled == true || found.Start is null)
            throw new StudioException(HttpStatusCode.NotFound, admin ? $"Class {classId} is not in the timetable." : $"Class {classId} is not available to book.");
        if (!admin && found.Class.Active == false)
            throw new StudioException(HttpStatusCode.NotFound, $"Class {classId} is not available to book.");

        var client = await EnsureClientAsync(userName, details, admin, ct);
        var booking = await ClaimBookingAsync(key, StudioBooking.ClassKind, userName, client.MindbodyClientId!, classId, null, found.Start.Value, found.End, ct);
        if (booking.State == StudioBooking.Booked) return ToDto(booking);

        // an earlier attempt with an unknown outcome: settle it first
        if (booking.State == StudioBooking.Unknown)
        {
            if (await FindVisitAsync(booking.MindbodyClientId!, classId, found.Start.Value, ct) is { } visit)
                return await CompleteAsync(booking, visit, null, ct);
        }

        try
        {
            var response = await _gateway.WriteAsync((c, t) => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = c.Token,
                Body = new AddClientToClassRequest
                {
                    ClientId = client.MindbodyClientId!,
                    ClassId = classId,
                    BookAsDropIn = true,
                    SendEmail = false,
                },
            }, c.Options, t), ct);

            if (response.Visit?.WaitlistEntryId is not null)
            {
                await ReleaseAsync(booking);
                throw new StudioException(HttpStatusCode.Conflict, "The class is full.");
            }

            return await CompleteAsync(booking, response.Visit?.Id, null, ct);
        }
        catch (UnknownOutcomeException ex)
        {
            if (await TryFindVisitAsync(booking.MindbodyClientId!, classId, found.Start.Value) is { } visit)
                return await CompleteAsync(booking, visit, null, CancellationToken.None);
            await MarkUnknownAsync(booking);
            throw _gateway.Translate(ex, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking);
            throw;
        }
    }

    // ------------------------------------------------------------------ appointment bookings

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var ct = budget.Token;

        if (request.StartTime is not { } requestedStart)
            throw new StudioException(HttpStatusCode.BadRequest, "startTime is required.");

        var tz = await _site.TimeZoneAsync(ct);
        var start = TimeZoneInfo.ConvertTime(requestedStart, tz);
        var key = $"appointment|{userName}|{request.SessionTypeId}|{start.UtcDateTime:O}";

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key, CancellationToken.None);
        if (existing is { State: StudioBooking.Booked })
            return ToDto(existing);

        var sessionType = (await _site.SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == request.SessionTypeId)
            ?? throw new StudioException(HttpStatusCode.NotFound, $"Session type {request.SessionTypeId} is not offered.");

        // 1) the start must be on the session type's grid for that day ...
        var grid = await _catalog.ReadGridAsync(request.SessionTypeId, ct);
        if (!grid.Contains(new TimeSpan(start.Hour, start.Minute, 0)) || start.Second != 0)
            throw new StudioException(HttpStatusCode.BadRequest, "That is not a time a session of this type can start.");

        // 2) ... and a trainer must really be free then (the grid says nothing about trainers)
        var day = DateOnly.FromDateTime(start.DateTime);
        var availability = await FindAvailabilityAsync(request.SessionTypeId, day, start, request.StaffId, tz, ct)
            ?? throw new StudioException(HttpStatusCode.Conflict, "No trainer is free at that time.");

        var client = await EnsureClientAsync(userName, request, admin: false, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);
        var booking = await ClaimBookingAsync(key, StudioBooking.AppointmentKind, userName, client.MindbodyClientId!, null, null, start, start + length, ct);
        if (booking.State == StudioBooking.Booked) return ToDto(booking);

        var staffId = availability.Staff!.Id!.Value;
        var locationId = availability.Location!.Id!.Value;

        if (booking.State == StudioBooking.Unknown)
        {
            if (await FindAppointmentAsync(booking.MindbodyClientId!, staffId, start, tz, ct) is { } known)
                return await CompleteAsync(booking, null, known, ct);
        }

        try
        {
            var response = await _gateway.WriteAsync((c, t) => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = c.Token,
                Body = new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId!,
                    LocationId = locationId,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = start,
                    EndDateTime = start + length,
                    ApplyPayment = false,
                    StaffRequested = request.StaffId is not null,
                    SendEmail = false,
                },
            }, c.Options, t), ct);

            var id = response.Appointment?.Id;
            if (id is null) throw new UnknownOutcomeException("The studio did not return the appointment.", new InvalidOperationException());
            return await CompleteAsync(booking, null, id, ct);
        }
        catch (UnknownOutcomeException ex)
        {
            if (await TryFindAppointmentAsync(booking.MindbodyClientId!, staffId, start, tz) is { } found)
                return await CompleteAsync(booking, null, found, CancellationToken.None);
            await MarkUnknownAsync(booking);
            throw _gateway.Translate(ex, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking);
            throw;
        }
    }

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, DateOnly day, DateTimeOffset start, long? staffId, TimeZoneInfo tz, CancellationToken ct)
    {
        var lackedOffset = false;
        var items = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestEndDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestStaffIds = staffId is long s ? [s] : null,
                RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Availabilities, p => p.PaginationResponse?.TotalResults, ct,
            c => lackedOffset |= c.WireTimesLackOffset);

        return items.FirstOrDefault(a =>
            a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is not null
            && (staffId is null || a.Staff.Id == staffId)
            && (a.SessionType?.Id is null || a.SessionType.Id == sessionTypeId)
            && StudioTime.ToSite(a.StartDateTime!.Value, lackedOffset, tz) <= start
            && start <= LastStart(a, lackedOffset, tz));
    }

    private static DateTimeOffset LastStart(Availability a, bool lackedOffset, TimeZoneInfo tz) =>
        StudioTime.ToSite((a.BookableEndDateTime ?? a.EndDateTime)!.Value, lackedOffset, tz);

    // ------------------------------------------------------------------ cancel

    public async Task CancelAsync(string userName, Guid bookingId, string kind, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var ct = budget.Token;

        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId, CancellationToken.None);
        // someone else's booking answers exactly like an unknown one
        if (booking is null || booking.Kind != kind || !string.Equals(booking.OwnerUserName, userName, StringComparison.Ordinal))
            throw new StudioException(HttpStatusCode.NotFound, "Booking not found.");
        if (booking.State == StudioBooking.Cancelled) return;
        if (booking.State != StudioBooking.Booked)
            throw new StudioException(HttpStatusCode.Conflict, "That booking is not confirmed yet; try again shortly.");

        var claim = new StudioBookingCancellation { BookingId = bookingId, State = StudioBookingCancellation.Pending, CreatedUtc = _time.GetUtcNow() };
        if (!await TryClaimAsync(claim))
        {
            var current = await _db.StudioBookingCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.BookingId == bookingId, CancellationToken.None);
            if (current is { State: StudioBookingCancellation.Done }) return; // retried DELETE after a timeout
            if (current is null || current.CreatedUtc > _time.GetUtcNow() - StaleClaim)
                throw new StudioException(HttpStatusCode.Conflict, "That booking is already being cancelled; try again shortly.");
            claim = await _db.StudioBookingCancellations.FirstAsync(c => c.BookingId == bookingId, CancellationToken.None);
            claim.CreatedUtc = _time.GetUtcNow(); // the earlier attempt died: take its claim over
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        try
        {
            if (kind == StudioBooking.ClassKind)
            {
                await _gateway.WriteAsync((c, t) => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = c.Token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.MindbodyClientId,
                        VisitId = booking.VisitId is long v ? checked((int)v) : null,
                        SendEmail = false,
                    },
                }, c.Options, t), ct);
            }
            else
            {
                await _gateway.WriteAsync((c, t) => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = c.Token,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = booking.AppointmentId!.Value,
                        Execute = "cancel",
                        SendEmail = false,
                    },
                }, c.Options, t), ct);
            }
        }
        catch (UnknownOutcomeException ex)
        {
            if (await TryConfirmCancelledAsync(booking) is not true)
            {
                await ReleaseCancelClaimAsync(claim);
                throw _gateway.Translate(ex, ct);
            }
        }
        catch (StudioException)
        {
            await ReleaseCancelClaimAsync(claim);
            throw;
        }

        booking.State = StudioBooking.Cancelled;
        claim.State = StudioBookingCancellation.Done;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Cancelled studio {Kind} booking {BookingId}", kind, bookingId);
    }

    // ------------------------------------------------------------------ studio client

    private async Task<StudioClient> EnsureClientAsync(string userName, StudioClientDetails? details, bool admin, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, CancellationToken.None);
        if (row is { State: StudioClient.Ready, MindbodyClientId: not null }) return row;

        if (admin && row is null)
            throw new StudioException(HttpStatusCode.Conflict, $"{userName} is not a studio client yet; they become one with their first booking.");

        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(HttpStatusCode.NotFound, $"Unknown shopper '{userName}'.");

        var prepared = row is null ? await ValidateNewClientAsync(user, details, ct) : null;

        var claimedNow = false;
        if (row is null)
        {
            row = new StudioClient
            {
                UserName = userName, State = StudioClient.Creating, HomeLocationId = prepared!.HomeLocation,
                CreatedUtc = _time.GetUtcNow(),
            };
            if (await TryClaimAsync(row)) claimedNow = true;
            else row = await _db.StudioClients.FirstAsync(c => c.UserName == userName, CancellationToken.None);
        }

        if (row.State == StudioClient.Ready && row.MindbodyClientId is not null) return row;

        if (!claimedNow)
        {
            // Another call (or an earlier attempt of ours) is creating this client: never call AddClient twice.
            if (await FindClientIdAsync(user, ct) is { } already) return await MarkClientReadyAsync(row, already);
            if (row.State == StudioClient.Creating && row.CreatedUtc > _time.GetUtcNow() - StaleClaim)
                throw new StudioException(HttpStatusCode.Conflict, "Your studio profile is being created; try again shortly.");
            prepared ??= await ValidateNewClientAsync(user, details, ct);
        }

        try
        {
            var response = await _gateway.WriteAsync((c, t) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = c.Token,
                Body = prepared!.Body,
            }, c.Options, t), ct);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new UnknownOutcomeException("The studio did not return the client.", new InvalidOperationException());
            return await MarkClientReadyAsync(row, id);
        }
        catch (UnknownOutcomeException ex)
        {
            if (await TryFindClientIdAsync(user) is { } found) return await MarkClientReadyAsync(row, found);
            row.State = StudioClient.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw _gateway.Translate(ex, ct);
        }
        catch (StudioException)
        {
            if (claimedNow)
            {
                _db.StudioClients.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    private sealed record PreparedClient(AddClientRequest Body, int HomeLocation, string Email, string First, string Last);

    private async Task<PreparedClient> ValidateNewClientAsync(ApplicationUser user, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(HttpStatusCode.BadRequest, "A first booking needs your studio profile details: missing " + string.Join(", ", missing) + ".");

        if (d.BirthDate!.Value > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(HttpStatusCode.BadRequest, "birthDate cannot be in the future.");

        var locations = await _site.LocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(HttpStatusCode.BadRequest, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _site.ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(HttpStatusCode.BadRequest, "referredBy must be one of: " + string.Join(", ", referrals) + ".");

        // The studio may require more than the standard details; anything we cannot supply is named, not guessed.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unsupplied = (await _site.RequiredClientFieldsAsync(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unsupplied.Count > 0)
            throw new StudioException((HttpStatusCode)422, "The studio requires details this app cannot collect: " + string.Join(", ", unsupplied) + ".");

        var email = user.Email ?? user.UserName!;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? email.Split('@')[0] : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();

        var body = new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(d.BirthDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
        };
        return new PreparedClient(body, d.HomeLocationId!.Value, email, first, last);
    }

    private async Task<StudioClient> MarkClientReadyAsync(StudioClient row, string clientId)
    {
        row.MindbodyClientId = clientId;
        row.State = StudioClient.Ready;
        await _db.SaveChangesAsync(CancellationToken.None);
        return row;
    }

    private async Task<string?> FindClientIdAsync(ApplicationUser user, CancellationToken ct)
    {
        var email = user.Email ?? user.UserName!;
        var all = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                RequestSearchText = email, RequestIncludeInactive = false, RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Clients, p => p.PaginationResponse?.TotalResults, ct);
        return all.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> TryFindClientIdAsync(ApplicationUser user)
    {
        try
        {
            using var cts = MindbodyGateway.Budget(CancellationToken.None);
            return await FindClientIdAsync(user, cts.Token);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not settle an unknown client creation yet");
            return null;
        }
    }

    // ------------------------------------------------------------------ claims and reconciliation

    private async Task<StudioBooking> ClaimBookingAsync(string key, string kind, string owner, string clientId, int? classId, long? appointmentId,
        DateTimeOffset start, DateTimeOffset? end, CancellationToken ct)
    {
        var booking = new StudioBooking
        {
            Key = key, BookingId = Guid.NewGuid(), Kind = kind, OwnerUserName = owner, State = StudioBooking.Pending,
            MindbodyClientId = clientId, ClassId = classId, AppointmentId = appointmentId,
            StartUtc = start.ToUniversalTime(), EndUtc = end?.ToUniversalTime(), CreatedUtc = _time.GetUtcNow(),
        };
        if (await TryClaimAsync(booking)) return booking;

        var current = await _db.StudioBookings.FirstAsync(b => b.Key == key, CancellationToken.None);
        switch (current.State)
        {
            case StudioBooking.Booked:
                return current;
            case StudioBooking.Cancelled:
                // booking again after a cancel: the old cancel tombstone goes with the old booking
                var tombstone = await _db.StudioBookingCancellations.FirstOrDefaultAsync(c => c.BookingId == current.BookingId, CancellationToken.None);
                if (tombstone is not null) _db.StudioBookingCancellations.Remove(tombstone);
                current.BookingId = booking.BookingId;
                current.State = StudioBooking.Pending;
                current.VisitId = null;
                current.AppointmentId = null;
                current.MindbodyClientId = clientId;
                current.StartUtc = booking.StartUtc;
                current.EndUtc = booking.EndUtc;
                current.CreatedUtc = booking.CreatedUtc;
                await _db.SaveChangesAsync(CancellationToken.None);
                return current;
            case StudioBooking.Pending when current.CreatedUtc > _time.GetUtcNow() - StaleClaim:
                throw new StudioException(HttpStatusCode.Conflict, "That booking is already in progress; try again shortly.");
            default:
                // Unknown, or a Pending claim whose owner died: treat as unknown and settle it before any new write.
                current.State = StudioBooking.Unknown;
                current.CreatedUtc = _time.GetUtcNow();
                await _db.SaveChangesAsync(CancellationToken.None);
                return current;
        }
    }

    private async Task<bool> TryClaimAsync<T>(T entity) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<StudioBookingDto> CompleteAsync(StudioBooking booking, long? visitId, long? appointmentId, CancellationToken ct)
    {
        booking.State = StudioBooking.Booked;
        booking.VisitId = visitId ?? booking.VisitId;
        booking.AppointmentId = appointmentId ?? booking.AppointmentId;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Booked studio {Kind} {BookingId} for client {ClientId}", booking.Kind, booking.BookingId, booking.MindbodyClientId);
        return ToDto(booking);
    }

    private async Task ReleaseAsync(StudioBooking booking)
    {
        _db.StudioBookings.Remove(booking);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkUnknownAsync(StudioBooking booking)
    {
        booking.State = StudioBooking.Unknown;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Outcome of studio {Kind} booking {BookingId} is unknown; the next attempt settles it first", booking.Kind, booking.BookingId);
    }

    private async Task ReleaseCancelClaimAsync(StudioBookingCancellation claim)
    {
        _db.StudioBookingCancellations.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<long?> FindVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(clientId, classStart, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private async Task<long?> TryFindVisitAsync(string clientId, int classId, DateTimeOffset classStart)
    {
        try
        {
            using var cts = MindbodyGateway.Budget(CancellationToken.None);
            return await FindVisitAsync(clientId, classId, classStart, cts.Token);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not settle an unknown class booking yet");
            return null;
        }
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTimeOffset around, CancellationToken ct) =>
        await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = around.AddDays(-1), RequestEndDate = around.AddDays(1),
                RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Visits, p => p.PaginationResponse?.TotalResults, ct);

    private async Task<long?> FindAppointmentAsync(string clientId, long staffId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var lackedOffset = false;
        var items = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                RequestClientId = clientId, RequestStaffIds = [staffId],
                RequestStartDate = start.AddDays(-1), RequestEndDate = start.AddDays(1),
                RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Appointments, p => p.PaginationResponse?.TotalResults, ct,
            c => lackedOffset |= c.WireTimesLackOffset);

        return items.FirstOrDefault(a => a.StartDateTime is { } s
            && StudioTime.ToSite(s, lackedOffset, tz).UtcDateTime == start.UtcDateTime
            && a.Status != Status.Cancelled && a.Status != Status.LateCancelled)?.Id;
    }

    private async Task<long?> TryFindAppointmentAsync(string clientId, long staffId, DateTimeOffset start, TimeZoneInfo tz)
    {
        try
        {
            using var cts = MindbodyGateway.Budget(CancellationToken.None);
            return await FindAppointmentAsync(clientId, staffId, start, tz, cts.Token);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not settle an unknown appointment booking yet");
            return null;
        }
    }

    /// <summary>True: gone at the studio. False: still booked. Null: could not tell.</summary>
    private async Task<bool?> TryConfirmCancelledAsync(StudioBooking booking)
    {
        try
        {
            using var cts = MindbodyGateway.Budget(CancellationToken.None);
            var ct = cts.Token;
            var start = booking.StartUtc;
            if (booking.Kind == StudioBooking.ClassKind)
            {
                var visits = await ReadScheduleAsync(booking.MindbodyClientId!, start, ct);
                return !visits.Any(v => v.ClassId == booking.ClassId && v.LateCancelled != true);
            }

            var tz = await _site.TimeZoneAsync(ct);
            var items = await _gateway.ReadAllAsync(
                (c, offset, limit, t) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    RequestAppointmentIds = [checked((int)booking.AppointmentId!.Value)],
                    RequestStartDate = start.AddDays(-1), RequestEndDate = start.AddDays(1),
                    RequestLimit = limit, RequestOffset = offset,
                    SiteId = _gateway.SiteId, Authorization = c.Token,
                }, c.Options, t),
                p => p.Appointments, p => p.PaginationResponse?.TotalResults, ct);
            var appt = items.FirstOrDefault(a => a.Id == booking.AppointmentId);
            return appt is null || appt.Status == Status.Cancelled || appt.Status == Status.LateCancelled;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not settle an unknown cancellation yet");
            return null;
        }
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.BookingId, b.Kind, "Booked", b.ClassId, b.AppointmentId, b.StartUtc, b.EndUtc);
}
