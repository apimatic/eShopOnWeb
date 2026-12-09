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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record StudioUser(string Id, string UserName, string? Email);

/// <summary>What a shopper gives with their first booking (the studio asks it of every new client).</summary>
public sealed class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public sealed record BookingDto(
    long BookingId, string Kind, int? ClassId, int? SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

/// <summary>Studio bookings: client creation, classes, one-to-one sessions and cancellations.</summary>
public sealed class StudioBookingService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioSite _site;
    private readonly ClaimRunner _claims;
    private readonly StudioSessionTimes _times;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(IServiceScopeFactory scopes, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioSite site, ClaimRunner claims, StudioSessionTimes times, ILogger<StudioBookingService> logger)
    {
        _scopes = scopes;
        _users = users;
        _gateway = gateway;
        _site = site;
        _claims = claims;
        _times = times;
        _logger = logger;
    }

    private MindbodyPublicApi.MindbodyPublicApiClient Api => _gateway.Client;

    // ============================================================== identity

    public async Task<StudioUser> ResolveCallerAsync(string? userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _users.FindByNameAsync(userName);
        if (user == null)
            throw new StudioException(401, "The signed-in user is not known.");
        return ToStudioUser(user);
    }

    public async Task<StudioUser> ResolveShopperAsync(string? shopper)
    {
        if (string.IsNullOrWhiteSpace(shopper))
            throw new StudioException(400, "shopper is required.");
        var user = await _users.FindByEmailAsync(shopper) ?? await _users.FindByNameAsync(shopper);
        if (user == null)
            throw new StudioException(404, "No such shopper.");
        return ToStudioUser(user);
    }

    private static StudioUser ToStudioUser(ApplicationUser user)
    {
        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email
            : (user.UserName != null && user.UserName.Contains('@') ? user.UserName : null);
        return new StudioUser(user.Id, user.UserName ?? string.Empty, email);
    }

    // ============================================================== database helpers

    private async Task<T> Db<T>(Func<CatalogContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    private Task<StudioClient?> FindClientAsync(string userId)
        => Db(db => db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId));

    private async Task SaveBookingAsync(StudioBooking booking)
    {
        await Db(async db =>
        {
            if (await db.StudioBookings.AnyAsync(b => b.BookingKey == booking.BookingKey))
                return 0;
            db.StudioBookings.Add(booking);
            try { return await db.SaveChangesAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // a concurrent identical record is the same result
                if (await db.StudioBookings.AsNoTracking().AnyAsync(b => b.BookingKey == booking.BookingKey)) return 0;
                throw;
            }
        });
    }

    private BookingDto ToDto(StudioBooking b, TimeZoneInfo tz) => new(
        b.MindbodyId, b.Kind, b.ClassId, b.SessionTypeId,
        StudioSite.ToSite(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc)), tz),
        StudioSite.ToSite(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc, DateTimeKind.Utc)), tz));

    // ============================================================== the studio client

    public async Task<StudioClient> EnsureClientAsync(StudioUser user, int? homeLocationId, StudioProfile? profile,
        CancellationToken ct)
    {
        var existing = await FindClientAsync(user.Id);
        if (existing != null) return existing;

        // Everything the studio asks of a new client is checked before any provider call.
        var input = await ValidateNewClientAsync(user, homeLocationId, profile, ct);

        var created = await _claims.RunAsync<StudioClient>(
            $"client:{user.Id}",
            lookup: () => FindClientAsync(user.Id),
            reconcile: async token => await FindMindbodyClientByEmailAsync(user, input.HomeLocationId, token),
            write: async token =>
            {
                try
                {
                    var response = await _gateway.WriteAsync(auth => Api.ClientApi.AddClient(
                        new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = input.Body,
                        }, cancellationToken: token), token);

                    var id = response.Client?.Id;
                    if (string.IsNullOrEmpty(id))
                        throw new UnknownOutcomeException("AddClient returned no client.");
                    // PartialSuccess still means the client exists: never call AddClient again for it.
                    return new StudioClient { UserId = user.Id, MindbodyClientId = id, HomeLocationId = input.HomeLocationId };
                }
                catch (ApiException<MindbodyPublicApi.Core.ErrorResponse.RawError> ex) when ((int)ex.StatusCode == 400)
                {
                    // The studio may already hold this client (earlier attempt, another instance, the studio itself).
                    var found = await FindMindbodyClientByEmailAsync(user, input.HomeLocationId, token);
                    if (found != null) return found;
                    throw;
                }
            },
            persist: async client =>
            {
                client.CreatedUtc = _site.UtcNow.UtcDateTime;
                await Db(async db =>
                {
                    if (await db.StudioClients.AnyAsync(c => c.UserId == client.UserId)) return 0;
                    db.StudioClients.Add(client);
                    return await db.SaveChangesAsync(CancellationToken.None);
                });
                _logger.LogInformation("Studio client created for user {UserId}", user.Id);
            },
            ct);
        return created;
    }

    private async Task<StudioClient?> FindMindbodyClientByEmailAsync(StudioUser user, int homeLocationId, CancellationToken ct)
    {
        var (clients, _) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.ClientWithSuspensionInfo>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => Api.ClientApi.GetClients(
                new MindbodyPublicApi.Requests.ClientApi.GetClientsOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth, RequestSearchText = user.Email,
                    RequestIncludeInactive = true, RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Clients, r.PaginationResponse);
        }, ct);

        var match = clients.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id)
            && string.Equals(c.Email, user.Email, StringComparison.OrdinalIgnoreCase));
        if (match == null) return null;
        return new StudioClient { UserId = user.Id, MindbodyClientId = match.Id!, HomeLocationId = match.HomeLocation?.Id ?? homeLocationId };
    }

    private sealed record NewClientInput(int HomeLocationId, MindbodyPublicApi.Models.AddClientRequest Body);

    private async Task<NewClientInput> ValidateNewClientAsync(StudioUser user, int? homeLocationId, StudioProfile? p,
        CancellationToken ct)
    {
        if (homeLocationId == null)
            throw new StudioException(400, "homeLocationId is required with your first booking.");
        if (p == null)
            throw new StudioException(400, "profile is required with your first booking.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(422, "Your account has no e-mail address, which the studio needs.");

        string Need(string? value, string name) =>
            string.IsNullOrWhiteSpace(value) ? throw new StudioException(400, $"profile.{name} is required with your first booking.") : value.Trim();

        var first = Need(p.FirstName, "firstName");
        var last = Need(p.LastName, "lastName");
        var address = Need(p.AddressLine1, "addressLine1");
        var city = Need(p.City, "city");
        var state = Need(p.State, "state");
        var postal = Need(p.PostalCode, "postalCode");
        var birth = Need(p.BirthDate, "birthDate");
        var mobile = Need(p.MobilePhone, "mobilePhone");
        var referred = Need(p.ReferredBy, "referredBy");

        if (!DateOnly.TryParseExact(birth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob)
            || dob.Year < 1900)
            throw new StudioException(400, "profile.birthDate must be a date as yyyy-MM-dd.");
        var tz = await _site.TimeZoneAsync(ct);
        if (dob > _site.Today(tz))
            throw new StudioException(400, "profile.birthDate cannot be in the future.");
        if (mobile.Count(char.IsDigit) is < 7 or > 15)
            throw new StudioException(400, "profile.mobilePhone is not a valid phone number.");

        var locations = await _site.LocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == homeLocationId);
        if (location == null)
            throw new StudioException(400, $"homeLocationId {homeLocationId} is not a studio location.");

        var referrals = await _site.ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, referred, StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, $"profile.referredBy must be one of: {string.Join(", ", referrals)}.");

        var body = new MindbodyPublicApi.Models.AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = user.Email,
            AddressLine1 = address,
            City = city,
            State = state,
            PostalCode = postal,
            BirthDate = StudioSite.FromWall(dob.ToDateTime(TimeOnly.MinValue), tz),
            MobilePhone = mobile,
            ReferredBy = referral,
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = location.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
        return new NewClientInput(location.Id!.Value, body);
    }

    // ============================================================== classes

    /// <summary>The class, when it is one the app offers; the same rule the class list uses.</summary>
    private async Task<(MindbodyPublicApi.Models.Class Class, DateTimeOffset Start, DateTimeOffset End)?> FindOfferedClassAsync(
        int classId, string? clientId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = _site.Today(tz);
        var (classes, _) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Class>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => Api.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth,
                    RequestClassIds = [classId],
                    RequestStartDateTime = StudioSite.DayParam(today, tz),
                    RequestEndDateTime = StudioSite.DayParam(today.AddDays(120), tz),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClientId = clientId,
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var now = _site.UtcNow;
        foreach (var c in classes.Where(c => c.Id == classId && c.StartDateTime != null && c.EndDateTime != null))
        {
            var start = StudioSite.FromProvider(c.StartDateTime!.Value, tz);
            var end = StudioSite.FromProvider(c.EndDateTime!.Value, tz);
            if (StudioSite.IsOffered(c, end, now)) return (c, start, end);
        }
        return null;
    }

    public async Task<BookingDto> BookClassAsync(StudioUser user, int classId, int? homeLocationId, StudioProfile? profile,
        CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);

        var already = await FindActiveClassBookingAsync(user.Id, classId);
        if (already != null) return ToDto(already, tz);

        if (await FindOfferedClassAsync(classId, null, tz, ct) == null)
            throw new StudioException(404, "That class is not available for booking.");

        var client = await EnsureClientAsync(user, homeLocationId, profile, ct);

        var booking = await _claims.RunAsync<StudioBooking>(
            $"class:{user.Id}:{classId}",
            lookup: () => FindActiveClassBookingAsync(user.Id, classId),
            reconcile: async token =>
            {
                var offered = await FindOfferedClassAsync(classId, null, tz, token);
                var visit = await FindVisitAsync(client.MindbodyClientId, classId, offered?.Start ?? _site.UtcNow, token);
                return visit == null ? null : NewClassBooking(user, client, classId, visit.Id!.Value,
                    offered?.Start ?? _site.UtcNow, offered?.End ?? _site.UtcNow);
            },
            write: async token =>
            {
                // Not by the client's own IsAvailable: for a client without a pricing option it only says "payment
                // required", which the studio staff user's unpaid-reservation permission covers. Mindbody itself
                // refuses a double booking or a full class, and that reason goes back as a 4xx.
                var offered = await FindOfferedClassAsync(classId, null, tz, token);
                if (offered == null)
                    throw new StudioException(404, "That class is not available for booking.");

                var response = await _gateway.WriteAsync(auth => Api.ClassApi.AddClientToClass(
                    new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new MindbodyPublicApi.Models.AddClientToClassRequest
                        {
                            ClientId = client.MindbodyClientId,
                            ClassId = classId,
                            SendEmail = false,
                        },
                    }, cancellationToken: token), token);

                var visit = response.Visit;
                if (visit?.Id == null)
                    throw new UnknownOutcomeException("AddClientToClass returned no visit.");
                if (visit.WaitlistEntryId != null)
                    throw new StudioException(422, "The class is full; you were not booked.");
                return NewClassBooking(user, client, classId, visit.Id.Value, offered.Value.Start, offered.Value.End);
            },
            persist: async b =>
            {
                await SaveBookingAsync(b);
                _logger.LogInformation("Class {ClassId} booked for user {UserId} as {BookingId}", classId, user.Id, b.MindbodyId);
            },
            ct);
        return ToDto(booking, tz);
    }

    private static StudioBooking NewClassBooking(StudioUser user, StudioClient client, int classId, long visitId,
        DateTimeOffset start, DateTimeOffset end) => new()
    {
        BookingKey = StudioBooking.MakeKey(StudioBooking.ClassKind, visitId),
        Kind = StudioBooking.ClassKind,
        MindbodyId = visitId,
        UserId = user.Id,
        MindbodyClientId = client.MindbodyClientId,
        ClassId = classId,
        StartUtc = start.UtcDateTime,
        EndUtc = end.UtcDateTime,
    };

    private Task<StudioBooking?> FindActiveClassBookingAsync(string userId, int classId)
        => Db(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.UserId == userId && b.Kind == StudioBooking.ClassKind && b.ClassId == classId && b.CancelledUtc == null));

    /// <summary>The client's live visit in a class, if the studio holds one.</summary>
    private async Task<MindbodyPublicApi.Models.Visit?> FindVisitAsync(string clientId, int classId, DateTimeOffset around,
        CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);
        var day = DateOnly.FromDateTime(StudioSite.ToSite(around, tz).DateTime);
        var (visits, _) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Visit>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => Api.ClientApi.GetClientVisits(
                new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth, RequestClientId = clientId,
                    RequestStartDate = StudioSite.DayParam(day.AddDays(-1), tz),
                    RequestEndDate = StudioSite.DayParam(day.AddDays(1), tz),
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse);
        }, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.Id != null && !IsCancelledVisit(v));
    }

    private static bool IsCancelledVisit(MindbodyPublicApi.Models.Visit v)
        => v.LateCancelled == true
           || (v.AppointmentStatus?.ToString() ?? string.Empty).Contains("Cancel", StringComparison.OrdinalIgnoreCase);

    // ============================================================== appointments

    public async Task<BookingDto> BookAppointmentAsync(StudioUser user, int sessionTypeId, string? startText,
        int? locationId, long? staffId, int? homeLocationId, StudioProfile? profile, CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);

        if (string.IsNullOrWhiteSpace(startText) || !StudioSite.HasOffset(startText)
            || !DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var requested))
            throw new StudioException(400, "startTime must be an ISO-8601 date-time with a UTC offset.");
        var start = StudioSite.ToSite(requested, tz);
        if (start <= _site.UtcNow)
            throw new StudioException(422, "startTime is in the past.");
        var startUtc = TruncateSeconds(start.UtcDateTime);

        var sessionType = (await _site.SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId)
            ?? throw new StudioException(404, "That session type is not offered.");
        var length = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60;
        var end = start.AddMinutes(length);

        var already = await FindActiveAppointmentAsync(user.Id, sessionTypeId, startUtc);
        if (already != null) return ToDto(already, tz);

        // The time must be one the session type starts at, and a trainer must be free then.
        var grid = await _times.StartTimesAsync(sessionTypeId, ct);
        if (!grid.Contains(start.TimeOfDay) || start.Second != 0)
            throw new StudioException(422, "That is not a start time for this session type.");
        var availability = await FindAvailabilityAsync(sessionTypeId, start, locationId, staffId, tz, ct);
        if (availability == null)
            throw new StudioException(422, "No trainer is free at that time.");

        var client = await EnsureClientAsync(user, homeLocationId, profile, ct);
        var chosenStaff = availability.Staff!.Id!.Value;
        var chosenLocation = availability.Location!.Id!.Value;

        var booking = await _claims.RunAsync<StudioBooking>(
            $"appt:{user.Id}:{sessionTypeId}:{startUtc:yyyyMMddTHHmmss}",
            lookup: () => FindActiveAppointmentAsync(user.Id, sessionTypeId, startUtc),
            reconcile: async token =>
            {
                var found = await FindAppointmentAsync(client.MindbodyClientId, sessionTypeId, start, tz, token);
                return found == null ? null : NewAppointmentBooking(user, client, sessionTypeId, found.Id!.Value, start, end);
            },
            write: async token =>
            {
                var current = await FindAvailabilityAsync(sessionTypeId, start, locationId, staffId, tz, token);
                if (current == null)
                    throw new StudioException(422, "No trainer is free at that time.");

                var response = await _gateway.WriteAsync(auth => Api.AppointmentApi.AddAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new MindbodyPublicApi.Models.AddAppointmentRequest
                        {
                            ClientId = client.MindbodyClientId,
                            LocationId = current.Location!.Id!.Value,
                            SessionTypeId = sessionTypeId,
                            StaffId = current.Staff!.Id!.Value,
                            StartDateTime = start,
                            EndDateTime = end,
                            SendEmail = false,
                        },
                    }, cancellationToken: token), token);

                var id = response.Appointment?.Id;
                if (id == null)
                    throw new UnknownOutcomeException("AddAppointment returned no appointment.");
                return NewAppointmentBooking(user, client, sessionTypeId, id.Value, start, end);
            },
            persist: async b =>
            {
                await SaveBookingAsync(b);
                _logger.LogInformation("Session type {SessionTypeId} booked for user {UserId} as {BookingId} (staff {Staff}, location {Location})",
                    sessionTypeId, user.Id, b.MindbodyId, chosenStaff, chosenLocation);
            },
            ct);
        return ToDto(booking, tz);
    }

    private static DateTime TruncateSeconds(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static StudioBooking NewAppointmentBooking(StudioUser user, StudioClient client, int sessionTypeId, long id,
        DateTimeOffset start, DateTimeOffset end) => new()
    {
        BookingKey = StudioBooking.MakeKey(StudioBooking.AppointmentKind, id),
        Kind = StudioBooking.AppointmentKind,
        MindbodyId = id,
        UserId = user.Id,
        MindbodyClientId = client.MindbodyClientId,
        SessionTypeId = sessionTypeId,
        StartUtc = TruncateSeconds(start.UtcDateTime),
        EndUtc = TruncateSeconds(end.UtcDateTime),
    };

    private Task<StudioBooking?> FindActiveAppointmentAsync(string userId, int sessionTypeId, DateTime startUtc)
        => Db(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.UserId == userId && b.Kind == StudioBooking.AppointmentKind && b.SessionTypeId == sessionTypeId
            && b.StartUtc == startUtc && b.CancelledUtc == null));

    private async Task<MindbodyPublicApi.Models.Availability?> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset start,
        int? locationId, long? staffId, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, complete) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Availability>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => Api.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioSite.DayParam(day, tz),
                    RequestEndDate = StudioSite.DayParam(day, tz),
                    RequestLocationIds = locationId == null ? null : [locationId.Value],
                    RequestStaffIds = staffId == null ? null : [staffId.Value],
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

        var match = items.FirstOrDefault(a =>
            a.StartDateTime != null && a.Staff?.Id != null && a.Location?.Id != null
            && (staffId == null || a.Staff.Id == staffId) && (locationId == null || a.Location.Id == locationId)
            && StudioSite.FromProvider(a.StartDateTime.Value, tz) <= start
            && start <= StudioSite.FromProvider(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, tz));
        if (match == null && !complete)
            throw new StudioException(503, "The studio's availability could not be read completely, please retry.");
        return match;
    }

    private async Task<MindbodyPublicApi.Models.Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId,
        DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Appointment>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => Api.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth, RequestClientId = clientId,
                    RequestStartDate = StudioSite.DayParam(day, tz), RequestEndDate = StudioSite.DayParam(day, tz),
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse);
        }, ct);

        return items.FirstOrDefault(a => a.Id != null && a.SessionTypeId == sessionTypeId && a.StartDateTime != null
            && StudioSite.FromProvider(a.StartDateTime.Value, tz) == start && !IsCancelledAppointment(a));
    }

    private static bool IsCancelledAppointment(MindbodyPublicApi.Models.Appointment a)
        => (a.Status?.ToString() ?? string.Empty).Contains("Cancel", StringComparison.OrdinalIgnoreCase);

    // ============================================================== cancel

    public Task CancelClassAsync(StudioUser user, long bookingId, CancellationToken ct)
        => CancelAsync(user, StudioBooking.ClassKind, bookingId, ct);

    public Task CancelAppointmentAsync(StudioUser user, long bookingId, CancellationToken ct)
        => CancelAsync(user, StudioBooking.AppointmentKind, bookingId, ct);

    private async Task CancelAsync(StudioUser user, string kind, long bookingId, CancellationToken ct)
    {
        var key = StudioBooking.MakeKey(kind, bookingId);
        // Only this user's own bookings exist for them; someone else's id looks the same as an unknown one.
        var row = await Db(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key && b.UserId == user.Id));
        if (row == null)
            throw new StudioException(404, "Booking not found.");
        if (row.CancelledUtc != null)
            return; // a retried cancel is the same success

        var tz = await _site.TimeZoneAsync(ct);
        await _claims.RunAsync<StudioBooking>(
            $"cancel:{key}",
            lookup: () => Db(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key && b.CancelledUtc != null)),
            reconcile: async token =>
            {
                bool gone;
                if (kind == StudioBooking.ClassKind)
                {
                    var visit = await FindVisitAsync(row.MindbodyClientId, row.ClassId!.Value,
                        new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), token);
                    gone = visit == null || visit.Id != bookingId;
                }
                else
                {
                    var start = StudioSite.ToSite(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz);
                    var appt = await FindAppointmentAsync(row.MindbodyClientId, row.SessionTypeId!.Value, start, tz, token);
                    gone = appt == null;
                }
                return gone ? row : null;
            },
            write: async token =>
            {
                if (kind == StudioBooking.ClassKind)
                {
                    await _gateway.WriteAsync(auth => Api.ClassApi.RemoveClientFromClass(
                        new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = new MindbodyPublicApi.Models.RemoveClientFromClassRequest
                            {
                                ClassId = row.ClassId!.Value,
                                ClientId = row.MindbodyClientId,
                                VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                                SendEmail = false,
                            },
                        }, cancellationToken: token), token);
                }
                else
                {
                    await _gateway.WriteAsync(auth => Api.AppointmentApi.UpdateAppointment(
                        new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                        {
                            SiteId = _gateway.SiteId,
                            Authorization = auth,
                            Body = new MindbodyPublicApi.Models.UpdateAppointmentRequest
                            {
                                AppointmentId = bookingId,
                                Execute = "cancel",
                                SendEmail = false,
                            },
                        }, cancellationToken: token), token);
                }
                return row;
            },
            persist: async _ =>
            {
                await Db(async db =>
                {
                    var current = await db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key);
                    if (current != null && current.CancelledUtc == null)
                        current.CancelledUtc = _site.UtcNow.UtcDateTime;

                    // free the booking's own claim so the shopper can book again later
                    var bookClaim = kind == StudioBooking.ClassKind
                        ? $"class:{row.UserId}:{row.ClassId}"
                        : $"appt:{row.UserId}:{row.SessionTypeId}:{TruncateSeconds(row.StartUtc):yyyyMMddTHHmmss}";
                    var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == bookClaim);
                    if (claim != null) db.StudioClaims.Remove(claim);
                    return await db.SaveChangesAsync(CancellationToken.None);
                });
                _logger.LogInformation("Booking {Key} cancelled for user {UserId}", key, user.Id);
            },
            ct);
    }

    // ============================================================== staff

    public async Task<StudioUser> RequireStudioClientAsync(string? shopper)
    {
        var user = await ResolveShopperAsync(shopper);
        if (await FindClientAsync(user.Id) == null)
            throw new StudioException(422, "That shopper has not made a first booking yet, so the studio has no client for them.");
        return user;
    }

    /// <summary>Home location and client id of a shopper who is already a studio client.</summary>
    public async Task<string?> ClientIdOfAsync(string userId) => (await FindClientAsync(userId))?.MindbodyClientId;
}
