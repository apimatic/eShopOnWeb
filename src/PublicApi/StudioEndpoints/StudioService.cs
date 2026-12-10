using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ClassDto(int ClassId, string? Name, int? LocationId, string? LocationName, string? Staff,
    string StartTime, string EndTime, int? SpotsLeft, bool IsWaitlistAvailable);
public record ClassListResponse(string From, string To, IReadOnlyList<ClassDto> Classes, bool IsTruncated);
public record SlotDto(string StartTime, string EndTime);
public record SlotListResponse(int SessionTypeId, string From, string To, IReadOnlyList<SlotDto> Slots);
public record ClassBookingDto(long BookingId, int ClassId, string StartTime, string EndTime);
public record AppointmentBookingDto(long BookingId, int SessionTypeId, long? StaffId, int? LocationId, string StartTime, string EndTime);
public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active);
public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, int TotalCount, bool IsTruncated);

/// <summary>What a shopper tells the studio with their first booking (the studio asks it of every new client).</summary>
public class ClientProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? MobileNumber { get; set; }
    public string? ReferralSource { get; set; }
}

public sealed record ClientRef(string Id);

public sealed class StudioService
{
    private const int MaxRangeDays = 366;
    private const int LookAheadDays = 365;

    private readonly StudioGateway _gw;
    private readonly Converge _converge;
    private readonly ILogger<StudioService> _log;

    public StudioService(StudioGateway gw, Converge converge, ILogger<StudioService> log)
    {
        _gw = gw; _converge = converge; _log = log;
    }

    // ---- time helpers ----------------------------------------------------------------------------------------

    /// <summary>Mindbody class/appointment times are the studio's wall clock; attach the studio zone's offset.</summary>
    internal static DateTimeOffset Stamp(DateTimeOffset v, TimeZoneInfo zone) => StampWall(DateTime.SpecifyKind(v.DateTime, DateTimeKind.Unspecified), zone);

    internal static DateTimeOffset StampWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    internal static string Fmt(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    private static DateOnly ParseDay(string? s, string name, TimeZoneInfo zone)
    {
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
        throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
    }

    // ---- 1. classes -----------------------------------------------------------------------------------------

    private static bool IsOffered(Class c, DateTimeOffset now, TimeZoneInfo zone, out string reason)
    {
        reason = "";
        if (c.IsCanceled == true) reason = "The class is cancelled.";
        else if (c.Active == false) reason = "The class is not open to shoppers.";
        else if (c.StartDateTime is null || Stamp(c.StartDateTime.Value, zone) <= now) reason = "The class has already started.";
        else if (c.MaxCapacity is { } max && max > 0 && (c.TotalBooked ?? 0) >= max) reason = "The class is full.";
        return reason.Length == 0;
    }

    public async Task<ClassListResponse> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await _gw.ZoneAsync(ct);
        var today = Today(zone);
        var f = from is null ? today : ParseDay(from, "from", zone);
        var t = to is null ? f.AddDays(7) : ParseDay(to, "to", zone);
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > 92) throw new StudioException(400, "The range may span at most 92 days.");

        var walked = await _gw.ClassesAsync(f, t, null, ct);
        var now = DateTimeOffset.UtcNow;
        var list = walked.Items
            .Where(c => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null && IsOffered(c, now, zone, out _))
            .Select(c => new { c, Start = Stamp(c.StartDateTime!.Value, zone), End = Stamp(c.EndDateTime!.Value, zone) })
            .Where(x => DateOnly.FromDateTime(x.Start.DateTime) >= f && DateOnly.FromDateTime(x.Start.DateTime) <= t)
            .OrderBy(x => x.Start)
            .Select(x => new ClassDto(x.c.Id!.Value, x.c.ClassDescription?.Name, x.c.Location?.Id, x.c.Location?.Name,
                x.c.Staff?.DisplayName ?? x.c.Staff?.Name,
                Fmt(x.Start), Fmt(x.End),
                x.c.MaxCapacity is { } m && m > 0 ? Math.Max(0, m - (x.c.TotalBooked ?? 0)) : null,
                x.c.IsWaitlistAvailable == true))
            .ToList();
        return new ClassListResponse(f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"), list, walked.IsTruncated);
    }

    // ---- 2. session times -----------------------------------------------------------------------------------

