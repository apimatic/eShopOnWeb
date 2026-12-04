using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed partial class StudioService
{
    private const int DefaultListDays = 7;
    private const int MaxRangeDays = 366;
    private const int BookingHorizonDays = 365;

    private readonly MindbodyGateway _mb;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, ClaimStore claims, UserManager<ApplicationUser> users, TimeProvider time,
        ILogger<StudioService> logger)
    {
        _mb = mb;
        _claims = claims;
        _users = users;
        _time = time;
        _logger = logger;
    }

    private static string Norm(string userName) => userName.Trim().ToLowerInvariant();
    private static string ClientKey(string user) => $"client:{Norm(user)}";
    private static string ClassBookingKey(string user, int classId) => $"classbook:{Norm(user)}:{classId}";

    // =============================================================== 1. classes

    public async Task<ClassListResponse> ListClassesAsync(string? fromText, string? toText, CancellationToken ct)
    {
        var clock = await _mb.GetClockAsync(ct);
        var now = _time.GetUtcNow();
        var today = clock.Today(now);
        var from = ParseDate(fromText, "from") ?? today;
        var to = ParseDate(toText, "to") ?? from.AddDays(DefaultListDays);
        ValidateRange(from, to);

        var classes = await _mb.GetClassesAsync(clock, from, to, schedulingWindow: true, classIds: null, ct);
        var shown = new List<ClassDto>();
        foreach (var c in classes)
        {
            if (!TryTimes(clock, c, out var start, out var end)) continue;
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < from || day > to) continue;
            if (!IsAttendable(c, end, now)) continue;
            shown.Add(ToDto(c, start, end));
        }

        shown = shown.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return new ClassListResponse(from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), true, shown.Count, shown);
    }

    private static bool TryTimes(StudioClock clock, Class c, out DateTimeOffset start, out DateTimeOffset end)
    {
        // Class times are site-local with no offset in Mindbody's answer: see StudioClock.
        var s = clock.FromSiteLocal(c.StartDateTime);
        var e = clock.FromSiteLocal(c.EndDateTime);
        start = s.GetValueOrDefault();
        end = e.GetValueOrDefault();
        return s is not null && e is not null && c.Id is not null;
    }

    /// <summary>A class a shopper can attend: on the timetable, not cancelled, open for booking, not full, not over.</summary>
    private static bool IsAttendable(Class c, DateTimeOffset end, DateTimeOffset now)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (end <= now) return false;
        return !IsFull(c);
    }

    private static bool IsFull(Class c)
    {
        if (c.WebCapacity is > 0 && c.WebBooked is not null) return c.WebBooked >= c.WebCapacity;
        if (c.MaxCapacity is not null && c.TotalBooked is not null) return c.TotalBooked >= c.MaxCapacity;
        return false;
    }

    private static ClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end)
    {
        int? left = null;
        if (c.WebCapacity is > 0 && c.WebBooked is not null) left = Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
        else if (c.MaxCapacity is not null && c.TotalBooked is not null) left = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName,
            start, end, left);
    }

    // =============================================================== 2. session times

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, string? fromText, string? toText, CancellationToken ct)
    {
        var clock = await _mb.GetClockAsync(ct);
        var today = clock.Today(_time.GetUtcNow());
        var from = ParseDate(fromText, "from") ?? today;
        var to = ParseDate(toText, "to") ?? from;
        ValidateRange(from, to);

        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);
        var grid = await _mb.GetSessionGridAsync(sessionTypeId, ct);

        var slots = new List<SlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(time);
                slots.Add(new SlotDto(clock.FromWall(wall), clock.FromWall(wall.AddMinutes(length))));
            }
        }

        return new SlotListResponse(sessionTypeId, type.Name, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), true,
            slots.Count, slots);
    }

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw StudioException.NotFound("The studio has no session type with that id.");
    }

    private static int SessionLength(SessionType type) =>
        type.DefaultTimeLength is > 0
            ? type.DefaultTimeLength.Value
            : throw new StudioException(422, "That session type has no standard length, so its times cannot be listed or booked.");

    // =============================================================== 3. book

    public async Task<ClassBookingResult> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        var clientId = await EnsureClientAsync(userName, request, ct);
        return await BookClassForClientAsync(userName, clientId, request.ClassId, shopper: true, ct);
    }

    public async Task<ClassBookingResult> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw StudioException.BadRequest("Name the shopper to book.");
        var user = await _users.FindByNameAsync(request.Shopper) ?? await _users.FindByEmailAsync(request.Shopper)
            ?? throw StudioException.NotFound("There is no such shopper.");
        var userName = user.UserName!;

        var known = await _claims.PeekAsync<ClientRecord>(ClientKey(userName), ct);
        string clientId;
        if (known is not null) clientId = known.ClientId;
        else if (request.HomeLocationId is null)
            throw new StudioException(422, "That shopper is not yet a client of the studio. Give the shopper's home location and details to create the client.");
        else clientId = await EnsureClientAsync(userName, request, ct);

        return await BookClassForClientAsync(userName, clientId, request.ClassId, shopper: false, ct);
    }

    private Task<ClassBookingResult> BookClassForClientAsync(string userName, string clientId, int classId, bool shopper,
        CancellationToken ct) =>
        _claims.RunOnceAsync(ClassBookingKey(userName, classId), userName, async c =>
        {
            var clock = await _mb.GetClockAsync(c);
            var now = _time.GetUtcNow();
            var today = clock.Today(now);

            // The class must be one the studio offers: the same set the class list shows to shoppers, or, for the front
            // desk, any class on the timetable.
            var found = await _mb.GetClassesAsync(clock, today, today.AddDays(BookingHorizonDays), schedulingWindow: shopper,
                [classId], c);
            var cls = found.FirstOrDefault(x => x.Id == classId);
            if (cls is null || !TryTimes(clock, cls, out var start, out var end))
                throw StudioException.NotFound("That class is not open for booking.");
            if (cls.IsCanceled == true || cls.Active == false || end <= now)
                throw StudioException.Conflict("That class is cancelled or already over.");
            if (shopper && !IsAttendable(cls, end, now))
                throw StudioException.Conflict("That class is not open for booking.");
            if (IsFull(cls))
                throw StudioException.Conflict("That class is full.");

            long? visitId;
            try
            {
                var response = await _mb.AddClientToClassAsync(clientId, classId, c);
                if (response.Visit?.WaitlistEntryId is not null)
                    throw StudioException.Conflict("That class is full.");
                visitId = response.Visit?.Id;
                if (visitId is null) throw new StudioException(502, "The studio did not confirm the booking.") { UnknownOutcome = true };
            }
            catch (StudioException ex) when (ex.Status != 404 && (ex.UnknownOutcome || ex.Status is 400 or 409 or 422))
            {
                // The write may have landed (or the studio says the client is already in the class): look at the client's
                // schedule instead of reporting a failure.
                var visit = await FindClassVisitAsync(clock, clientId, classId, DateOnly.FromDateTime(start.DateTime), c);
                if (visit?.Id is null)
                {
                    if (ex.UnknownOutcome) throw new StudioException(503, "The booking could not be completed; try again.", ex);
                    throw;
                }

                visitId = visit.Id;
            }

            _logger.LogInformation("Booked client into class {ClassId}: booking {BookingId}", classId, visitId);
            return new ClassBookingResult(visitId.Value, classId, cls.ClassDescription?.Name, start, end, clientId);
        }, ct);

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(StudioClock clock, string clientId, int classId, DateOnly day,
        CancellationToken ct)
    {
        try
        {
            var visits = await _mb.GetClientScheduleAsync(clock, clientId, day, day, ct);
            return visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && v.LateCancelled != true &&
                v.AppointmentStatus != AppointmentStatus.Cancelled && v.AppointmentStatus != AppointmentStatus.LateCancelled);
        }
        catch (StudioException ex)
        {
            _logger.LogWarning("Could not settle a class booking by re-reading the schedule: HTTP {Status}", ex.Status);
            return null;
        }
    }

    public async Task<AppointmentBookingResult> BookAppointmentAsync(string userName, AppointmentBookingRequest request,
        CancellationToken ct)
    {
        var clock = await _mb.GetClockAsync(ct);
        var now = _time.GetUtcNow();
        var start = ParseStart(clock, request.StartTime);
        if (start <= now) throw StudioException.BadRequest("The start time must be in the future.");
        var wall = clock.ToWall(start);

        var type = await RequireSessionTypeAsync(request.SessionTypeId, ct);
        var length = SessionLength(type);
        var locations = await _mb.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != request.LocationId))
            throw StudioException.BadRequest("The studio has no location with that id.");
        var grid = await _mb.GetSessionGridAsync(request.SessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(wall)) || wall.Second != 0)
            throw StudioException.BadRequest("That is not a time a session of this type can start.");

        request.HomeLocationId ??= request.LocationId;
        var clientId = await EnsureClientAsync(userName, request, ct);

        var key = $"apptbook:{Norm(userName)}:{request.SessionTypeId}:{request.LocationId}:{start.UtcDateTime:yyyyMMddHHmm}";
        return await _claims.RunOnceAsync(key, userName, async c =>
        {
            var availabilities = await _mb.GetBookableItemsAsync(clock, request.SessionTypeId, request.LocationId,
                DateOnly.FromDateTime(wall), c);
            // The shopper does not choose the trainer: the first trainer who is free at that moment.
            var staffId = availabilities
                .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null && a.StartDateTime <= start &&
                            start <= (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-length)))
                .OrderBy(a => a.Staff!.Id)
                .Select(a => a.Staff!.Id!.Value)
                .FirstOrDefault();
            if (staffId == 0) throw StudioException.Conflict("No trainer is free at that time.");

            var end = clock.FromWall(wall.AddMinutes(length));
            long? appointmentId;
            try
            {
                var response = await _mb.AddAppointmentAsync(new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = request.LocationId,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = StudioClock.WallParam(wall),
                    ApplyPayment = false,
                }, c);
                appointmentId = response.Appointment?.Id;
                if (appointmentId is null or 0)
                    throw new StudioException(502, "The studio did not confirm the booking.") { UnknownOutcome = true };
            }
            catch (StudioException ex) when (ex.UnknownOutcome || ex.Status is 400 or 409 or 422)
            {
                var existing = await FindAppointmentAsync(clock, clientId, request.SessionTypeId, start, c);
                if (existing?.Id is null)
                {
                    if (ex.UnknownOutcome) throw new StudioException(503, "The booking could not be completed; try again.", ex);
                    throw;
                }

                appointmentId = existing.Id;
            }

            _logger.LogInformation("Booked appointment {AppointmentId} for session type {SessionTypeId}", appointmentId, request.SessionTypeId);
            return new AppointmentBookingResult(appointmentId.Value, request.SessionTypeId, type.Name, request.LocationId, staffId,
                start, end, clientId);
        }, ct);
    }

    private async Task<Appointment?> FindAppointmentAsync(StudioClock clock, string clientId, int sessionTypeId, DateTimeOffset start,
        CancellationToken ct)
    {
        try
        {
            var day = DateOnly.FromDateTime(clock.ToWall(start));
            var list = await _mb.GetClientAppointmentsAsync(clock, clientId, day, day, null, ct);
            return list.FirstOrDefault(a => a.Id is not null && a.SessionTypeId == sessionTypeId && !IsCancelled(a) &&
                a.StartDateTime is not null && (a.StartDateTime == start || clock.FromSiteLocal(a.StartDateTime) == start));
        }
        catch (StudioException ex)
        {
            _logger.LogWarning("Could not settle an appointment by re-reading appointments: HTTP {Status}", ex.Status);
            return null;
        }
    }

    private static bool IsCancelled(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    // =============================================================== 4. cancel

    public async Task<CancelResult> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var client = await _claims.PeekAsync<ClientRecord>(ClientKey(userName), ct)
            ?? throw StudioException.NotFound("There is no such booking.");
        var key = $"cancelclass:{Norm(userName)}:{bookingId}";
        return await _claims.RunOnceAsync(key, userName, async c =>
        {
            var clock = await _mb.GetClockAsync(c);
            var today = clock.Today(_time.GetUtcNow());
            // Only a booking in the caller's own schedule can be cancelled.
            var visits = await _mb.GetClientScheduleAsync(clock, client.ClientId, today, today.AddDays(BookingHorizonDays), c);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && v.ClientId == client.ClientId);
            if (visit is null) throw StudioException.NotFound("There is no such booking.");
            if (visit.LateCancelled == true || visit.AppointmentStatus == AppointmentStatus.Cancelled ||
                visit.AppointmentStatus == AppointmentStatus.LateCancelled)
                throw StudioException.Conflict("That booking is already cancelled.");

            var classId = visit.ClassId!.Value;
            try
            {
                await _mb.RemoveClientFromClassAsync(client.ClientId, classId, checked((int)bookingId), c);
            }
            catch (StudioException ex) when (ex.UnknownOutcome)
            {
                var still = await FindClassVisitAsync(clock, client.ClientId, classId,
                    DateOnly.FromDateTime(clock.FromSiteLocal(visit.StartDateTime)?.DateTime ?? today.ToDateTime(TimeOnly.MinValue)), c);
                if (still?.Id == bookingId) throw new StudioException(503, "The cancellation could not be completed; try again.", ex);
            }

            // The shopper may book that class again.
            await _claims.DeleteAsync(ClassBookingKey(userName, classId));
            return new CancelResult(bookingId, true);
        }, ct);
    }

    public async Task<CancelResult> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var client = await _claims.PeekAsync<ClientRecord>(ClientKey(userName), ct)
            ?? throw StudioException.NotFound("There is no such booking.");
        if (bookingId is <= 0 or > int.MaxValue) throw StudioException.NotFound("There is no such booking.");
        var key = $"cancelappt:{Norm(userName)}:{bookingId}";
        return await _claims.RunOnceAsync(key, userName, async c =>
        {
            var clock = await _mb.GetClockAsync(c);
            var today = clock.Today(_time.GetUtcNow());
            var list = await _mb.GetClientAppointmentsAsync(clock, client.ClientId, today.AddDays(-30), today.AddDays(BookingHorizonDays),
                [(int)bookingId], c);
            var appointment = list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == client.ClientId);
            if (appointment is null) throw StudioException.NotFound("There is no such booking.");
            if (IsCancelled(appointment)) throw StudioException.Conflict("That booking is already cancelled.");

            try
            {
                await _mb.CancelAppointmentAsync(bookingId, c);
            }
            catch (StudioException ex) when (ex.UnknownOutcome)
            {
                var again = await _mb.GetClientAppointmentsAsync(clock, client.ClientId, today.AddDays(-30),
                    today.AddDays(BookingHorizonDays), [(int)bookingId], c);
                var now = again.FirstOrDefault(a => a.Id == bookingId);
                if (now is not null && !IsCancelled(now))
                    throw new StudioException(503, "The cancellation could not be completed; try again.", ex);
            }

            if (appointment.SessionTypeId is not null && appointment.LocationId is not null && appointment.StartDateTime is not null)
            {
                var start = clock.FromSiteLocal(appointment.StartDateTime)!.Value;
                await _claims.DeleteAsync($"apptbook:{Norm(userName)}:{appointment.SessionTypeId}:{appointment.LocationId}:{start.UtcDateTime:yyyyMMddHHmm}");
            }

            return new CancelResult(bookingId, true);
        }, ct);
    }

    // =============================================================== 5. trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _mb.GetStaffAsync(ct);
        var trainers = staff
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new TrainerListResponse(true, trainers.Count, trainers);
    }

    // =============================================================== clients

    /// <summary>The studio client for a shopper: created once, then always the same one.</summary>
    private async Task<string> EnsureClientAsync(string userName, NewClientDetails details, CancellationToken ct)
    {
        var key = ClientKey(userName);
        var known = await _claims.PeekAsync<ClientRecord>(key, ct);
        if (known is not null) return known.ClientId;

        var user = await _users.FindByNameAsync(userName) ?? throw StudioException.NotFound("There is no such shopper.");
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "The shopper has no e-mail address, which the studio needs for a client.");

        var body = await BuildNewClientAsync(email, details, ct);
        var record = await _claims.RunOnceAsync(key, userName, async c =>
        {
            var existing = await FindClientByEmailAsync(email, c);
            if (existing is not null) return new ClientRecord(existing);

            try
            {
                var response = await _mb.AddClientAsync(body, c);
                var id = response.Client?.Id;
                if (string.IsNullOrEmpty(id))
                    throw new StudioException(502, "The studio did not confirm the new client.") { UnknownOutcome = true };
                return new ClientRecord(id);
            }
            catch (StudioException ex) when (ex.UnknownOutcome || ex.Status is 400 or 409 or 422)
            {
                // The create may have landed, or lost a race to a client that exists now: what the shopper needs exists.
                var winner = await FindClientByEmailAsync(email, c);
                if (winner is not null) return new ClientRecord(winner);
                if (ex.UnknownOutcome) throw new StudioException(503, "The client could not be created; try again.", ex);
                throw;
            }
        }, ct);
        return record.ClientId;
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        var matches = await _mb.FindClientsAsync(email, ct);
        return matches
            .Where(m => m.Id is not null && string.Equals(m.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Active != false)
            .Select(m => m.Id)
            .FirstOrDefault();
    }

    private async Task<AddClientRequest> BuildNewClientAsync(string email, NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs the new-client details: " + string.Join(", ", missing) + ".");

        var dob = ParseDate(d.DateOfBirth, "dateOfBirth")!.Value;
        if (dob > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || dob.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await _mb.GetLocationsAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == d.HomeLocationId)
            ?? throw StudioException.BadRequest("The studio has no location with that id.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var local = email.Split('@')[0];
        return new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim(),
            Email = email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = StudioClock.WallParam(dob.ToDateTime(TimeOnly.MinValue)),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = home.Id },
        };
    }

    // =============================================================== helpers

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (t.Length > 10 && DateOnly.TryParseExact(t[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        throw StudioException.BadRequest($"'{name}' must be a date like 2026-01-31.");
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxRangeDays)
            throw StudioException.BadRequest($"The range may not be longer than {MaxRangeDays} days.");
    }

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetSuffix();

    private static DateTimeOffset ParseStart(StudioClock clock, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw StudioException.BadRequest("startTime is required.");
        var t = text.Trim();
        if (OffsetSuffix().IsMatch(t))
        {
            if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)) return instant;
        }
        else if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
        {
            return clock.FromWall(wall);
        }

        throw StudioException.BadRequest("startTime must be an ISO-8601 date-time.");
    }
}
