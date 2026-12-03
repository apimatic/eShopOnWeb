using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every public method runs inside the request's one time budget.</summary>
public class StudioService
{
    private const int LookAheadDays = 365;

    private readonly MindbodyStudio _studio;
    private readonly SiteClock _clock;
    private readonly StudioClaims _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _log;

    public StudioService(MindbodyStudio studio, SiteClock clock, StudioClaims claims, UserManager<ApplicationUser> users, ILogger<StudioService> log)
    {
        _studio = studio;
        _clock = clock;
        _claims = claims;
        _users = users;
        _log = log;
    }

    public static string ShopperId(string userName) => userName.Trim().ToLowerInvariant();

    // ---- 1. classes ----------------------------------------------------------------------------------------

    public Task<ClassListDto> ListClasses(DateOnly? from, DateOnly? to, CancellationToken requestAborted) => StudioBudget.Run(async ct =>
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));   // no range: today and the following 7 days
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var page = await _studio.GetClasses(start, end, onlyBookable: true, classIds: null, ct);
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var classes = new List<ClassDto>();
        foreach (var c in page.Items)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            if (c.IsCanceled == true || c.Active == false) continue;                       // not something a shopper can attend
            var startTime = SiteClock.ToSiteOffset(zone, c.StartDateTime.Value);
            var endTime = SiteClock.ToSiteOffset(zone, c.EndDateTime.Value);
            var day = DateOnly.FromDateTime(startTime.DateTime);
            if (day < start || day > end || endTime <= now) continue;                     // outside the days asked, or over
            var left = c.MaxCapacity is null ? (int?)null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
            if (left == 0) continue;                                                      // full
            classes.Add(new ClassDto(c.Id.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
                c.Location?.Id, c.Location?.Name, startTime, endTime, left, PublicInstructor(c.Staff)));
        }
        return new ClassListDto(classes.OrderBy(c => c.StartTime).ToList(), page.Complete, page.Total);
    }, requestAborted);

    private static InstructorDto? PublicInstructor(Staff? s) =>
        s is null ? null : new InstructorDto(s.Id, s.DisplayName ?? s.Name ?? s.FirstName);   // never contact or pay fields

    // ---- 2. session times ----------------------------------------------------------------------------------

    public Task<SlotListDto> ListSlots(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted) => StudioBudget.Run(async ct =>
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        var type = await RequireAppointmentType(sessionTypeId, ct);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0) throw StudioException.Unprocessable("The studio gives this session type no length.", "NoSessionLength");

        var zone = await _clock.GetZoneAsync(ct);
        var grid = await _studio.GetSessionTimeGrid(sessionTypeId, ct);
        var times = grid.Select(ParseTimeOfDay).Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var slots = new List<SlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall)) continue;                                    // does not exist on a spring-forward day
                var start = SiteClock.FromWallClock(zone, wall);
                slots.Add(new SlotDto(start, start.AddMinutes(length.Value)));
            }
        }
        return new SlotListDto(sessionTypeId, slots);
    }, requestAborted);

    private static TimeOnly? ParseTimeOfDay(string s) =>
        TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1) ? TimeOnly.FromTimeSpan(ts)
        : DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? TimeOnly.FromDateTime(dt) : null;

    private async Task<SessionType> RequireAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _studio.GetSessionTypes(ct);
        var type = types.Items.FirstOrDefault(t => t.Id == sessionTypeId && t.Type?.Is("Appointment") == true);
        if (type is null)
        {
            if (!types.Complete) throw new StudioException(503, "StudioIncomplete", "Could not verify the session type; try again.");
            throw StudioException.NotFound("The studio offers no one-to-one session type with that id.", "UnknownSessionType");
        }
        return type;
    }

    // ---- 3. client find-or-create --------------------------------------------------------------------------

    private async Task<string?> LinkedClientId(string shopper, CancellationToken ct) =>
        (await _claims.ReadAsync<LinkedClient>($"client:{shopper}", ct))?.ClientId;

    private async Task<string> EnsureClient(string userName, ClientDetailsRequest? details, CancellationToken ct)
    {
        var shopper = ShopperId(userName);
        var link = await _claims.RunAsync($"client:{shopper}", shopper,
            work: async c => await CreateOrLinkClient(userName, details, c),
            settle: async c => await FindClientByEmail(await EmailOf(userName), c) is { } id ? new LinkedClient(id) : null,
            ct);
        return link.ClientId;
    }

    private async Task<string> EmailOf(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw StudioException.NotFound("No such shopper.", "UnknownShopper");
        if (string.IsNullOrWhiteSpace(user.Email)) throw StudioException.Unprocessable("The shopper's account has no email address, which the studio needs.", "NoEmail");
        return user.Email!;
    }

    /// <summary>The studio client with this email; null only when the whole list was read and none matched.</summary>
    private async Task<string?> FindClientByEmail(string email, CancellationToken ct)
    {
        var found = await _studio.FindClientsByEmail(email, ct);
        var match = found.Items.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id));
        if (match is null && !found.Complete) throw new StudioException(503, "StudioIncomplete", "Could not verify whether the studio already knows this shopper; try again.");
        return match?.Id;
    }

    private async Task<LinkedClient> CreateOrLinkClient(string userName, ClientDetailsRequest? d, CancellationToken ct)
    {
        var email = await EmailOf(userName);
        var existing = await FindClientByEmail(email, ct);
        if (existing is not null) return new LinkedClient(existing);

        if (d is null)
            throw StudioException.BadRequest("A first booking needs the shopper's details: first and last name, home location, street address, city, state, postal code, date of birth, mobile number and how they heard of the studio.", "ClientDetailsRequired");
        var body = await ValidateNewClient(email, d, ct);
        try
        {
            var created = await _studio.AddClient(body, ct);
            var id = created.Client?.Id;
            if (string.IsNullOrEmpty(id)) throw new StudioException(502, "StudioUnreadable", "The studio did not return the new client.") { Ambiguous = true };
            return new LinkedClient(id);
        }
        catch (StudioException ex) when (!ex.Ambiguous && ex.StatusCode == 422)
        {
            // The create was refused. If the studio now has this client (another request or the front desk made it first), that is
            // what the shopper wanted: re-read by the same reference and carry on.
            var winner = await FindClientByEmail(email, ct);
            if (winner is null) throw;
            return new LinkedClient(winner);
        }
    }

    private async Task<AddClientRequest> ValidateNewClient(string email, ClientDetailsRequest d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? v) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need("firstName", d.FirstName); Need("lastName", d.LastName); Need("addressLine1", d.AddressLine1); Need("city", d.City);
        Need("state", d.State); Need("postalCode", d.PostalCode); Need("mobilePhone", d.MobilePhone); Need("referredBy", d.ReferredBy);
        if (d.BirthDate is null) missing.Add("birthDate");
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0) throw StudioException.BadRequest("Missing client details: " + string.Join(", ", missing) + ".", "ClientDetailsRequired");
        if (d.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow)) throw StudioException.BadRequest("birthDate is in the future.");

        var locations = await _studio.GetLocations(ct);
        if (!locations.Items.Any(l => l.Id == d.HomeLocationId))
            throw locations.Complete ? StudioException.BadRequest("homeLocationId is not one of the studio's locations.", "UnknownLocation")
                                     : new StudioException(503, "StudioIncomplete", "Could not verify the location; try again.");
        var referrals = await _studio.GetReferralTypes(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null) throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".", "UnknownReferral");

        // Anything else this site insists on is refused up front, naming the fields, rather than discovered at the studio.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unmet = (await _studio.GetRequiredClientFields(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0) throw StudioException.Unprocessable("The studio also requires: " + string.Join(", ", unmet) + ".", "StudioRequiresMoreFields");

        return new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = SiteClock.DateParam(d.BirthDate.Value),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
        };
    }

    // ---- 3. book a class (shopper and front desk) ----------------------------------------------------------

    public Task<BookingDto> BookClass(string userName, ClassBookingRequest request, CancellationToken requestAborted) => StudioBudget.Run(ct =>
    {
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        return BookClassCore(userName, request.ClassId, request.Client, forFrontDesk: false, ct);
    }, requestAborted);

    public Task<BookingDto> BookClassForShopper(AdminClassBookingRequest request, CancellationToken requestAborted) => StudioBudget.Run(ct =>
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        return BookClassCore(request.Shopper!, request.ClassId, null, forFrontDesk: true, ct);
    }, requestAborted);

    private async Task<BookingDto> BookClassCore(string userName, int classId, ClientDetailsRequest? details, bool forFrontDesk, CancellationToken ct)
    {
        var shopper = ShopperId(userName);
        return await _claims.RunAsync($"class:{shopper}:{classId}", shopper,
            work: async c =>
            {
                string clientId;
                try { clientId = await EnsureClient(userName, details, c); }
                catch (StudioException ex) when (forFrontDesk && ex.Code == "ClientDetailsRequired")
                {
                    throw StudioException.Conflict("That shopper is not a studio client yet; they create their client with their own first booking.", "ShopperHasNoClient");
                }
                var zone = await _clock.GetZoneAsync(c);
                var cls = await FindClass(classId, forFrontDesk, c);
                var start = SiteClock.ToSiteOffset(zone, cls.StartDateTime!.Value);
                var end = SiteClock.ToSiteOffset(zone, cls.EndDateTime!.Value);
                if (end <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone)) throw StudioException.Conflict("That class is over.", "ClassOver");
                if (cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity) throw StudioException.Conflict("That class is full.", "ClassFull");

                var added = await _studio.AddClientToClass(clientId, classId, c);
                var visitId = added.Visit?.Id;
                if (visitId is null) throw new StudioException(502, "StudioUnreadable", "The studio did not return the booking.") { Ambiguous = true };
                _log.LogInformation("Studio class {ClassId} booked for {Shopper}: visit {VisitId}", classId, shopper, visitId);
                return new BookingDto(visitId.Value, "class", classId, start, end);
            },
            settle: async c =>
            {
                var clientId = await LinkedClientId(shopper, c);
                if (clientId is null) return null;                    // no client, so nothing was booked
                var zone = await _clock.GetZoneAsync(c);
                var today = await _clock.TodayAsync(c);
                var visits = await _studio.GetClientSchedule(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var v = visits.Items.FirstOrDefault(x => x.ClassId == classId && !IsCancelled(x.AppointmentStatus));
                if (v?.Id is null)
                    return visits.Complete ? null : throw new StudioException(503, "StudioIncomplete", "Could not confirm the booking.");
                return new BookingDto(v.Id.Value, "class", classId,
                    v.StartDateTime is null ? null : SiteClock.ToSiteOffset(zone, v.StartDateTime.Value),
                    v.EndDateTime is null ? null : SiteClock.ToSiteOffset(zone, v.EndDateTime.Value));
            }, ct);
    }

    private async Task<Class> FindClass(int classId, bool forFrontDesk, CancellationToken ct)
    {
        var today = await _clock.TodayAsync(ct);
        // A shopper only gets classes inside the scheduling window; the front desk may place anyone in any class in the timetable.
        var found = await _studio.GetClasses(today, today.AddDays(LookAheadDays), onlyBookable: !forFrontDesk, [classId], ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            if (!found.Complete) throw new StudioException(503, "StudioIncomplete", "Could not verify the class; try again.");
            throw StudioException.NotFound("There is no such class open for booking.", "UnknownClass");
        }
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class is cancelled.", "ClassCancelled");
        if (!forFrontDesk && cls.Active == false) throw StudioException.NotFound("There is no such class open for booking.", "UnknownClass");
        if (cls.StartDateTime is null || cls.EndDateTime is null) throw new StudioException(502, "StudioUnreadable", "The studio sent a class without times.");
        return cls;
    }

    private static bool IsCancelled(AppointmentStatus? s) => s is not null && (s.Is("Cancelled") || s.Is("LateCancelled"));

    // ---- 3. book a one-to-one session ----------------------------------------------------------------------

    public Task<BookingDto> BookAppointment(string userName, AppointmentBookingRequest r, CancellationToken requestAborted) => StudioBudget.Run(async ct =>
    {
        if (r.SessionTypeId <= 0 || r.StaffId <= 0 || r.LocationId <= 0 || r.StartTime == default)
            throw StudioException.BadRequest("sessionTypeId, staffId, locationId and startTime are required.");
        var zone = await _clock.GetZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(r.StartTime, zone).DateTime;            // the studio books in its own wall-clock
        var shopper = ShopperId(userName);
        var key = $"appointment:{shopper}:{r.LocationId}:{r.SessionTypeId}:{r.StaffId}:{wall:yyyyMMddHHmm}";
        var reference = StudioClaims.ReferenceFor(key);

        return await _claims.RunAsync(key, shopper,
            work: async c =>
            {
                var clientId = await EnsureClient(userName, r.Client, c);
                var type = await RequireAppointmentType(r.SessionTypeId, c);
                await RequireLocation(r.LocationId, c);
                if (SiteClock.FromWallClock(zone, wall) <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone))
                    throw StudioException.Conflict("That time has passed.", "TimePassed");

                // The session-time list is not availability: only a time the studio offers for this trainer and place can be booked.
                var open = await _studio.GetBookableItems(r.SessionTypeId, r.LocationId, r.StaffId, SiteClock.FromWallClock(zone, wall.Date), c);
                var offered = open.Items.Any(a => a.StartDateTime is { } s && s.DateTime <= wall && (a.BookableEndDateTime ?? a.EndDateTime) is { } e && wall <= e.DateTime);
                if (!offered)
                {
                    if (!open.Complete) throw new StudioException(503, "StudioIncomplete", "Could not verify availability; try again.");
                    throw StudioException.Conflict("The trainer is not free at that time.", "SlotUnavailable");
                }

                var added = await _studio.AddAppointment(new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = r.LocationId,
                    SessionTypeId = r.SessionTypeId,
                    StaffId = r.StaffId,
                    // AddAppointment reads the digits as the site's wall-clock whatever the zone suffix says (sandbox-verified), so the wall-clock digits go out.
                    StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero),
                    PartnerExternalId = reference,
                }, c);
                var a = added.Appointment;
                if (a?.Id is null) throw new StudioException(502, "StudioUnreadable", "The studio did not return the booking.") { Ambiguous = true };
                _log.LogInformation("Studio appointment {AppointmentId} booked for {Shopper}", a.Id, shopper);
                var start = SiteClock.FromWallClock(zone, wall);
                var end = a.EndDateTime is null ? start.AddMinutes(type.DefaultTimeLength ?? 0) : SiteClock.ToSiteOffset(zone, a.EndDateTime.Value);
                return new BookingDto(a.Id.Value, "appointment", null, start, end);
            },
            settle: async c =>
            {
                var clientId = await LinkedClientId(shopper, c);
                if (clientId is null) return null;
                var day = DateOnly.FromDateTime(wall);
                var found = await _studio.GetStaffAppointments(clientId, day.AddDays(-1), day.AddDays(1), c);
                var a = found.Items.FirstOrDefault(x => x.PartnerExternalId == reference)
                    ?? found.Items.FirstOrDefault(x => x.StaffId == r.StaffId && x.StartDateTime?.DateTime == wall && x.Status?.Is("Cancelled") != true);
                if (a?.Id is null)
                    return found.Complete ? null : throw new StudioException(503, "StudioIncomplete", "Could not confirm the booking.");
                var start = SiteClock.FromWallClock(zone, wall);
                return new BookingDto(a.Id.Value, "appointment", null, start, a.EndDateTime is null ? null : SiteClock.ToSiteOffset(zone, a.EndDateTime.Value));
            }, ct);
    }, requestAborted);

    private async Task RequireLocation(int locationId, CancellationToken ct)
    {
        var locations = await _studio.GetLocations(ct);
        if (locations.Items.Any(l => l.Id == locationId)) return;
        throw locations.Complete ? StudioException.BadRequest("locationId is not one of the studio's locations.", "UnknownLocation")
                                 : new StudioException(503, "StudioIncomplete", "Could not verify the location; try again.");
    }

    // ---- 4. cancel -----------------------------------------------------------------------------------------

    public Task CancelClassBooking(string userName, long bookingId, CancellationToken requestAborted) => StudioBudget.Run<object?>(async ct =>
    {
        var shopper = ShopperId(userName);
        int classId = 0;
        await _claims.RunAsync($"cancel-class:{shopper}:{bookingId}", shopper,
            work: async c =>
            {
                var clientId = await LinkedClientId(shopper, c) ?? throw StudioException.NotFound("No such booking.", "UnknownBooking");
                var visit = await OwnVisit(clientId, bookingId, c);
                classId = visit.ClassId!.Value;
                if (!IsCancelled(visit.AppointmentStatus))
                    await _studio.RemoveClientFromClass(clientId, classId, checked((int)bookingId), c);
                return new CancelledBooking(bookingId);
            },
            settle: async c =>
            {
                var clientId = await LinkedClientId(shopper, c);
                if (clientId is null) return null;
                var today = await _clock.TodayAsync(c);
                var visits = await _studio.GetClientSchedule(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var v = visits.Items.FirstOrDefault(x => x.Id == bookingId);
                if (v is null || IsCancelled(v.AppointmentStatus)) return new CancelledBooking(bookingId);
                return visits.Complete ? null : throw new StudioException(503, "StudioIncomplete", "Could not confirm the cancellation.");
            }, ct);
        if (classId > 0) await _claims.ForgetAsync($"class:{shopper}:{classId}");     // a cancelled place can be booked again
        return null;
    }, requestAborted);

    private async Task<VisitWithWaitlistInfo> OwnVisit(string clientId, long bookingId, CancellationToken ct)
    {
        var today = await _clock.TodayAsync(ct);
        var visits = await _studio.GetClientSchedule(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), ct);
        var visit = visits.Items.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);
        if (visit is not null) return visit;
        if (!visits.Complete) throw new StudioException(503, "StudioIncomplete", "Could not verify that booking; try again.");
        throw StudioException.NotFound("No such booking.", "UnknownBooking");
    }

    public Task CancelAppointmentBooking(string userName, long bookingId, CancellationToken requestAborted) => StudioBudget.Run<object?>(async ct =>
    {
        var shopper = ShopperId(userName);
        string? bookingKey = null;
        await _claims.RunAsync($"cancel-appointment:{shopper}:{bookingId}", shopper,
            work: async c =>
            {
                var clientId = await LinkedClientId(shopper, c) ?? throw StudioException.NotFound("No such booking.", "UnknownBooking");
                var today = await _clock.TodayAsync(c);
                var found = await _studio.GetStaffAppointments(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var a = found.Items.FirstOrDefault(x => x.Id == bookingId && x.ClientId == clientId);
                if (a is null)
                    throw found.Complete ? StudioException.NotFound("No such booking.", "UnknownBooking")
                                         : new StudioException(503, "StudioIncomplete", "Could not verify that booking; try again.");
                if (a.Status?.Is("Cancelled") != true && a.Status?.Is("LateCancelled") != true)
                    await _studio.CancelAppointment(bookingId, c);
                return new CancelledBooking(bookingId);
            },
            settle: async c =>
            {
                var clientId = await LinkedClientId(shopper, c);
                if (clientId is null) return null;
                var today = await _clock.TodayAsync(c);
                var found = await _studio.GetStaffAppointments(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var a = found.Items.FirstOrDefault(x => x.Id == bookingId);
                if (a is null || a.Status?.Is("Cancelled") == true || a.Status?.Is("LateCancelled") == true) return new CancelledBooking(bookingId);
                return found.Complete ? null : throw new StudioException(503, "StudioIncomplete", "Could not confirm the cancellation.");
            }, ct);
        _ = bookingKey;
        return null;
    }, requestAborted);

    // ---- 5. trainers (front desk) --------------------------------------------------------------------------

    public Task<TrainerListDto> ListTrainers(CancellationToken requestAborted) => StudioBudget.Run(async ct =>
    {
        var staff = await _studio.GetStaff(ct);
        var trainers = staff.Items
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Bio, s.ImageUrl,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country))   // contact details; never pay or HR fields
            .ToList();
        if (trainers.Count > 0 && trainers.All(t => t.Email is null && t.MobilePhone is null && t.HomePhone is null && t.WorkPhone is null && t.Address is null))
            throw new StudioException(502, "StaffContactHidden", "The studio's staff account may not see staff contact details.");
        return new TrainerListDto(trainers, staff.Complete, staff.Total);
    }, requestAborted);
}
