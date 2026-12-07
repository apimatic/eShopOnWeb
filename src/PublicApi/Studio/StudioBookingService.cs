using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio use cases: reads from Mindbody, plus the application's own client mapping, booking
/// records and duplicate claims.
/// </summary>
public sealed class StudioBookingService
{
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> SuppliedClientFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode",
        "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation"
    };

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(
        CatalogContext db,
        MindbodyGateway gateway,
        UserManager<ApplicationUser> userManager,
        ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<StudioClassesResponse> GetClassesAsync(
        DateOnly? from,
        DateOnly? to,
        int? locationId,
        CancellationToken ct)
    {
        var zone = await _gateway.GetTimeZoneAsync(ct);
        var today = StudioTime.Today(zone);
        var range = ResolveRange(from, to, today);
        var result = await _gateway.GetClassesAsync(range.From, range.To, locationId, ct);

        return new StudioClassesResponse
        {
            Classes = result.Classes,
            Truncated = result.Truncated,
            TotalResults = result.TotalResults
        };
    }

    public async Task<StudioSlotsResponse> GetSlotsAsync(
        int sessionTypeId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct)
    {
        if (sessionTypeId <= 0)
        {
            throw new StudioApiException(400, "sessionTypeId is required.");
        }

        var zone = await _gateway.GetTimeZoneAsync(ct);
        var today = StudioTime.Today(zone);
        var range = ResolveRange(from, to, today);
        var result = await _gateway.GetSlotsAsync(sessionTypeId, range.From, range.To, ct);

        return new StudioSlotsResponse
        {
            SessionTypeId = sessionTypeId,
            SessionTypeName = result.SessionTypeName,
            Slots = result.Slots,
            Truncated = result.Truncated
        };
    }

    public async Task<StudioTrainersResponse> GetTrainersAsync(CancellationToken ct)
    {
        var result = await _gateway.GetTrainersAsync(ct);
        return new StudioTrainersResponse
        {
            Trainers = result.Trainers,
            Truncated = result.Truncated,
            TotalResults = result.TotalResults
        };
    }

    public async Task<StudioBookingResponse> BookClassAsync(string userKey, ClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId <= 0)
        {
            throw new StudioApiException(400, "classId is required.");
        }

        var zone = await _gateway.GetTimeZoneAsync(ct);
        var mindbodyClass = await _gateway.GetClassAsync(request.ClassId, ct);
        if (mindbodyClass is null)
        {
            throw new StudioApiException(404, $"Class {request.ClassId} was not found.");
        }

        if (mindbodyClass.IsCanceled == true)
        {
            throw new StudioApiException(409, $"Class {request.ClassId} has been cancelled.");
        }

        if (!mindbodyClass.StartDateTime.HasValue || !mindbodyClass.EndDateTime.HasValue)
        {
            throw new StudioApiException(502, "Mindbody did not return the class times.");
        }

        var start = StudioTime.FromProvider(zone, mindbodyClass.StartDateTime.Value);
        var end = StudioTime.FromProvider(zone, mindbodyClass.EndDateTime.Value);
        var client = await ResolveOrCreateClientAsync(userKey, request, ct);

        return await BookClassCoreAsync(
            client,
            request.ClassId,
            start,
            end,
            mindbodyClass.Location?.Id,
            ct);
    }

    public async Task<StudioBookingResponse> BookAppointmentAsync(
        string userKey,
        AppointmentBookingRequest request,
        CancellationToken ct)
    {
        if (request.SessionTypeId <= 0)
        {
            throw new StudioApiException(400, "sessionTypeId is required.");
        }

        if (request.StaffId <= 0)
        {
            throw new StudioApiException(400, "staffId is required.");
        }

        var zone = await _gateway.GetTimeZoneAsync(ct);
        var start = StudioTime.ParseInstant(zone, request.StartTime ?? string.Empty, "startTime");
        var client = await ResolveOrCreateClientAsync(userKey, request, ct);
        var availability = await _gateway.FindAvailabilityAsync(
            request.SessionTypeId,
            request.StaffId,
            start,
            client.HomeLocationId,
            ct);

        if (availability is null)
        {
            throw new StudioApiException(409, "That session time is not available.");
        }

        var end = availability.EndDateTime.HasValue
            ? StudioTime.FromProvider(zone, availability.EndDateTime.Value)
            : start.AddMinutes(30);

        var claimKey = $"{client.Id}|appointment|{request.SessionTypeId}|{request.StaffId}|{start.UtcDateTime:O}";
        var claim = await ClaimAsync(claimKey, ct);
        if (claim is null)
        {
            return await ExistingBookingOrConflictAsync(claimKey, ct);
        }

        try
        {
            Appointment appointment;
            try
            {
                appointment = await _gateway.BookAppointmentAsync(
                    client.MindbodyClientId,
                    client.HomeLocationId,
                    request.SessionTypeId,
                    request.StaffId,
                    start,
                    ct);
            }
            catch (StudioApiException ex) when (ex.StatusCode >= 500)
            {
                var found = await _gateway.FindAppointmentAsync(client.MindbodyClientId, start, ct);
                if (found is null)
                {
                    throw;
                }
                appointment = found;
            }

            var bookingStart = appointment.StartDateTime.HasValue
                ? StudioTime.FromProvider(zone, appointment.StartDateTime.Value)
                : start;
            var bookingEnd = appointment.EndDateTime.HasValue
                ? StudioTime.FromProvider(zone, appointment.EndDateTime.Value)
                : end;

            var booking = new StudioBooking
            {
                StudioClientId = client.Id,
                Kind = StudioBookingKinds.Appointment,
                TargetId = request.SessionTypeId,
                StaffId = request.StaffId,
                LocationId = appointment.LocationId ?? client.HomeLocationId,
                ProviderBookingId = appointment.Id?.ToString() ?? string.Empty,
                StartTime = bookingStart,
                EndTime = bookingEnd,
                Status = StudioBookingStatuses.Booked
            };

            _db.StudioBookings.Add(booking);
            claim.StudioBookingId = booking.Id;
            claim.Status = StudioBookingClaimStatuses.Completed;
            await _db.SaveChangesAsync(ct);
            return ToResponse(booking);
        }
        catch (StudioApiException ex) when (ex.StatusCode >= 500)
        {
            claim.Status = StudioBookingClaimStatuses.Unknown;
            await TrySaveAsync(ct);
            throw new StudioApiException(409, "The appointment booking outcome is unknown; retry shortly.");
        }
        catch
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(string shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper))
        {
            throw new StudioApiException(400, "shopper is required.");
        }

        if (classId <= 0)
        {
            throw new StudioApiException(400, "classId is required.");
        }

        var client = await FindClientAsync(shopper, ct);
        if (client is null)
        {
            throw new StudioApiException(404, $"Shopper '{shopper}' has not booked with the studio before.");
        }

        var zone = await _gateway.GetTimeZoneAsync(ct);
        var mindbodyClass = await _gateway.GetClassAsync(classId, ct);
        if (mindbodyClass is null)
        {
            throw new StudioApiException(404, $"Class {classId} was not found.");
        }

        if (mindbodyClass.IsCanceled == true)
        {
            throw new StudioApiException(409, $"Class {classId} has been cancelled.");
        }

        if (!mindbodyClass.StartDateTime.HasValue || !mindbodyClass.EndDateTime.HasValue)
        {
            throw new StudioApiException(502, "Mindbody did not return the class times.");
        }

        return await BookClassCoreAsync(
            client,
            classId,
            StudioTime.FromProvider(zone, mindbodyClass.StartDateTime.Value),
            StudioTime.FromProvider(zone, mindbodyClass.EndDateTime.Value),
            mindbodyClass.Location?.Id,
            ct);
    }

    public async Task CancelClassAsync(string userKey, string bookingId, CancellationToken ct)
    {
        var booking = await LoadOwnedBookingAsync(userKey, bookingId, StudioBookingKinds.Class, ct);
        if (booking.Status == StudioBookingStatuses.Cancelled)
        {
            return;
        }

        var client = await _db.StudioClients.FindAsync(new object[] { booking.StudioClientId }, ct);
        if (client is null)
        {
            throw new StudioApiException(404, "The shopper's studio client was not found.");
        }

        var claimKey = $"cancel|{booking.Id}";
        var claim = await ClaimAsync(claimKey, ct);
        if (claim is null)
        {
            var existing = await _db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == claimKey, ct);
            if (existing?.Status == StudioBookingClaimStatuses.Completed)
            {
                return;
            }
            throw new StudioApiException(409, "This cancellation is already being processed.");
        }

        try
        {
            try
            {
                await _gateway.CancelClassAsync(client.MindbodyClientId, booking.TargetId, ct);
            }
            catch (StudioApiException)
            {
                var visit = await _gateway.FindClassVisitAsync(booking.TargetId, client.MindbodyClientId, booking.StartTime, ct);
                if (visit is not null)
                {
                    throw;
                }
            }

            booking.Status = StudioBookingStatuses.Cancelled;
            claim.Status = StudioBookingClaimStatuses.Completed;
            claim.StudioBookingId = booking.Id;

            var bookingClaimKey = $"{booking.StudioClientId}|class|{booking.TargetId}";
            var bookingClaim = await _db.StudioBookingClaims.FindAsync(new object[] { bookingClaimKey }, ct);
            if (bookingClaim is not null && !string.Equals(bookingClaim.Id, claim.Id, StringComparison.Ordinal))
            {
                _db.StudioBookingClaims.Remove(bookingClaim);
            }

            await _db.SaveChangesAsync(ct);
        }
        catch (StudioApiException ex) when (ex.StatusCode >= 500)
        {
            claim.Status = StudioBookingClaimStatuses.Unknown;
            await TrySaveAsync(ct);
            throw new StudioApiException(409, "The cancellation outcome is unknown; retry shortly.");
        }
        catch
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    public async Task CancelAppointmentAsync(string userKey, string bookingId, CancellationToken ct)
    {
        var booking = await LoadOwnedBookingAsync(userKey, bookingId, StudioBookingKinds.Appointment, ct);
        if (booking.Status == StudioBookingStatuses.Cancelled)
        {
            return;
        }

        if (!long.TryParse(booking.ProviderBookingId, out var appointmentId))
        {
            throw new StudioApiException(502, "The stored appointment reference is not valid.");
        }

        var client = await _db.StudioClients.FindAsync(new object[] { booking.StudioClientId }, ct);
        if (client is null)
        {
            throw new StudioApiException(404, "The shopper's studio client was not found.");
        }

        var claimKey = $"cancel|{booking.Id}";
        var claim = await ClaimAsync(claimKey, ct);
        if (claim is null)
        {
            var existing = await _db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == claimKey, ct);
            if (existing?.Status == StudioBookingClaimStatuses.Completed)
            {
                return;
            }
            throw new StudioApiException(409, "This cancellation is already being processed.");
        }

        try
        {
            try
            {
                await _gateway.CancelAppointmentAsync(appointmentId, ct);
            }
            catch (StudioApiException)
            {
                var appointment = await _gateway.GetAppointmentAsync(appointmentId, ct)
                    ?? await _gateway.FindAppointmentAsync(client.MindbodyClientId, booking.StartTime, ct);
                if (appointment is not null && appointment.Status != Status.Cancelled)
                {
                    throw;
                }
            }

            booking.Status = StudioBookingStatuses.Cancelled;
            claim.Status = StudioBookingClaimStatuses.Completed;
            claim.StudioBookingId = booking.Id;

            var bookingClaimKey = $"{booking.StudioClientId}|appointment|{booking.TargetId}|{booking.StaffId}|{booking.StartTime.UtcDateTime:O}";
            var bookingClaim = await _db.StudioBookingClaims.FindAsync(new object[] { bookingClaimKey }, ct);
            if (bookingClaim is not null && !string.Equals(bookingClaim.Id, claim.Id, StringComparison.Ordinal))
            {
                _db.StudioBookingClaims.Remove(bookingClaim);
            }

            await _db.SaveChangesAsync(ct);
        }
        catch (StudioApiException ex) when (ex.StatusCode >= 500)
        {
            claim.Status = StudioBookingClaimStatuses.Unknown;
            await TrySaveAsync(ct);
            throw new StudioApiException(409, "The cancellation outcome is unknown; retry shortly.");
        }
        catch
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(
        StudioClient client,
        int classId,
        DateTimeOffset start,
        DateTimeOffset end,
        int? locationId,
        CancellationToken ct)
    {
        var claimKey = $"{client.Id}|class|{classId}";
        var claim = await ClaimAsync(claimKey, ct);
        if (claim is null)
        {
            return await ExistingBookingOrConflictAsync(claimKey, ct);
        }

        try
        {
            AddClientToClassVisit visit;
            try
            {
                visit = await _gateway.BookClassAsync(client.MindbodyClientId, classId, ct);
            }
            catch (StudioApiException ex) when (ex.StatusCode >= 500)
            {
                var found = await _gateway.FindClassVisitAsync(classId, client.MindbodyClientId, start, ct);
                if (found is null)
                {
                    throw;
                }

                visit = new AddClientToClassVisit
                {
                    Id = found.Id,
                    ClassId = found.ClassId,
                    ClientId = found.ClientId,
                    StartDateTime = found.StartDateTime,
                    EndDateTime = found.EndDateTime
                };
            }

            var booking = new StudioBooking
            {
                StudioClientId = client.Id,
                Kind = StudioBookingKinds.Class,
                TargetId = classId,
                LocationId = locationId ?? client.HomeLocationId,
                ProviderBookingId = visit.Id?.ToString() ?? string.Empty,
                StartTime = start,
                EndTime = end,
                Status = StudioBookingStatuses.Booked
            };

            _db.StudioBookings.Add(booking);
            claim.StudioBookingId = booking.Id;
            claim.Status = StudioBookingClaimStatuses.Completed;
            await _db.SaveChangesAsync(ct);
            return ToResponse(booking);
        }
        catch (StudioApiException ex) when (ex.StatusCode >= 500)
        {
            claim.Status = StudioBookingClaimStatuses.Unknown;
            await TrySaveAsync(ct);
            throw new StudioApiException(409, "The class booking outcome is unknown; retry shortly.");
        }
        catch
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    private async Task<StudioClient> ResolveOrCreateClientAsync(
        string userKey,
        ClientDetailsRequest details,
        CancellationToken ct)
    {
        var key = Normalize(userKey);
        var existing = await _db.StudioClients.FindAsync(new object[] { key }, ct);
        if (existing is not null)
        {
            return existing;
        }

        ValidateClientDetails(details);
        var claimKey = $"client|{key}";
        var claim = await ClaimAsync(claimKey, ct);
        if (claim is null)
        {
            var again = await _db.StudioClients.FindAsync(new object[] { key }, ct);
            if (again is not null)
            {
                return again;
            }

            throw new StudioApiException(409, "The studio client for this identity is already being created.");
        }

        try
        {
            existing = await _db.StudioClients.FindAsync(new object[] { key }, ct);
            if (existing is not null)
            {
                await ReleaseClaimAsync(claim, ct);
                return existing;
            }

            var zone = await _gateway.GetTimeZoneAsync(ct);
            var email = await ResolveEmailAsync(userKey);
            var homeLocationId = details.HomeLocationId!.Value;

            var locations = await _gateway.GetLocationsAsync(ct);
            if (!locations.Any(l => l.Id == homeLocationId))
            {
                throw new StudioApiException(400, $"Home location {homeLocationId} was not found.");
            }

            var referralTypes = await _gateway.GetReferralTypesAsync(ct);
            if (!referralTypes.Any(r => string.Equals(r, details.ReferralType, StringComparison.OrdinalIgnoreCase)))
            {
                throw new StudioApiException(400, $"Referral type '{details.ReferralType}' was not found.");
            }

            var requiredFields = await _gateway.GetRequiredClientFieldsAsync(ct);
            var unsupported = requiredFields.FirstOrDefault(f => !SuppliedClientFields.Contains(f));
            if (unsupported is not null)
            {
                throw new StudioApiException(422, $"The studio requires the additional client field '{unsupported}'.");
            }

            var duplicate = await _gateway.FindClientAsync(details.FirstName!, details.LastName!, email, ct);
            string mindbodyClientId;
            if (!string.IsNullOrWhiteSpace(duplicate?.Id))
            {
                mindbodyClientId = duplicate!.Id!;
            }
            else
            {
                var body = new AddClientRequest
                {
                    FirstName = details.FirstName!,
                    LastName = details.LastName!,
                    Email = email,
                    AddressLine1 = details.AddressLine1,
                    City = details.City,
                    State = details.State,
                    PostalCode = details.PostalCode,
                    BirthDate = StudioTime.At(zone, details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue)),
                    MobilePhone = details.MobilePhone,
                    ReferredBy = details.ReferralType,
                    HomeLocation = new Location { Id = homeLocationId },
                    SendScheduleEmails = false,
                    SendAccountEmails = false,
                    SendPromotionalEmails = false
                };

                try
                {
                    var added = await _gateway.AddClientAsync(body, ct);
                    if (string.IsNullOrWhiteSpace(added.Client?.Id))
                    {
                        throw new StudioApiException(502, "Mindbody did not return the new client.");
                    }

                    mindbodyClientId = added.Client.Id;
                }
                catch (StudioApiException ex) when (ex.StatusCode >= 500)
                {
                    var found = await _gateway.FindClientAsync(details.FirstName!, details.LastName!, email, ct);
                    if (string.IsNullOrWhiteSpace(found?.Id))
                    {
                        throw;
                    }

                    mindbodyClientId = found!.Id!;
                }
            }

            var client = new StudioClient
            {
                Id = key,
                MindbodyClientId = mindbodyClientId,
                Email = email,
                HomeLocationId = homeLocationId
            };

            _db.StudioClients.Add(client);
            claim.Status = StudioBookingClaimStatuses.Completed;
            await _db.SaveChangesAsync(ct);
            return client;
        }
        catch
        {
            await ReleaseClaimAsync(claim, ct);
            throw;
        }
    }

    private static void ValidateClientDetails(ClientDetailsRequest details)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(details.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(details.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(details.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(details.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(details.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(details.PostalCode)) missing.Add("postalCode");
        if (!details.BirthDate.HasValue) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(details.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(details.ReferralType)) missing.Add("referralType");
        if (!details.HomeLocationId.HasValue) missing.Add("homeLocationId");

        if (missing.Count > 0)
        {
            throw new StudioApiException(400, $"The first booking requires: {string.Join(", ", missing)}.");
        }
    }

    private async Task<string> ResolveEmailAsync(string userKey)
    {
        if (userKey.Contains('@'))
        {
            return userKey;
        }

        var user = await _userManager.FindByNameAsync(userKey);
        return string.IsNullOrWhiteSpace(user?.Email) ? userKey : user!.Email!;
    }

    private async Task<StudioClient?> FindClientAsync(string shopper, CancellationToken ct)
    {
        var key = Normalize(shopper);
        var client = await _db.StudioClients.FindAsync(new object[] { key }, ct);
        if (client is not null)
        {
            return client;
        }

        var email = shopper.Contains('@') ? shopper : await ResolveEmailAsync(shopper);
        var normalizedEmail = Normalize(email);
        return await _db.StudioClients.FirstOrDefaultAsync(c => c.Id == normalizedEmail, ct);
    }

    private async Task<StudioBooking> LoadOwnedBookingAsync(
        string userKey,
        string bookingId,
        string kind,
        CancellationToken ct)
    {
        var booking = await _db.StudioBookings.FindAsync(new object[] { bookingId }, ct);
        if (booking is null)
        {
            throw new StudioApiException(404, "Booking was not found.");
        }

        if (!string.Equals(booking.StudioClientId, Normalize(userKey), StringComparison.Ordinal))
        {
            throw new StudioApiException(403, "This booking belongs to another shopper.");
        }

        if (!string.Equals(booking.Kind, kind, StringComparison.Ordinal))
        {
            throw new StudioApiException(400, "The booking is not of the requested kind.");
        }

        return booking;
    }

    private async Task<StudioBookingResponse> ExistingBookingOrConflictAsync(string claimKey, CancellationToken ct)
    {
        var existing = await _db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == claimKey, ct);

        if (existing?.StudioBookingId is not null)
        {
            var booking = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == existing.StudioBookingId, ct);
            if (booking is not null && booking.Status != StudioBookingStatuses.Cancelled)
            {
                return ToResponse(booking);
            }
        }

        throw new StudioApiException(409, "This booking is already being processed.");
    }

    private async Task<StudioBookingClaim?> ClaimAsync(string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await _db.StudioBookingClaims.FindAsync(new object[] { key }, ct);
            if (existing is not null)
            {
                if (existing.Status == StudioBookingClaimStatuses.Completed)
                {
                    return null;
                }

                if (DateTimeOffset.UtcNow - existing.CreatedUtc > ClaimTimeout)
                {
                    _db.StudioBookingClaims.Remove(existing);
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                    }
                    catch
                    {
                        _db.Entry(existing).State = EntityState.Detached;
                    }
                    continue;
                }

                return null;
            }

            var claim = new StudioBookingClaim
            {
                Id = key,
                Status = StudioBookingClaimStatuses.Pending,
                CreatedUtc = DateTimeOffset.UtcNow
            };
            _db.StudioBookingClaims.Add(claim);

            try
            {
                await _db.SaveChangesAsync(ct);
                return claim;
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                return null;
            }
            catch (InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                return null;
            }
        }

        return null;
    }

    private async Task ReleaseClaimAsync(StudioBookingClaim claim, CancellationToken ct)
    {
        if (claim.Status != StudioBookingClaimStatuses.Pending)
        {
            return;
        }

        _db.StudioBookingClaims.Remove(claim);
        await TrySaveAsync(ct);
    }

    private async Task TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not persist a studio booking claim update.");
        }
    }

    private static StudioBookingResponse ToResponse(StudioBooking booking)
    {
        return new StudioBookingResponse
        {
            BookingId = booking.Id,
            ProviderBookingId = booking.ProviderBookingId,
            Kind = booking.Kind,
            StartTime = booking.StartTime,
            EndTime = booking.EndTime,
            Status = booking.Status
        };
    }

    private static string Normalize(string value)
    {
        return value.Trim().ToLowerInvariant();
    }

    private static (DateOnly From, DateOnly To) ResolveRange(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var start = from ?? to?.AddDays(-7) ?? today;
        var end = to ?? start.AddDays(7);
        var days = end.DayNumber - start.DayNumber + 1;
        if (days <= 0)
        {
            throw new StudioApiException(400, "'to' must be on or after 'from'.");
        }

        if (days > 366)
        {
            throw new StudioApiException(400, "The date range must be 366 days or fewer.");
        }

        return (start, end);
    }
}