    private async Task<SessionType> OfferedSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _gw.SessionTypesAsync(ct);
        var st = types.Items.FirstOrDefault(s => s.Id == id);
        if (st is null || !string.Equals(st.Type, "Appointment", StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, $"Session type {id} is not offered.");
        return st;
    }

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) throw new StudioException(400, "'from' and 'to' are required.");
        var zone = await _gw.ZoneAsync(ct);
        var f = ParseDay(from, "from", zone);
        var t = ParseDay(to, "to", zone);
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxRangeDays) throw new StudioException(400, $"The range may span at most {MaxRangeDays} days.");

        var st = await OfferedSessionTypeAsync(sessionTypeId.Value, ct);
        var grid = (await _gw.SessionGridAsync(st.Id!.Value, ct))
            .Select(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var tt) ? (TimeOnly?)tt : null)
            .Where(x => x is not null).Select(x => x!.Value).Distinct().OrderBy(x => x).ToList();
        var minutes = st.DefaultTimeLength ?? 60;

        var slots = new List<SlotDto>();
        for (var d = f; d <= t; d = d.AddDays(1))
            foreach (var tod in grid)
            {
                var wall = d.ToDateTime(tod);
                var zoneObj = zone;
                if (zoneObj.IsInvalidTime(wall)) continue; // the clock skips this time
                var start = StampWall(wall, zone);
                var end = start.AddMinutes(minutes);
                slots.Add(new SlotDto(Fmt(start), Fmt(end)));
            }
        return new SlotListResponse(st.Id!.Value, f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"), slots);
    }

    // ---- clients --------------------------------------------------------------------------------------------

    internal static string ClientKey(string user)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(user.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(h).ToLowerInvariant()[..30];
    }

    private async Task<ClientRef?> FindClientAsync(string newId, CancellationToken ct)
    {
        var c = await _gw.ClientByIdAsync(newId, ct);
        return c?.Id is null ? null : new ClientRef(c.Id);
    }

    /// <summary>The caller's studio client, created once from their eShop identity.</summary>
    private async Task<string> EnsureClientAsync(string user, ClientProfile? p, CancellationToken ct)
    {
        var newId = ClientKey(user);
        if (await FindClientAsync(newId, ct) is { } existing) return existing.Id;

        var missing = new List<string>();
        if (p?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(p?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p?.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(p?.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p?.MobileNumber)) missing.Add("mobileNumber");
        if (string.IsNullOrWhiteSpace(p?.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw new StudioException(400, "First booking: these details are required to register you with the studio: " + string.Join(", ", missing) + ".");

        if (!DateTimeOffset.TryParse(p!.DateOfBirth, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dob)
            || dob.Year < 1900 || dob.UtcDateTime.Date >= DateTime.UtcNow.Date)
            throw new StudioException(400, "'dateOfBirth' must be a past date such as 1990-01-31.");

        using var vc = new CancellationTokenSource(Converge.Budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, vc.Token);
        var locs = await _gw.LocationsAsync(linked.Token);
        if (!locs.Items.Any(l => l.Id == p.HomeLocationId))
            throw new StudioException(400, $"'homeLocationId' {p.HomeLocationId} is not a studio location.");
        var referral = (await _gw.ReferralTypesAsync(linked.Token))
            .FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, $"'referralSource' must be one of the studio's sources: {string.Join(", ", await _gw.ReferralTypesAsync(linked.Token))}.");

        var email = user.Contains('@') ? user.Trim() : null;
        var local = (email ?? user).Split('@')[0];
        var body = new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(p.LastName) ? "Shopper" : p.LastName.Trim(),
            NewId = newId,
            Email = email,
            AddressLine1 = p.StreetAddress!.Trim(),
            City = p.City!.Trim(),
            State = p.State!.Trim(),
            PostalCode = p.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(dob.UtcDateTime.Date, TimeSpan.Zero),
            MobilePhone = p.MobileNumber!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = p.HomeLocationId },
        };
        var made = await _converge.Once<ClientRef>("client:" + newId,
            ct2 => FindClientAsync(newId, ct2),
            async ct2 =>
            {
                var c = await _gw.AddClientAsync(body, ct2);
                return new ClientRef(c?.Id ?? newId);
            }, ct);
        return made.Id;
    }

    private async Task<string?> ExistingClientAsync(string user, CancellationToken ct) =>
        (await FindClientAsync(ClientKey(user), ct))?.Id;

    // ---- 3. book a class ------------------------------------------------------------------------------------

    public async Task<ClassBookingDto> BookClassAsync(string user, int? classId, ClientProfile? profile, CancellationToken ct)
    {
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        var cid = await EnsureClientAsync(user, profile, ct);
        return await BookClassForClientAsync(cid, classId.Value, operatorBooking: false, ct);
    }

    public async Task<ClassBookingDto> BookClassForShopperAsync(string shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        var cid = await ExistingClientAsync(shopper, ct)
            ?? throw new StudioException(404, $"'{shopper}' is not a studio client yet; they must make a first booking themselves.");
        return await BookClassForClientAsync(cid, classId.Value, operatorBooking: true, ct);
    }

    private async Task<ClassBookingDto> BookClassForClientAsync(string clientId, int classId, bool operatorBooking, CancellationToken ct)
    {
        var zone = await _gw.ZoneAsync(ct);
        return await _converge.Once<ClassBookingDto>($"class:{clientId}:{classId}",
            async ct2 =>
            {
                var today = Today(zone);
                var visits = await _gw.ScheduleAsync(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), ct2);
                var v = visits.Items.FirstOrDefault(x => x.ClassId == classId && x.LateCancelled != true && x.Id is not null);
                return v is null ? null : new ClassBookingDto(v.Id!.Value, classId,
                    Fmt(Stamp(v.StartDateTime ?? default, zone)), Fmt(Stamp(v.EndDateTime ?? default, zone)));
            },
            async ct2 =>
            {
                var today = Today(zone);
                var found = await _gw.ClassesAsync(today, today.AddDays(LookAheadDays), new[] { classId }, ct2);
                var c = found.Items.FirstOrDefault(x => x.Id == classId)
                    ?? throw new StudioException(404, $"There is no class {classId} in the timetable.");
                if (operatorBooking)
                {
                    if (c.IsCanceled == true) throw new StudioException(409, "The class is cancelled.");
                    if (c.StartDateTime is null || Stamp(c.StartDateTime.Value, zone) <= DateTimeOffset.UtcNow)
                        throw new StudioException(409, "The class has already started.");
                }
                else if (!IsOffered(c, DateTimeOffset.UtcNow, zone, out var why))
                    throw new StudioException(409, why);

                var visit = await _gw.AddToClassAsync(clientId, classId, ct2);
                if (visit?.Id is null) throw new StudioException(502, "The studio system did not confirm the booking.");
                return new ClassBookingDto(visit.Id.Value, classId, Fmt(Stamp(c.StartDateTime!.Value, zone)), Fmt(Stamp(c.EndDateTime!.Value, zone)));
            }, ct);
    }

    // ---- 3. book an appointment -----------------------------------------------------------------------------

    public async Task<AppointmentBookingDto> BookAppointmentAsync(string user, int? sessionTypeId, string? startTime,
        long? staffId, int? locationId, ClientProfile? profile, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (startTime is null || !System.Text.RegularExpressions.Regex.IsMatch(startTime.Trim(), @"^\d{4}-\d{2}-\d{2}T.*(Z|[+-]\d{2}:?\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || !DateTimeOffset.TryParse(startTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startInstant))
            throw new StudioException(400, "'startTime' must be an ISO-8601 date-time with a UTC offset.");
        var cid = await EnsureClientAsync(user, profile, ct);
        var zone = await _gw.ZoneAsync(ct);
        var st = await OfferedSessionTypeAsync(sessionTypeId.Value, ct);
        var wall = TimeZoneInfo.ConvertTime(startInstant, zone).DateTime;
        var start = StampWall(wall, zone);
        if (start.ToUniversalTime() != startInstant.ToUniversalTime())
            throw new StudioException(400, "'startTime' does not exist on the studio's clock.");
        var minutes = st.DefaultTimeLength ?? 60;

        return await _converge.Once<AppointmentBookingDto>($"appt:{cid}:{st.Id}:{startInstant.UtcTicks}",
            async ct2 =>
            {
                var day = DateOnly.FromDateTime(wall);
                var appts = await _gw.AppointmentsAsync(cid, day, day, null, ct2);
                var a = appts.Items.FirstOrDefault(x => x.Id is not null && x.SessionTypeId == st.Id && x.StartDateTime is not null
                    && Stamp(x.StartDateTime.Value, zone).UtcTicks == start.UtcTicks && !IsCancelled(x.Status));
                return a is null ? null : ToDto(a, st.Id!.Value, minutes, zone);
            },
            async ct2 =>
            {
                if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "That time has already passed.");
                var day = DateOnly.FromDateTime(wall);
                var avail = await _gw.BookableAsync(st.Id!.Value, day, ct2);
                var slot = avail.Items.FirstOrDefault(a => a.StartDateTime is not null && a.Staff?.Id is not null
                    && (staffId is null || a.Staff.Id == staffId)
                    && (locationId is null || a.Location?.Id == locationId)
                    && a.StartDateTime.Value.DateTime <= wall
                    && (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime >= wall);
                if (slot is null)
                    throw new StudioException(409, "No trainer can take a session of that type at that time.");
                var appt = await _gw.AddAppointmentAsync(new AddAppointmentRequest
                {
                    ClientId = cid,
                    LocationId = slot.Location?.Id ?? throw new StudioException(502, "The studio system gave no location for that time."),
                    SessionTypeId = st.Id,
                    StaffId = slot.Staff!.Id,
                    StartDateTime = start,
                    ApplyPayment = false,
                }, ct2);
                if (appt?.Id is null) throw new StudioException(502, "The studio system did not confirm the booking.");
                return ToDto(appt, st.Id!.Value, minutes, zone, start, slot.Staff.Id, slot.Location.Id);
            }, ct);
    }

    private static bool IsCancelled(Status? s) => s is not null && (s == Status.Cancelled || s == Status.LateCancelled);

    private static AppointmentBookingDto ToDto(Appointment a, int typeId, int minutes, TimeZoneInfo zone,
        DateTimeOffset? start = null, long? staff = null, int? loc = null)
    {
        var s = a.StartDateTime is { } sv ? Stamp(sv, zone) : start!.Value;
        var e = a.EndDateTime is { } ev ? Stamp(ev, zone) : s.AddMinutes(minutes);
        return new AppointmentBookingDto(a.Id!.Value, a.SessionTypeId ?? typeId, a.StaffId ?? staff, a.LocationId ?? loc, Fmt(s), Fmt(e));
    }

    // ---- 4. cancel ------------------------------------------------------------------------------------------

    /// <summary>
    /// Only ever acts on a booking found in the caller's own schedule. A booking that is not there is already
    /// cancelled (Mindbody drops cancelled visits from the schedule), so a repeated cancel is a success too.
    /// </summary>
    public async Task CancelClassBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var cid = await ExistingClientAsync(user, ct);
        if (cid is null) return; // no client, no booking: nothing to cancel
        if (bookingId > int.MaxValue || bookingId <= 0) return;
        var zone = await _gw.ZoneAsync(ct);
        await _converge.Once<object>($"cancel-class:{cid}:{bookingId}",
            async ct2 =>
            {
                var today = Today(zone);
                var visits = await _gw.ScheduleAsync(cid, today.AddDays(-1), today.AddDays(LookAheadDays), ct2);
                return visits.Items.Any(v => v.Id == bookingId && v.LateCancelled != true) ? null : new object();
            },
            async ct2 =>
            {
                var today = Today(zone);
                var visits = await _gw.ScheduleAsync(cid, today.AddDays(-1), today.AddDays(LookAheadDays), ct2);
                var v = visits.Items.First(x => x.Id == bookingId);
                if (v.ClassId is null) throw new StudioException(404, "That is not a class booking.");
                await _gw.RemoveFromClassAsync(cid, v.ClassId.Value, (int)bookingId, ct2);
                return new object();
            }, ct);
    }

    public async Task CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct)
    {
        var cid = await ExistingClientAsync(user, ct);
        if (cid is null) return;
        if (bookingId > int.MaxValue || bookingId <= 0) return;
        var zone = await _gw.ZoneAsync(ct);
        await _converge.Once<object>($"cancel-appt:{cid}:{bookingId}",
            async ct2 =>
            {
                var a = await OwnAppointmentAsync(cid, bookingId, zone, ct2);
                return a is null || IsCancelled(a.Status) ? new object() : null;
            },
            async ct2 =>
            {
                await _gw.CancelAppointmentAsync(bookingId, ct2);
                return new object();
            }, ct);
    }

    private async Task<Appointment?> OwnAppointmentAsync(string cid, long id, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = Today(zone);
        var list = await _gw.AppointmentsAsync(cid, today.AddDays(-30), today.AddDays(LookAheadDays), new[] { (int)id }, ct);
        return list.Items.FirstOrDefault(a => a.Id == id && string.Equals(a.ClientId, cid, StringComparison.OrdinalIgnoreCase));
    }

    // ---- 5. trainers ----------------------------------------------------------------------------------------

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var w = await _gw.StaffAsync(ct);
        var list = w.Items.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone,
            s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active)).ToList();
        return new TrainerListResponse(list, w.Total ?? list.Count, w.IsTruncated);
    }
}
