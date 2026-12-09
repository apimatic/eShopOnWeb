using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;
using MbReq = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed class StudioService
{
    private const int MaxRangeDays = 366;

    private readonly MindbodyGateway _mb;
    private readonly StudioClaimStore _claims;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioClaimStore claims, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _claims = claims;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---- time -------------------------------------------------------------------------------------------
    // Mindbody returns site-local wall-clock times without an offset; the SDK labels them +00:00. The clock value is
    // the site's local time, so the real offset is the site zone's offset at that wall time.

    private static DateTime Wall(DateTimeOffset? value) => DateTime.SpecifyKind(value!.Value.DateTime, DateTimeKind.Unspecified);

    private static DateTimeOffset AtSiteOffset(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTime NowWall(TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone), DateTimeKind.Unspecified);

    /// <summary>A value whose UTC text carries the given wall-clock date and time (how the SDK writes dates).</summary>
    private static DateTimeOffset AsWallLiteral(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static string Norm(string userName) => userName.Trim().ToLowerInvariant();

    // ---- 1. classes -------------------------------------------------------------------------------------

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var now = NowWall(zone);
        var today = DateOnly.FromDateTime(now);
        var start = from ?? today;
        var end = to ?? start.AddDays(7);
        ValidateRange(start, end);

        // Not asked per client: a client-specific IsAvailable turns false for 'payment required', but the studio staff
        // login books unpaid, so every class that is open, not full and not over can be attended.
        var (classes, complete) = await GetClassesAsync(start, end, null, null, hideCanceled: true, ct);
        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c, now, requireAvailable: true)) continue;
            var wall = Wall(c.StartDateTime);
            var day = DateOnly.FromDateTime(wall);
            if (day < start || day > end) continue;
            result.Add(ToDto(c, zone));
        }

        return new StudioClassListResponse(result.OrderBy(c => c.StartTime).ToList(), complete);
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays) throw StudioException.BadRequest($"The range may not exceed {MaxRangeDays} days.");
    }

    private static bool IsAttendable(Mb.Class c, DateTime nowWall, bool requireAvailable)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (requireAvailable && c.IsAvailable == false) return false;
        if (Wall(c.StartDateTime) <= nowWall) return false;
        return SpotsLeft(c) is null or > 0;
    }

    private static int? SpotsLeft(Mb.Class c)
    {
        if (c.WebCapacity is { } web && web > 0) return Math.Max(0, web - (c.WebBooked ?? 0));
        if (c.MaxCapacity is { } max) return Math.Max(0, max - (c.TotalBooked ?? 0));
        return null;
    }

    private static StudioClassDto ToDto(Mb.Class c, TimeZoneInfo zone) => new(
        c.Id!.Value, c.ClassDescription?.Name,
        AtSiteOffset(Wall(c.StartDateTime), zone), AtSiteOffset(Wall(c.EndDateTime), zone),
        c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, SpotsLeft(c));

    private async Task<(List<Mb.Class> Items, bool Complete)> GetClassesAsync(
        DateOnly from, DateOnly to, string? clientId, IReadOnlyList<int>? classIds, bool hideCanceled, CancellationToken ct)
    {
        return await _mb.PageAsync<Mb.Class>(async (offset, token) =>
        {
            var r = await _mb.RunAsync("GetClasses", false, (t, o) => _mb.Client.ClassApi.GetClasses(
                new MbReq.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestStartDateTime = AsWallLiteral(from.ToDateTime(TimeOnly.MinValue)),
                    // The API reads the end as midnight, so ask up to the start of the next day to include all of 'to'.
                    RequestEndDateTime = AsWallLiteral(to.AddDays(1).ToDateTime(TimeOnly.MinValue)),
                    RequestHideCanceledClasses = hideCanceled ? true : null,
                    RequestSchedulingWindow = true,
                    RequestClientId = clientId,
                    RequestClassIds = classIds,
                    RequestLimit = MindbodyGateway.PageSize,
                    RequestOffset = offset
                }, o, token), token);
            return ((IReadOnlyList<Mb.Class>)(r.Classes ?? []), r.PaginationResponse?.TotalResults);
        }, ct);
    }

    // ---- 2. session times -------------------------------------------------------------------------------

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var sessionType = await GetAppointmentTypeAsync(sessionTypeId, ct);
        var length = sessionType.DefaultTimeLength;
        if (length is null or <= 0) throw StudioException.Unprocessable("This session type has no default length, so its times cannot be listed.");

        var zone = await _mb.GetSiteZoneAsync(ct);
        var response = await _mb.RunAsync("GetActiveSessionTimes", false, (t, o) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new MbReq.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId]
            }, o, ct), ct);

        var times = response.SessionTypeActiveSessionTimes?
            .Where(s => s.SessionTypeId == sessionTypeId)
            .SelectMany(s => s.ActiveSessionTimes ?? [])
            .Select(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var parsed) ? parsed : (TimeOnly?)null)
            .Where(s => s != null).Select(s => s!.Value).Distinct().OrderBy(s => s).ToList() ?? [];

        var now = NowWall(zone);
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var startWall = day.ToDateTime(time);
                if (startWall <= now) continue;
                var endWall = startWall.AddMinutes(length.Value);
                slots.Add(new StudioSlotDto(sessionTypeId, AtSiteOffset(startWall, zone), AtSiteOffset(endWall, zone)));
            }
        }

        return new StudioSlotListResponse(slots);
    }

    private async Task<Mb.SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type == null) throw StudioException.NotFound($"There is no session type {sessionTypeId}.");
        if (type.Type is null || !type.Type.Is("Appointment")) throw StudioException.BadRequest("That is not a one-to-one session type.");
        return type;
    }

    // ---- studio client (created once per eShop identity) ------------------------------------------------

    public async Task<string> EnsureClientAsync(string userName, StudioProfile? profile, CancellationToken ct)
    {
        var key = Norm(userName);
        var link = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserKey == key, ct);
        if (link != null) return link.MindbodyClientId;

        if (profile == null)
        {
            throw StudioException.BadRequest("A first booking needs the studio profile: firstName, lastName, addressLine1, city, state, postalCode, birthDate, mobilePhone, referralSource and homeLocationId.");
        }

        var user = await _users.FindByNameAsync(userName) ?? throw StudioException.NotFound("There is no such shopper.");
        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : userName.Contains('@') ? userName : null;
        if (email == null) throw StudioException.Unprocessable("The shopper has no e-mail address to register with the studio.");
        var referral = await ValidateProfileAsync(profile, ct);

        var clientId = await _claims.RunOnceAsync($"client:{key}", async token =>
        {
            var existing = await FindClientByEmailAsync(email, profile, token);
            if (existing != null) return existing;
            try
            {
                var response = await _mb.RunAsync("AddClient", true, (t, o) => _mb.Client.ClientApi.AddClient(
                    new MbReq.ClientApi.AddClientOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = t,
                        Body = new Mb.AddClientRequest
                        {
                            FirstName = profile.FirstName!.Trim(),
                            LastName = profile.LastName!.Trim(),
                            Email = email,
                            AddressLine1 = profile.AddressLine1!.Trim(),
                            City = profile.City!.Trim(),
                            State = profile.State!.Trim(),
                            PostalCode = profile.PostalCode!.Trim(),
                            BirthDate = AsWallLiteral(profile.BirthDate!.Value.ToDateTime(TimeOnly.MinValue)),
                            MobilePhone = profile.MobilePhone!.Trim(),
                            ReferredBy = referral,
                            HomeLocation = new Mb.Location { Id = profile.HomeLocationId },
                            SendAccountEmails = false,
                            SendPromotionalEmails = false,
                            SendScheduleEmails = false
                        }
                    }, o, token), token);
                return response.Client?.Id ?? throw new StudioException(502, "The studio did not return the new client.");
            }
            catch (StudioOutcomeUnknownException)
            {
                var found = await FindClientByEmailAsync(email, profile, token);
                if (found != null) return found;
                throw;
            }
        }, ct);

        await SaveLinkAsync(key, clientId);
        return clientId;
    }

    private async Task<string?> FindClientByEmailAsync(string email, StudioProfile profile, CancellationToken ct)
    {
        var r = await _mb.RunAsync("GetClientDuplicates", false, (t, o) => _mb.Client.ClientApi.GetClientDuplicates(
            new MbReq.ClientApi.GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestEmail = email,
                RequestFirstName = profile.FirstName!.Trim(),
                RequestLastName = profile.LastName!.Trim()
            }, o, ct), ct);
        return r.ClientDuplicates?.FirstOrDefault(d => string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task SaveLinkAsync(string key, string clientId)
    {
        _db.StudioClients.Add(new StudioClient { UserKey = key, MindbodyClientId = clientId });
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear(); // another request linked it first: same client, nothing to do
        }
    }

    private async Task<string> ValidateProfileAsync(StudioProfile p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need(p.FirstName, "firstName"); Need(p.LastName, "lastName"); Need(p.AddressLine1, "addressLine1");
        Need(p.City, "city"); Need(p.State, "state"); Need(p.PostalCode, "postalCode");
        Need(p.MobilePhone, "mobilePhone"); Need(p.ReferralSource, "referralSource");
        if (p.BirthDate is null) missing.Add("birthDate");
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0) throw StudioException.BadRequest($"Missing studio profile details: {string.Join(", ", missing)}.");

        if (p.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || p.BirthDate.Value.Year < 1900)
            throw StudioException.BadRequest("birthDate is not a valid date of birth.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId must be one of: {string.Join(", ", locations.Select(l => l.Id))}.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.BadRequest($"referralSource must be one of: {string.Join(", ", referrals)}.");
        return referral;
    }

    // ---- 3. book a class --------------------------------------------------------------------------------

    public async Task<StudioBookingResponse> BookClassAsync(string shopper, int classId, StudioProfile? profile, bool admin, CancellationToken ct)
    {
        var earlier = await _claims.TryGetResultAsync($"class:{Norm(shopper)}:{classId}", ct);
        if (earlier != null) return JsonSerializer.Deserialize<StudioBookingResponse>(earlier)!; // a retry of a booking that already succeeded

        var zone = await _mb.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(classId, admin, zone, ct);
        var clientId = await EnsureClientAsync(shopper, profile, ct);

        var startWall = Wall(cls.StartDateTime);
        var key = $"class:{Norm(shopper)}:{classId}";
        var json = await _claims.RunOnceAsync(key, async token =>
        {
            var visit = await FindVisitAsync(clientId, classId, startWall, token);
            if (visit == null)
            {
                try
                {
                    var r = await _mb.RunAsync("AddClientToClass", true, (t, o) => _mb.Client.ClassApi.AddClientToClass(
                        new MbReq.ClassApi.AddClientToClassOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = t,
                            Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId }
                        }, o, token), token);
                    if (r.Visit?.Id is null || r.Visit.WaitlistEntryId is not null)
                        throw StudioException.Conflict("The class is full, so the place could not be booked.");
                    visit = r.Visit.Id;
                }
                catch (StudioOutcomeUnknownException)
                {
                    visit = await FindVisitAsync(clientId, classId, startWall, token);
                    if (visit == null) throw;
                }
            }

            await RecordBookingAsync(visit.Value.ToString(CultureInfo.InvariantCulture), StudioBooking.ClassKind, shopper, clientId, key, startWall);
            return JsonSerializer.Serialize(new StudioBookingResponse(
                visit.Value.ToString(CultureInfo.InvariantCulture), StudioBooking.ClassKind, classId, null,
                cls.ClassDescription?.Name, AtSiteOffset(startWall, zone), AtSiteOffset(Wall(cls.EndDateTime), zone)));
        }, ct);

        return JsonSerializer.Deserialize<StudioBookingResponse>(json)!;
    }

    private async Task<Mb.Class> FindClassAsync(int classId, bool admin, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(NowWall(zone));
        var (classes, complete) = await GetClassesAsync(today, today.AddDays(MaxRangeDays), null, [classId], hideCanceled: false, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls == null)
        {
            if (!complete) throw new StudioException(503, "The class timetable could not be fully read. Please try again.");
            throw StudioException.NotFound($"There is no upcoming class {classId}.");
        }

        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (admin) return cls;
        if (!IsAttendable(cls, NowWall(zone), requireAvailable: true))
            throw StudioException.Conflict("That class cannot be booked: it is full, over, or not open for booking.");
        return cls;
    }

    private async Task<long?> FindVisitAsync(string clientId, int classId, DateTime startWall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var r = await _mb.RunAsync("GetClientSchedule", false, (t, o) => _mb.Client.ClientApi.GetClientSchedule(
            new MbReq.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = AsWallLiteral(day.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = AsWallLiteral(day.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the API reads the end as midnight
                RequestLimit = MindbodyGateway.PageSize
            }, o, ct), ct);
        return r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id != null)?.Id;
    }

    private async Task RecordBookingAsync(string bookingId, string kind, string owner, string clientId, string claimKey, DateTime startWall)
    {
        if (await _db.StudioBookings.AnyAsync(b => b.BookingId == bookingId && b.Kind == kind)) return;
        _db.StudioBookings.Add(new StudioBooking
        {
            BookingId = bookingId, Kind = kind, Owner = Norm(owner), MindbodyClientId = clientId, ClaimKey = claimKey, StartLocal = startWall
        });
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
        }
    }

    // ---- 3. book a one-to-one session ---------------------------------------------------------------------

    public async Task<StudioBookingResponse> BookAppointmentAsync(
        string shopper, int sessionTypeId, DateTimeOffset startTime, int locationId, long? staffId, StudioProfile? profile, CancellationToken ct)
    {
        var startUtcKey = startTime.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var key = $"appt:{Norm(shopper)}:{sessionTypeId}:{startUtcKey}";
        var earlier = await _claims.TryGetResultAsync(key, ct);
        if (earlier != null) return JsonSerializer.Deserialize<StudioBookingResponse>(earlier)!; // a retry of a booking that already succeeded

        var zone = await _mb.GetSiteZoneAsync(ct);
        var type = await GetAppointmentTypeAsync(sessionTypeId, ct);
        if (type.ResourceRequired == true) throw StudioException.Unprocessable("This session type needs a room or resource, which the app cannot choose.");
        var length = type.DefaultTimeLength;
        if (length is null or <= 0) throw StudioException.Unprocessable("This session type has no default length.");
        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == locationId)) throw StudioException.BadRequest($"locationId must be one of: {string.Join(", ", locations.Select(l => l.Id))}.");

        var startWall = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(startTime.UtcDateTime, zone), DateTimeKind.Unspecified);
        if (startWall <= NowWall(zone)) throw StudioException.BadRequest("startTime must be in the future.");
        startWall = new DateTime(startWall.Year, startWall.Month, startWall.Day, startWall.Hour, startWall.Minute, startWall.Second);

        var day = DateOnly.FromDateTime(startWall);
        var items = await _mb.PageAsync<Mb.Availability>(async (offset, token) =>
        {
            var r = await _mb.RunAsync("GetBookableItems", false, (t, o) => _mb.Client.AppointmentApi.GetBookableItems(
                new MbReq.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLocationIds = [locationId],
                    RequestStaffIds = staffId is { } s ? [s] : null,
                    RequestStartDate = AsWallLiteral(day.ToDateTime(TimeOnly.MinValue)),
                    RequestEndDate = AsWallLiteral(day.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the API reads the end as midnight
                    RequestLimit = MindbodyGateway.PageSize,
                    RequestOffset = offset
                }, o, token), token);
            return ((IReadOnlyList<Mb.Availability>)(r.Availabilities ?? []), r.PaginationResponse?.TotalResults);
        }, ct);
        // Availability times carry a real offset on the wire, so the SDK hands back true instants (unlike class times).
        var match = items.Items.FirstOrDefault(a => a.StartDateTime != null && a.Staff?.Id != null
            && a.StartDateTime.Value.UtcDateTime <= startTime.UtcDateTime
            && startTime.UtcDateTime <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.UtcDateTime);
        if (match == null)
        {
            if (!items.Complete) throw new StudioException(503, "Availability could not be fully read. Please try again.");
            throw StudioException.Conflict("No trainer is available for that session at that time.");
        }

        var staff = match.Staff!.Id!.Value;
        var clientId = await EnsureClientAsync(shopper, profile, ct);
        var endWall = startWall.AddMinutes(length.Value);

        var json = await _claims.RunOnceAsync(key, async token =>
        {
            var existing = await FindAppointmentAsync(clientId, sessionTypeId, startWall, token);
            if (existing == null)
            {
                try
                {
                    var r = await _mb.RunAsync("AddAppointment", true, (t, o) => _mb.Client.AppointmentApi.AddAppointment(
                        new MbReq.AppointmentApi.AddAppointmentOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = t,
                            Body = new Mb.AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = locationId,
                                SessionTypeId = sessionTypeId,
                                StaffId = staff,
                                StartDateTime = AsWallLiteral(startWall)
                            }
                        }, o, token), token);
                    existing = r.Appointment?.Id ?? throw new StudioException(502, "The studio did not confirm the appointment.");
                }
                catch (StudioOutcomeUnknownException)
                {
                    existing = await FindAppointmentAsync(clientId, sessionTypeId, startWall, token);
                    if (existing == null) throw;
                }
            }

            await RecordBookingAsync(existing.Value.ToString(CultureInfo.InvariantCulture), StudioBooking.AppointmentKind, shopper, clientId, key, startWall);
            return JsonSerializer.Serialize(new StudioBookingResponse(
                existing.Value.ToString(CultureInfo.InvariantCulture), StudioBooking.AppointmentKind, null, sessionTypeId,
                type.Name, AtSiteOffset(startWall, zone), AtSiteOffset(endWall, zone)));
        }, ct);

        return JsonSerializer.Deserialize<StudioBookingResponse>(json)!;
    }

    private async Task<long?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime startWall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var r = await _mb.RunAsync("GetStaffAppointments", false, (t, o) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new MbReq.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = AsWallLiteral(day.ToDateTime(TimeOnly.MinValue)),
                RequestEndDate = AsWallLiteral(day.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the API reads the end as midnight
                RequestLimit = MindbodyGateway.PageSize
            }, o, ct), ct);
        return r.Appointments?.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime != null
            && Wall(a.StartDateTime) == startWall && !IsCancelled(a.Status?.Value) && a.Id != null)?.Id;
    }

    private static bool IsCancelled(string? status) =>
        string.Equals(status, "Cancelled", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "LateCancelled", StringComparison.OrdinalIgnoreCase);

    // ---- 4. cancel --------------------------------------------------------------------------------------

    public async Task CancelClassBookingAsync(string shopper, string bookingId, CancellationToken ct)
    {
        var row = await OwnBookingAsync(shopper, bookingId, StudioBooking.ClassKind, ct);
        var visitId = long.Parse(bookingId, CultureInfo.InvariantCulture);
        var classId = int.Parse(row.ClaimKey.Split(':')[^1], CultureInfo.InvariantCulture);

        await _claims.RunOnceAsync($"cancel:class:{bookingId}", async token =>
        {
            try
            {
                await _mb.RunAsync("RemoveClientFromClass", true, (t, o) => _mb.Client.ClassApi.RemoveClientFromClass(
                    new MbReq.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = t,
                        Body = new Mb.RemoveClientFromClassRequest { ClassId = classId, ClientId = row.MindbodyClientId, VisitId = (int)visitId }
                    }, o, token), token);
            }
            catch (StudioException ex) when (ex is StudioOutcomeUnknownException || ex.StatusCode is >= 400 and < 500)
            {
                // Settle by re-reading: if the visit is gone, the cancel is done.
                var still = await FindVisitAsync(row.MindbodyClientId, classId, row.StartLocal, token);
                if (still == visitId) throw;
            }

            return "cancelled";
        }, ct);

        await _claims.ReleaseAsync(row.ClaimKey); // the shopper may book this class again
    }

    public async Task CancelAppointmentBookingAsync(string shopper, string bookingId, CancellationToken ct)
    {
        var row = await OwnBookingAsync(shopper, bookingId, StudioBooking.AppointmentKind, ct);
        var appointmentId = long.Parse(bookingId, CultureInfo.InvariantCulture);

        await _claims.RunOnceAsync($"cancel:appt:{bookingId}", async token =>
        {
            try
            {
                await _mb.RunAsync("UpdateAppointment", true, (t, o) => _mb.Client.AppointmentApi.UpdateAppointment(
                    new MbReq.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = t,
                        Body = new Mb.UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" }
                    }, o, token), token);
            }
            catch (StudioException ex) when (ex is StudioOutcomeUnknownException || ex.StatusCode is >= 400 and < 500)
            {
                var day = DateOnly.FromDateTime(row.StartLocal);
                var r = await _mb.RunAsync("GetStaffAppointments", false, (t, o) => _mb.Client.AppointmentApi.GetStaffAppointments(
                    new MbReq.AppointmentApi.GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = t,
                        RequestClientId = row.MindbodyClientId,
                        RequestStartDate = AsWallLiteral(day.ToDateTime(TimeOnly.MinValue)),
                        RequestEndDate = AsWallLiteral(day.AddDays(1).ToDateTime(TimeOnly.MinValue)), // the API reads the end as midnight
                        RequestLimit = MindbodyGateway.PageSize
                    }, o, token), token);
                var appt = r.Appointments?.FirstOrDefault(a => a.Id == appointmentId);
                if (appt != null && !IsCancelled(appt.Status?.Value)) throw;
            }

            return "cancelled";
        }, ct);

        await _claims.ReleaseAsync(row.ClaimKey);
    }

    private async Task<StudioBooking> OwnBookingAsync(string shopper, string bookingId, string kind, CancellationToken ct)
    {
        var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingId == bookingId && b.Kind == kind, ct);
        if (row == null) throw StudioException.NotFound("There is no such booking.");
        if (row.Owner != Norm(shopper)) throw new StudioException(403, "That booking belongs to another shopper.");
        return row;
    }

    // ---- 5. trainers ------------------------------------------------------------------------------------

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var (staff, complete) = await _mb.PageAsync<Mb.Staff>(async (offset, token) =>
        {
            var r = await _mb.RunAsync("GetStaff", false, (t, o) => _mb.Client.StaffApi.GetStaff(
                new MbReq.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = t,
                    RequestFilters = ["AppointmentInstructor"],
                    RequestIncludeInactive = includeInactive ? true : null,
                    RequestLimit = MindbodyGateway.PageSize,
                    RequestOffset = offset
                }, o, token), token);
            return ((IReadOnlyList<Mb.Staff>)(r.StaffMembers ?? []), r.PaginationResponse?.TotalResults);
        }, ct);

        var trainers = staff.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active)).ToList();
        return new StudioTrainerListResponse(trainers, complete);
    }
}
