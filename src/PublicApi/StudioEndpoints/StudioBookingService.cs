using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Creates and links the shopper's Mindbody client, takes durable claims before
/// writes, records bookings, and reconciles writes whose outcome is unknown.
/// </summary>
public sealed class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(
        CatalogContext db,
        StudioGateway gateway,
        ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<StudioBooking> BookClassAsync(
        string username, StudioClassBookingRequest request, CancellationToken cancellationToken)
    {
        if (request.ClassId <= 0)
        {
            throw new StudioException(400, "classId is required.");
        }

        var client = await EnsureClientAsync(request, username, request.HomeLocationId, cancellationToken);
        var key = StudioIdentity.ClaimKey(username, "class-book", request.ClassId.ToString(CultureInfo.InvariantCulture));
        var (claim, owned) = await ClaimAsync(key, username, "class-book", null, cancellationToken);

        if (!owned)
        {
            var existing = await LoadClaimBookingAsync(claim, cancellationToken);
            if (existing is not null && existing.Status != "Cancelled")
            {
                return existing;
            }

            await ResetClaimAsync(claim, cancellationToken);
        }

        try
        {
            var classInfo = await _gateway.GetClassAsync(request.ClassId, client.ClientId, cancellationToken);
            if (classInfo is null)
            {
                throw new StudioException(404, $"Class {request.ClassId} was not found in the timetable.");
            }

            if (classInfo.MaxCapacity is int max && classInfo.TotalBooked is int booked && booked >= max)
            {
                throw new StudioException(409, "The class is full.");
            }

            if (classInfo.IsAvailable == false)
            {
                throw new StudioException(409, "The shopper cannot book this class.");
            }

            var result = await _gateway.AddClientToClassAsync(client.ClientId, request.ClassId, cancellationToken);
            var timeZone = await _gateway.GetSiteTimeZoneAsync(cancellationToken);
            var booking = NewBooking(username, "class", client.ClientId);
            booking.ClassId = result.ClassId;
            booking.VisitId = result.VisitId;
            booking.StartTime = StudioTime.ToZone(result.StartTime, timeZone);
            booking.EndTime = StudioTime.ToZone(result.EndTime, timeZone);
            booking.LocationId = classInfo.LocationId;

            _db.StudioBookings.Add(booking);
            CompleteClaim(claim, booking.BookingId, result.VisitId);
            await _db.SaveChangesAsync(cancellationToken);
            return booking;
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode == 424)
        {
            var reconciled = await ReconcileClassBookingAsync(claim, client.ClientId, request.ClassId, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }

            await MarkUnknownAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<StudioBooking> BookAppointmentAsync(
        string username, StudioAppointmentBookingRequest request, CancellationToken cancellationToken)
    {
        if (request.SessionTypeId <= 0)
        {
            throw new StudioException(400, "sessionTypeId is required.");
        }

        if (request.StaffId <= 0)
        {
            throw new StudioException(400, "staffId is required.");
        }

        if (request.StartTime == default)
        {
            throw new StudioException(400, "startTime is required.");
        }

        var client = await EnsureClientAsync(
            request, username, request.HomeLocationId ?? request.LocationId, cancellationToken);
        var locationId = request.LocationId ?? client.HomeLocationId;
        var target = string.Join('|',
            request.SessionTypeId.ToString(CultureInfo.InvariantCulture),
            request.StaffId.ToString(CultureInfo.InvariantCulture),
            request.StartTime.UtcTicks.ToString(CultureInfo.InvariantCulture));
        var key = StudioIdentity.ClaimKey(username, "appointment-book", target);
        var reference = StudioIdentity.Reference(key);
        var (claim, owned) = await ClaimAsync(key, username, "appointment-book", reference, cancellationToken);

        if (!owned)
        {
            var existing = await LoadClaimBookingAsync(claim, cancellationToken);
            if (existing is not null && existing.Status != "Cancelled")
            {
                return existing;
            }

            await ResetClaimAsync(claim, cancellationToken);
        }

        try
        {
            var sessionType = (await _gateway.GetSessionTypesAsync(cancellationToken))
                .FirstOrDefault(item => item.Id == request.SessionTypeId);
            if (sessionType is null)
            {
                throw new StudioException(404, $"Session type {request.SessionTypeId} was not found.");
            }

            if (sessionType.Type is not null && sessionType.Type != TypeSessionType.Appointment)
            {
                throw new StudioException(400, $"Session type {request.SessionTypeId} is not an appointment session type.");
            }

            if (sessionType.ResourceRequired == true)
            {
                throw new StudioException(400, $"Session type {request.SessionTypeId} requires a resource to be booked.");
            }

            var (trainers, _) = await _gateway.GetTrainersAsync(cancellationToken);
            var trainer = trainers.FirstOrDefault(item => item.Id == request.StaffId);
            if (trainer is null || trainer.Active == false)
            {
                throw new StudioException(400, $"Staff member {request.StaffId} is not an active trainer at the studio.");
            }

            var location = (await _gateway.GetLocationsAsync(cancellationToken))
                .FirstOrDefault(item => item.Id == locationId);
            if (location is null)
            {
                throw new StudioException(400, $"Location {locationId} was not found at the studio.");
            }

            var timeZone = await _gateway.GetSiteTimeZoneAsync(cancellationToken);
            var localDate = DateOnly.FromDateTime(StudioTime.ToZone(request.StartTime, timeZone).DateTime);
            var slots = await _gateway.GetSlotsAsync(request.SessionTypeId, localDate, localDate, cancellationToken);
            if (!slots.Slots.Any(slot => slot.StartTime.UtcDateTime == request.StartTime.UtcDateTime))
            {
                throw new StudioException(400, "The requested start time is not an allowed start time for this session type.");
            }

            var length = sessionType.DefaultTimeLength is int minutes && minutes > 0 ? minutes : 60;
            var end = request.StartTime.AddMinutes(length);
            var result = await _gateway.AddAppointmentAsync(
                client.ClientId, request.SessionTypeId, request.StaffId, locationId,
                request.StartTime, end, reference, cancellationToken);

            var booking = NewBooking(username, "appointment", client.ClientId);
            booking.SessionTypeId = result.SessionTypeId;
            booking.StaffId = result.StaffId;
            booking.LocationId = result.LocationId;
            booking.AppointmentId = result.AppointmentId;
            booking.StartTime = StudioTime.ToZone(result.StartTime, timeZone);
            booking.EndTime = StudioTime.ToZone(result.EndTime, timeZone);

            _db.StudioBookings.Add(booking);
            CompleteClaim(claim, booking.BookingId, result.AppointmentId);
            await _db.SaveChangesAsync(cancellationToken);
            return booking;
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode == 424)
        {
            var reconciled = await ReconcileAppointmentBookingAsync(
                claim, client.ClientId, request.SessionTypeId, request.StaffId, request.StartTime, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }

            await MarkUnknownAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<StudioBooking> BookClassForShopperAsync(
        string adminUsername, StudioAdminClassBookingRequest request, CancellationToken cancellationToken)
    {
        if (request.ClassId <= 0)
        {
            throw new StudioException(400, "classId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ClientId))
        {
            throw new StudioException(400, "clientId is required.");
        }

        var shopper = await _gateway.GetClientAsync(request.ClientId.Trim(), cancellationToken);
        if (shopper?.Id is null)
        {
            throw new StudioException(404, $"Client {request.ClientId} was not found at the studio.");
        }

        var key = StudioIdentity.ClaimKey(
            adminUsername, "admin-class-book",
            $"{request.ClientId.Trim().ToLowerInvariant()}|{request.ClassId.ToString(CultureInfo.InvariantCulture)}");
        var (claim, owned) = await ClaimAsync(key, adminUsername, "admin-class-book", null, cancellationToken);

        if (!owned)
        {
            var existing = await LoadClaimBookingAsync(claim, cancellationToken);
            if (existing is not null && existing.Status != "Cancelled")
            {
                return existing;
            }

            await ResetClaimAsync(claim, cancellationToken);
        }

        try
        {
            var classInfo = await _gateway.GetClassAsync(request.ClassId, shopper.Id, cancellationToken);
            if (classInfo is null)
            {
                throw new StudioException(404, $"Class {request.ClassId} was not found in the timetable.");
            }

            if (classInfo.MaxCapacity is int max && classInfo.TotalBooked is int booked && booked >= max)
            {
                throw new StudioException(409, "The class is full.");
            }

            if (classInfo.IsAvailable == false)
            {
                throw new StudioException(409, "The shopper cannot book this class.");
            }

            var result = await _gateway.AddClientToClassAsync(shopper.Id, request.ClassId, cancellationToken);
            var timeZone = await _gateway.GetSiteTimeZoneAsync(cancellationToken);
            var owner = await _db.StudioClientLinks
                .AsNoTracking()
                .Where(link => link.ClientId == shopper.Id)
                .Select(link => link.Username)
                .FirstOrDefaultAsync(cancellationToken) ?? adminUsername;
            var booking = NewBooking(owner, "class", shopper.Id);
            booking.ClassId = result.ClassId;
            booking.VisitId = result.VisitId;
            booking.StartTime = StudioTime.ToZone(result.StartTime, timeZone);
            booking.EndTime = StudioTime.ToZone(result.EndTime, timeZone);
            booking.LocationId = classInfo.LocationId;

            _db.StudioBookings.Add(booking);
            CompleteClaim(claim, booking.BookingId, result.VisitId);
            await _db.SaveChangesAsync(cancellationToken);
            return booking;
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode == 424)
        {
            var reconciled = await ReconcileClassBookingAsync(claim, shopper.Id, request.ClassId, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }

            await MarkUnknownAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<StudioBooking> CancelClassAsync(
        string username, string bookingId, CancellationToken cancellationToken)
    {
        var booking = await LoadBookingAsync(username, bookingId, "class", cancellationToken);
        if (booking.Status == "Cancelled")
        {
            return booking;
        }

        var key = StudioIdentity.ClaimKey(username, "cancel-class", bookingId);
        var (claim, owned) = await ClaimAsync(key, username, "cancel-class", null, cancellationToken);
        if (!owned)
        {
            return await ExistingCancellationAsync(claim, booking, cancellationToken);
        }

        try
        {
            await _gateway.CancelClassAsync(booking.ClientId, booking.ClassId!.Value, cancellationToken);
            return await MarkCancelledAsync(booking, claim, cancellationToken);
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            if (await ReconcileClassCancellationAsync(booking, cancellationToken))
            {
                return await MarkCancelledAsync(booking, claim, cancellationToken);
            }

            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode == 424)
        {
            if (await ReconcileClassCancellationAsync(booking, cancellationToken))
            {
                return await MarkCancelledAsync(booking, claim, cancellationToken);
            }

            await MarkUnknownAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<StudioBooking> CancelAppointmentAsync(
        string username, string bookingId, CancellationToken cancellationToken)
    {
        var booking = await LoadBookingAsync(username, bookingId, "appointment", cancellationToken);
        if (booking.Status == "Cancelled")
        {
            return booking;
        }

        var key = StudioIdentity.ClaimKey(username, "cancel-appointment", bookingId);
        var (claim, owned) = await ClaimAsync(key, username, "cancel-appointment", null, cancellationToken);
        if (!owned)
        {
            return await ExistingCancellationAsync(claim, booking, cancellationToken);
        }

        try
        {
            await _gateway.CancelAppointmentAsync(booking.AppointmentId!.Value, cancellationToken);
            return await MarkCancelledAsync(booking, claim, cancellationToken);
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            if (await ReconcileAppointmentCancellationAsync(booking, cancellationToken))
            {
                return await MarkCancelledAsync(booking, claim, cancellationToken);
            }

            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode == 424)
        {
            if (await ReconcileAppointmentCancellationAsync(booking, cancellationToken))
            {
                return await MarkCancelledAsync(booking, claim, cancellationToken);
            }

            await MarkUnknownAsync(claim, cancellationToken);
            throw;
        }
    }

    private async Task<StudioClientInfo> EnsureClientAsync(
        StudioNewClientRequest request,
        string username,
        int? homeLocationId,
        CancellationToken cancellationToken)
    {
        var link = await _db.StudioClientLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Username == username, cancellationToken);
        if (link is not null)
        {
            return new StudioClientInfo
            {
                ClientId = link.ClientId,
                UniqueId = link.UniqueId,
                HomeLocationId = link.HomeLocationId
            };
        }

        if (homeLocationId is null)
        {
            throw new StudioException(400, "homeLocationId is required for the first booking.");
        }

        var locations = await _gateway.GetLocationsAsync(cancellationToken);
        var location = locations.FirstOrDefault(item => item.Id == homeLocationId.Value);
        if (location?.Id is null)
        {
            throw new StudioException(400, $"Location {homeLocationId} was not found at the studio.");
        }

        var firstName = Require(request.FirstName, "firstName");
        var lastName = Require(request.LastName, "lastName");
        var address = Require(request.AddressLine1, "addressLine1");
        var city = Require(request.City, "city");
        var state = Require(request.State, "state");
        var postalCode = Require(request.PostalCode, "postalCode");
        var mobilePhone = Require(request.MobilePhone, "mobilePhone");
        var referredBy = Require(request.ReferredBy, "referredBy");
        if (request.DateOfBirth is null)
        {
            throw new StudioException(400, "dateOfBirth is required for the first booking.");
        }

        var referrals = await _gateway.GetReferralTypesAsync(cancellationToken);
        if (referrals.Count > 0
            && !referrals.Any(item => string.Equals(item, referredBy, StringComparison.OrdinalIgnoreCase)))
        {
            throw new StudioException(400,
                $"referredBy must be one of the studio's referral types: {string.Join(", ", referrals.Take(10))}.");
        }

        var email = !string.IsNullOrWhiteSpace(request.Email)
            ? request.Email.Trim()
            : username.Contains('@') ? username : null;
        var newId = StudioIdentity.NewClientId(username);

        var existing = await _gateway.GetClientAsync(newId, cancellationToken);
        if (existing?.Id is not null)
        {
            return await SaveLinkAsync(username, existing.Id, existing.UniqueId, location.Id.Value, cancellationToken);
        }

        if (email is not null)
        {
            var duplicate = await _gateway.FindClientDuplicateAsync(email, firstName, lastName, cancellationToken);
            if (duplicate?.Id is not null)
            {
                return await SaveLinkAsync(username, duplicate.Id, duplicate.UniqueId, location.Id.Value, cancellationToken);
            }
        }

        var birthDate = request.DateOfBirth is { } dateOfBirth
            ? new DateTimeOffset(dateOfBirth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        var body = new AddClientRequest
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            AddressLine1 = address,
            City = city,
            State = state,
            PostalCode = postalCode,
            BirthDate = birthDate,
            MobilePhone = mobilePhone,
            ReferredBy = referredBy,
            HomeLocation = new Location
            {
                Id = location.Id,
                Name = location.Name,
                Address = location.Address,
                City = location.City,
                StateProvCode = location.StateProvCode,
                PostalCode = location.PostalCode,
                Phone = location.Phone
            }
        };

        try
        {
            var created = await _gateway.AddClientAsync(body, cancellationToken);
            return await SaveLinkAsync(username, created.Id!, created.UniqueId, location.Id.Value, cancellationToken);
        }
        catch (StudioException ex) when (IsDefiniteRejection(ex))
        {
            var raced = await _gateway.GetClientAsync(newId, cancellationToken);
            if (raced?.Id is not null)
            {
                return await SaveLinkAsync(username, raced.Id, raced.UniqueId, location.Id.Value, cancellationToken);
            }

            throw;
        }
    }

    private async Task<StudioClientInfo> SaveLinkAsync(
        string username, string clientId, long? uniqueId, int homeLocationId, CancellationToken cancellationToken)
    {
        var link = new StudioClientLink
        {
            Username = username,
            ClientId = clientId,
            UniqueId = uniqueId,
            HomeLocationId = homeLocationId,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.StudioClientLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.Entry(link).State = EntityState.Detached;
            var existing = await _db.StudioClientLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.Username == username, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new StudioClientInfo
            {
                ClientId = existing.ClientId,
                UniqueId = existing.UniqueId,
                HomeLocationId = existing.HomeLocationId
            };
        }
        catch (InvalidOperationException)
        {
            _db.Entry(link).State = EntityState.Detached;
            var existing = await _db.StudioClientLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.Username == username, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new StudioClientInfo
            {
                ClientId = existing.ClientId,
                UniqueId = existing.UniqueId,
                HomeLocationId = existing.HomeLocationId
            };
        }

        return new StudioClientInfo
        {
            ClientId = link.ClientId,
            UniqueId = link.UniqueId,
            HomeLocationId = link.HomeLocationId
        };
    }

    private async Task<(StudioOperationClaim Claim, bool Owned)> ClaimAsync(
        string key, string username, string operation, string? reference, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await _db.StudioOperationClaims
            .FirstOrDefaultAsync(item => item.ClaimKey == key, cancellationToken);

        if (existing is null)
        {
            var claim = new StudioOperationClaim
            {
                ClaimKey = key,
                Username = username,
                Operation = operation,
                Status = ClaimStatus.InProgress,
                Reference = reference,
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.StudioOperationClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (claim, true);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
            }
            catch (InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
            }

            existing = await _db.StudioOperationClaims
                .FirstOrDefaultAsync(item => item.ClaimKey == key, cancellationToken);
        }

        if (existing is null)
        {
            throw new StudioException(409, "The operation could not be claimed; please retry.");
        }

        if (existing.Status == ClaimStatus.Completed)
        {
            return (existing, false);
        }

        if (existing.Status == ClaimStatus.Unknown || existing.UpdatedAt < now.AddMinutes(-2))
        {
            existing.Status = ClaimStatus.InProgress;
            existing.Username = username;
            existing.Operation = operation;
            existing.Reference ??= reference;
            existing.UpdatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            return (existing, true);
        }

        return (existing, false);
    }

    private async Task ResetClaimAsync(StudioOperationClaim claim, CancellationToken cancellationToken)
    {
        claim.Status = ClaimStatus.InProgress;
        claim.BookingId = null;
        claim.ProviderId = null;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private void CompleteClaim(StudioOperationClaim claim, string bookingId, long? providerId)
    {
        claim.Status = ClaimStatus.Completed;
        claim.BookingId = bookingId;
        claim.ProviderId = providerId;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task ReleaseClaimAsync(StudioOperationClaim claim, CancellationToken cancellationToken)
    {
        if (_db.Entry(claim).State == EntityState.Detached)
        {
            _db.StudioOperationClaims.Attach(claim);
        }

        _db.StudioOperationClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _logger.LogWarning("Could not release claim {ClaimKey}.", claim.ClaimKey);
        }
    }

    private async Task MarkUnknownAsync(StudioOperationClaim claim, CancellationToken cancellationToken)
    {
        claim.Status = ClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _logger.LogWarning("Could not mark claim {ClaimKey} as unknown.", claim.ClaimKey);
        }
    }

    private async Task<StudioBooking?> LoadClaimBookingAsync(
        StudioOperationClaim claim, CancellationToken cancellationToken)
    {
        if (claim.BookingId is null)
        {
            return null;
        }

        return await _db.StudioBookings
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.BookingId == claim.BookingId, cancellationToken);
    }

    private async Task<StudioBooking> ExistingCancellationAsync(
        StudioOperationClaim claim, StudioBooking booking, CancellationToken cancellationToken)
    {
        if (claim.Status == ClaimStatus.Completed)
        {
            var updated = await _db.StudioBookings
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.BookingId == booking.BookingId, cancellationToken);
            return updated ?? booking;
        }

        throw new StudioException(409, "The cancellation is already being processed; please retry shortly.");
    }

    private async Task<StudioBooking> LoadBookingAsync(
        string username, string bookingId, string kind, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bookingId))
        {
            throw new StudioException(400, "bookingId is required.");
        }

        var booking = await _db.StudioBookings
            .FirstOrDefaultAsync(item => item.BookingId == bookingId, cancellationToken);
        if (booking is null
            || !string.Equals(booking.Username, username, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(booking.Kind, kind, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioException(404, $"Booking {bookingId} was not found.");
        }

        return booking;
    }

    private async Task<StudioBooking> MarkCancelledAsync(
        StudioBooking booking, StudioOperationClaim claim, CancellationToken cancellationToken)
    {
        booking.Status = "Cancelled";
        CompleteClaim(claim, booking.BookingId, booking.VisitId ?? booking.AppointmentId);
        await _db.SaveChangesAsync(cancellationToken);
        return booking;
    }

    private async Task<StudioBooking?> ReconcileClassBookingAsync(
        StudioOperationClaim claim, string clientId, int classId, CancellationToken cancellationToken)
    {
        var classInfo = await _gateway.GetClassAsync(classId, clientId, cancellationToken);
        if (classInfo is null || classInfo.IsEnrolled != true)
        {
            return null;
        }

        var existing = await LoadClaimBookingAsync(claim, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var booking = NewBooking(claim.Username, "class", clientId);
        booking.ClassId = classInfo.Id;
        booking.StartTime = classInfo.StartTime;
        booking.EndTime = classInfo.EndTime;
        booking.LocationId = classInfo.LocationId;
        _db.StudioBookings.Add(booking);
        CompleteClaim(claim, booking.BookingId, null);
        await _db.SaveChangesAsync(cancellationToken);
        return booking;
    }

    private async Task<StudioBooking?> ReconcileAppointmentBookingAsync(
        StudioOperationClaim claim,
        string clientId,
        int sessionTypeId,
        long staffId,
        DateTimeOffset start,
        CancellationToken cancellationToken)
    {
        var appointments = await _gateway.GetStaffAppointmentsAsync(
            clientId, start.AddDays(-1), start.AddDays(1), staffId, cancellationToken);
        var appointment = appointments.FirstOrDefault(item =>
            !string.Equals(item.Status?.ToString(), Status.Cancelled.ToString(), StringComparison.OrdinalIgnoreCase)
            && (item.PartnerExternalId == claim.Reference
                || (item.SessionTypeId == sessionTypeId
                    && item.StaffId == staffId
                    && item.StartDateTime is not null
                    && Math.Abs((item.StartDateTime.Value - start).TotalMinutes) < 2)));
        if (appointment?.Id is null)
        {
            return null;
        }

        var existing = await LoadClaimBookingAsync(claim, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var booking = NewBooking(claim.Username, "appointment", clientId);
        booking.SessionTypeId = appointment.SessionTypeId ?? sessionTypeId;
        booking.StaffId = appointment.StaffId ?? staffId;
        booking.LocationId = appointment.LocationId;
        booking.AppointmentId = appointment.Id;
        var timeZone = await _gateway.GetSiteTimeZoneAsync(cancellationToken);
        booking.StartTime = StudioTime.ToZone(appointment.StartDateTime ?? start, timeZone);
        booking.EndTime = StudioTime.ToZone(appointment.EndDateTime ?? start, timeZone);
        _db.StudioBookings.Add(booking);
        CompleteClaim(claim, booking.BookingId, appointment.Id);
        await _db.SaveChangesAsync(cancellationToken);
        return booking;
    }

    private async Task<bool> ReconcileClassCancellationAsync(
        StudioBooking booking, CancellationToken cancellationToken)
    {
        if (booking.ClassId is null)
        {
            return false;
        }

        var classInfo = await _gateway.GetClassAsync(booking.ClassId.Value, booking.ClientId, cancellationToken);
        return classInfo is null || classInfo.IsEnrolled == false;
    }

    private async Task<bool> ReconcileAppointmentCancellationAsync(
        StudioBooking booking, CancellationToken cancellationToken)
    {
        if (booking.AppointmentId is null)
        {
            return false;
        }

        var appointments = await _gateway.GetStaffAppointmentsAsync(
            booking.ClientId, booking.StartTime.AddDays(-1), booking.StartTime.AddDays(1), booking.StaffId,
            cancellationToken);
        var appointment = appointments.FirstOrDefault(item => item.Id == booking.AppointmentId);
        return appointment is null
            || string.Equals(appointment.Status?.ToString(), Status.Cancelled.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(appointment.Status?.ToString(), Status.LateCancelled.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static StudioBooking NewBooking(string username, string kind, string clientId)
        => new()
        {
            BookingId = StudioIdentity.BookingId(),
            Username = username,
            Kind = kind,
            ClientId = clientId,
            Status = "Booked",
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static bool IsDefiniteRejection(StudioException exception)
        => exception.StatusCode is >= 400 and < 500 and not 424;

    private static string Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StudioException(400, $"{name} is required for the first booking.");
        }

        return value.Trim();
    }
}
