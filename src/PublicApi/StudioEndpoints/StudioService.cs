using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using M = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(int Id, string? Name, string? Description, string? Trainer, int? LocationId,
    string? Location, string StartTime, string EndTime, int? SpotsLeft);

public record ClassListDto(IReadOnlyList<StudioClassDto> Classes, string From, string To, bool Truncated);

public record SlotDto(string StartTime, string EndTime);

public record SlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<SlotDto> Slots, string From, string To);

public record BookingDto(string BookingId, string Kind, string ClientId, string StartTime, string? EndTime,
    int? ClassId, int? SessionTypeId, long? TrainerId, string Status);

public record CancelledDto(string BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int? TotalResults);

/// <summary>The details the studio asks of every new client; needed only with the first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public sealed class StudioService
{
    private const int MaxPages = 50;
    private const int PageSize = 100;
    private const int MaxSlotDays = 400;

    private readonly MindbodyGateway _mb;
    private readonly Converge _converge;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, Converge converge, TimeProvider time, ILogger<StudioService> logger)
    {
        _mb = mb;
        _converge = converge;
        _time = time;
        _logger = logger;
    }

    // ================================================================ time helpers

    /// <summary>Mindbody sends class/availability times as site-local wall clock with no offset.
    /// The SDK stamps them with this machine's offset, so only the wall clock is meaningful.</summary>
    private static DateTime Wall(DateTimeOffset? wire) => wire!.Value.DateTime;

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max()
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    private static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>A site wall-clock value as the API wants it in a request.</summary>
    /// <remarks>Sent with the site's own offset: the studio reads an offset as an instant and converts it to
    /// site time, so only the site's offset leaves the wall-clock day unchanged.</remarks>
    private DateTimeOffset ToWire(DateTime wall) =>
        AtSite(wall, _mb.CachedZone ?? throw new InvalidOperationException("site zone not loaded"));

    private static DateTime SiteNow(TimeProvider time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime;

    private static DateTime ParseDate(string? value, string name)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw StudioException.BadRequest($"'{name}' must be a date such as 2026-03-27.");
        // a plain date carries its own day; a date-time keeps the calendar day the caller wrote
        return parsed.Date;
    }

    // ================================================================ paging

    private static async Task<(List<T> Items, bool Truncated, int? Total)> PageAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        int offset = 0, pages = 0;
        int? total = null;
        while (true)
        {
            var (items, t) = await fetch(PageSize, offset);
            total = t ?? total;
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += count;
            if (count == 0 || (total.HasValue && offset >= total.Value)) return (all, false, total);
            if (++pages >= MaxPages) return (all, true, total);
        }
    }

    // ================================================================ identity

    public static string StudioClientIdFor(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash)[..16];
    }

    private async Task<string?> FindClient(string clientId, CancellationToken ct)
    {
        var resp = await _mb.Read((tok, ro, c) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestClientIDs = [clientId],
            RequestIncludeInactive = true,
        }, ro, c), ct);
        foreach (var cl in resp.Clients ?? [])
            if (string.Equals(cl.Id, clientId, StringComparison.OrdinalIgnoreCase)) return cl.Id;
        return null;
    }

    private async Task<string> RequireExistingClient(string username, CancellationToken ct, string whose = "You")
    {
        var id = StudioClientIdFor(username);
        if (await FindClient(id, ct) is null)
            throw StudioException.NotFound($"{whose} {(whose == "You" ? "are" : "is")} not a studio client yet; a first booking creates the client.");
        return id;
    }

    private async Task<string> EnsureClient(string username, StudioClientDetails? d, CancellationToken ct)
    {
        var id = StudioClientIdFor(username);
        var found = await _converge.Once("client:" + id,
            async c => await FindClient(id, c),
            async c =>
            {
                var req = await ValidateNewClient(username, id, d, c);
                var resp = await _mb.Write((tok, ro, cc) => _mb.Client.ClientApi.AddClient(
                    new AddClientOperationRequest { SiteId = _mb.SiteId, Authorization = tok, Body = req }, ro, cc), c);
                if (resp.Client is null || resp.Client.Id is null)
                    throw new StudioException(502, "The studio did not return the new client.", true);
                _logger.LogInformation("Created studio client {ClientId}", id);
                return resp.Client.Id ?? id;
            }, ct);
        return found;
    }

    private async Task<M.AddClientRequest> ValidateNewClient(string username, string id, StudioClientDetails? d,
        CancellationToken ct)
    {
        await _mb.GetZoneAsync(ct);
        var missing = new List<string>();
        void Need(string? v, string n) { if (string.IsNullOrWhiteSpace(v)) missing.Add(n); }
        Need(d?.FirstName, "firstName"); Need(d?.LastName, "lastName");
        Need(d?.AddressLine1, "addressLine1"); Need(d?.City, "city"); Need(d?.State, "state");
        Need(d?.PostalCode, "postalCode"); Need(d?.BirthDate, "birthDate"); Need(d?.MobilePhone, "mobilePhone");
        Need(d?.ReferredBy, "referredBy");
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw StudioException.BadRequest(
                "This is your first booking, so the studio needs more about you: " + string.Join(", ", missing) + ".");

        if (!DateTime.TryParse(d!.BirthDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth))
            throw StudioException.BadRequest("birthDate must be a date such as 1990-04-23.");
        if (birth.Date >= DateTime.UtcNow.Date)
            throw StudioException.BadRequest("birthDate must be in the past.");

        var referrals = await _mb.Read((tok, ro, c) => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = tok }, ro, c), ct);
        var referral = (referrals.ReferralTypes ?? []).FirstOrDefault(r =>
            string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        var (locations, truncated, _) = await PageAll<M.Location>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _mb.SiteId, Authorization = tok, RequestLimit = limit, RequestOffset = offset }, ro, c), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
        {
            if (truncated) throw new StudioException(503, "Could not verify the home location; try again.");
            throw StudioException.BadRequest("homeLocationId must be one of the studio's locations: "
                + string.Join(", ", locations.Select(l => $"{l.Id} ({l.Name})")) + ".");
        }

        return new M.AddClientRequest
        {
            NewId = id,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = username.Contains('@') ? username.Trim() : null,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = ToWire(birth.Date),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new M.Location { Id = location.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false,
        };
    }

    // ================================================================ 1. classes

    private static bool Offered(M.Class c, DateTime siteNow) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable != false
        && c.StartDateTime.HasValue && Wall(c.StartDateTime) > siteNow;

    public async Task<ClassListDto> ListClasses(string username, string? from, string? to, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var now = SiteNow(_time, zone);
        var start = from is null ? now.Date : ParseDate(from, "from");
        var end = to is null ? start.AddDays(7) : ParseDate(to, "to");
        if (to is not null && from is null) start = now.Date;
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((end - start).TotalDays > 90) throw StudioException.BadRequest("Ask for at most 90 days of classes at a time.");

        var viewer = StudioClientIdFor(username);
        var viewerExists = await FindClient(viewer, ct) is not null;

        var (classes, truncated, _) = await PageAll<M.Class>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestStartDateTime = ToWire(start),
                RequestEndDateTime = ToWire(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = viewerExists ? viewer : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

        var windowEnd = end.AddDays(1);
        var list = classes
            .Where(c => c.StartDateTime.HasValue && c.EndDateTime.HasValue
                        && Wall(c.StartDateTime) >= start && Wall(c.StartDateTime) < windowEnd && Offered(c, now))
            .OrderBy(c => Wall(c.StartDateTime)).ThenBy(c => c.Id)
            .Select(c => ToDto(c, zone)).ToList();
        return new ClassListDto(list, start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"), truncated);
    }

    private static StudioClassDto ToDto(M.Class c, TimeZoneInfo zone) => new(
        c.Id ?? 0, c.ClassDescription?.Name, c.ClassDescription?.Description,
        c.Staff?.DisplayName ?? c.Staff?.Name, c.Location?.Id, c.Location?.Name,
        Iso(AtSite(Wall(c.StartDateTime), zone)), Iso(AtSite(Wall(c.EndDateTime), zone)),
        c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null);

    // ================================================================ 2. session times

    private async Task<M.SessionType> RequireSessionType(int id, CancellationToken ct)
    {
        var (types, truncated, _) = await PageAll<M.SessionType>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var type = types.FirstOrDefault(t => t.Id == id && t.Type is { } k && k.Is("Appointment"));
        if (type is null)
        {
            if (truncated) throw new StudioException(503, "Could not verify the session type; try again.");
            throw StudioException.BadRequest("sessionTypeId is not a one-to-one session type the studio offers online.");
        }
        return type;
    }

    private async Task<HashSet<TimeSpan>> StartGrid(int sessionTypeId, CancellationToken ct)
    {
        var grid = new HashSet<TimeSpan>();
        var (pageItems, truncated, _) = await PageAll<string>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
                new GetActiveSessionTimesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, ro, c), ct);
            // the per-type list is never paginated: take it whole from whichever page carries it
            foreach (var per in r.SessionTypeActiveSessionTimes ?? [])
                if (per.SessionTypeId == sessionTypeId)
                    foreach (var s in per.ActiveSessionTimes ?? [])
                        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t)) grid.Add(t);
            return (r.ActiveSessionTimes, r.PaginationResponse?.TotalResults);
        });
        foreach (var s in pageItems)
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t)) grid.Add(t);
        if (truncated) throw new StudioException(503, "The list of session times is too long to read completely; try again.");
        return grid;
    }

    public async Task<SlotListDto> ListSlots(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
        var start = ParseDate(from, "from");
        var end = ParseDate(to, "to");
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((end - start).TotalDays >= MaxSlotDays)
            throw StudioException.BadRequest($"Ask for at most {MaxSlotDays} days of session times at a time.");

        var zone = await _mb.GetZoneAsync(ct);
        var type = await RequireSessionType(sessionTypeId.Value, ct);
        var grid = (await StartGrid(sessionTypeId.Value, ct)).OrderBy(t => t).ToList();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var now = SiteNow(_time, zone);

        var slots = new List<SlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
            foreach (var t in grid)
            {
                var wall = day + t;
                if (zone.IsInvalidTime(wall) || wall <= now) continue;
                var s = AtSite(wall, zone);
                slots.Add(new SlotDto(Iso(s), Iso(s.Add(length))));
            }
        return new SlotListDto(sessionTypeId.Value, type.Name, slots, start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"));
    }

    // ================================================================ 3a. class booking

    private static bool IsActive(M.Visit v) =>
        v.LateCancelled != true
        && !(v.AppointmentStatus is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")))
        && !(v.Action is { } a && a.Is("Removed"));

    private async Task<M.Class?> FindClass(int classId, bool admin, string? viewer, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteNow(_time, zone).Date;
        var r = await _mb.Read((tok, ro, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestClassIds = [classId],
            RequestStartDateTime = ToWire(today.AddDays(-1)),
            RequestEndDateTime = ToWire(today.AddDays(400)),
            RequestSchedulingWindow = admin ? null : true,
            RequestClientId = admin ? null : viewer,
            RequestLimit = 10,
        }, ro, c), ct);
        return (r.Classes ?? []).FirstOrDefault(c => c.Id == classId);
    }

    /// <summary>The caller's visits around a day (the studio lists only visits that still stand).</summary>
    private async Task<List<M.Visit>> ClientVisitsAround(string clientId, DateTime day, CancellationToken ct)
    {
        await _mb.GetZoneAsync(ct);
        var (visits, truncated, _) = await PageAll<M.Visit>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = ToWire(day.Date.AddDays(-1)),
                RequestEndDate = ToWire(day.Date.AddDays(1)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw new StudioException(503, "Could not check your bookings completely; try again.");
        return visits;
    }

    private async Task<M.Visit?> FindClassVisit(string clientId, int classId, DateTime classWall, CancellationToken ct) =>
        (await ClientVisitsAround(clientId, classWall, ct))
            .FirstOrDefault(v => v.ClassId == classId && v.ClientId == clientId && IsActive(v));

    private static string BookingMac(string clientId, int classId, long visitId)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("studio-booking|" + AuthorizationConstants.JWT_SECRET_KEY));
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{clientId}|{classId}|{visitId}"));
        return Convert.ToHexString(mac)[..12];
    }

    /// <summary>
    /// A class booking id names the class, the visit and the class day, and is bound to its owner: the studio
    /// forgets a cancelled visit, so the id itself is what lets a repeated cancel be told apart from somebody
    /// else's (or a made-up) booking.
    /// </summary>
    private static string ClassBookingId(string clientId, int classId, long visitId, DateTime classWall) =>
        $"{classId}-{visitId}-{classWall:yyyyMMdd}-{BookingMac(clientId, classId, visitId)}";

    public async Task<BookingDto> BookClass(string username, int? classId, StudioClientDetails? details,
        CancellationToken ct)
    {
        if (classId is null) throw StudioException.BadRequest("classId is required.");
        var clientId = await EnsureClient(username, details, ct);
        return await BookClassFor(clientId, classId.Value, admin: false, ct);
    }

    public async Task<BookingDto> BookClassForShopper(string? shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        if (classId is null) throw StudioException.BadRequest("classId is required.");
        var clientId = await RequireExistingClient(shopper, ct, "That shopper");
        return await BookClassFor(clientId, classId.Value, admin: true, ct);
    }

    private async Task<BookingDto> BookClassFor(string clientId, int classId, bool admin, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var cls = await FindClass(classId, admin, clientId, ct);

        BookingDto Dto(M.Class c, long visitId) => new(ClassBookingId(clientId, classId, visitId, Wall(c.StartDateTime)), "class", clientId,
            Iso(AtSite(Wall(c.StartDateTime), zone)), Iso(AtSite(Wall(c.EndDateTime), zone)),
            classId, null, c.Staff?.Id, "Booked");

        if (cls is null || !cls.StartDateTime.HasValue)
            throw StudioException.NotFound("That class is not in the studio's timetable" + (admin ? "." : " or is not open for booking."));

        return await _converge.Once($"class:{clientId}:{classId}",
            async c =>
            {
                var v = await FindClassVisit(clientId, classId, Wall(cls.StartDateTime), c);
                return v?.Id is { } id ? Dto(cls, id) : null;
            },
            async c =>
            {
                var now = SiteNow(_time, zone);
                if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
                if (!admin && cls.Active == false) throw StudioException.NotFound("That class is not offered to shoppers.");
                if (Wall(cls.EndDateTime ?? cls.StartDateTime) <= now) throw StudioException.Conflict("That class is over.");
                if (!admin && Wall(cls.StartDateTime) <= now) throw StudioException.Conflict("That class has already started.");
                if (!admin && cls.IsAvailable == false)
                    throw StudioException.Conflict("That class is full or you cannot book it.");

                var resp = await _mb.Write((tok, ro, cc) => _mb.Client.ClassApi.AddClientToClass(
                    new AddClientToClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new M.AddClientToClassRequest
                        {
                            ClientId = clientId,
                            ClassId = classId,
                            Waitlist = false,
                            RequirePayment = false,
                            SendEmail = false,
                        },
                    }, ro, cc), c);
                if (resp.Visit?.WaitlistEntryId is not null)
                    throw StudioException.Conflict("That class is full; you were not booked.");
                if (resp.Visit?.Id is not { } visitId)
                    throw new StudioException(502, "The studio did not confirm the booking.", true);
                _logger.LogInformation("Booked client {ClientId} into class {ClassId}", clientId, classId);
                return Dto(cls, visitId);
            }, ct);
    }

    // ================================================================ 3b. appointment booking

    private static string AppointmentKey(string clientId, int sessionTypeId, DateTime wall)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId}|{sessionTypeId}|{wall:yyyyMMddHHmm}"));
        return "eshop-" + Convert.ToHexString(hash)[..24];
    }

    private static bool IsActive(M.Appointment a) =>
        !(a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")));

    private async Task<List<M.Appointment>> ClientAppointments(string clientId, DateTime from, DateTime to,
        IReadOnlyList<int>? ids, CancellationToken ct)
    {
        await _mb.GetZoneAsync(ct);
        var (items, truncated, _) = await PageAll<M.Appointment>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = tok,
                    RequestClientId = clientId,
                    RequestAppointmentIds = ids,
                    RequestStartDate = ToWire(from),
                    RequestEndDate = ToWire(to),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, ro, c), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw new StudioException(503, "Could not read your bookings completely; try again.");
        return items;
    }

    public async Task<BookingDto> BookAppointment(string username, int? sessionTypeId, DateTimeOffset? startTime,
        long? staffId, StudioClientDetails? details, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (startTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 with its UTC offset).");
        var zone = await _mb.GetZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(startTime.Value, zone).DateTime;
        if (wall.Second != 0 || wall.Millisecond != 0) wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, 0);
        var sessionType = sessionTypeId.Value;

        var clientId = await EnsureClient(username, details, ct);
        var key = AppointmentKey(clientId, sessionType, wall);

        BookingDto Dto(M.Appointment a) => new((a.Id ?? 0).ToString(CultureInfo.InvariantCulture), "appointment", clientId,
            Iso(AtSite(Wall(a.StartDateTime ?? ToWire(wall)), zone)),
            a.EndDateTime.HasValue ? Iso(AtSite(Wall(a.EndDateTime), zone)) : null,
            null, a.SessionTypeId ?? sessionType, a.StaffId, a.Status?.Value ?? "Booked");

        return await _converge.Once($"appt:{key}",
            async c =>
            {
                var existing = await ClientAppointments(clientId, wall.Date, wall.Date, null, c);
                var hit = existing.FirstOrDefault(a => a.PartnerExternalId == key && IsActive(a) && a.Id.HasValue);
                return hit is null ? null : Dto(hit);
            },
            async c =>
            {
                var type = await RequireSessionType(sessionType, c);
                if (type.ResourceRequired == true)
                    throw StudioException.BadRequest("That session needs a room or resource; ask the front desk to book it.");
                if (wall <= SiteNow(_time, zone)) throw StudioException.BadRequest("startTime must be in the future.");
                var grid = await StartGrid(sessionType, c);
                // a type with no configured start increments is bookable wherever a trainer is free
                if (grid.Count > 0 && !grid.Contains(wall.TimeOfDay))
                    throw StudioException.BadRequest("That is not a time a session of this type can start.");

                var (items, truncated, _) = await PageAll<M.Availability>(async (limit, offset) =>
                {
                    var r = await _mb.Read((tok, ro, cc) => _mb.Client.AppointmentApi.GetBookableItems(
                        new GetBookableItemsOperationRequest
                        {
                            SiteId = _mb.SiteId,
                            Authorization = tok,
                            RequestSessionTypeIds = [sessionType],
                            RequestStartDate = ToWire(wall.Date),
                            RequestEndDate = ToWire(wall.Date),
                            RequestStaffIds = staffId.HasValue ? [staffId.Value] : null,
                            RequestLimit = limit,
                            RequestOffset = offset,
                        }, ro, cc), c);
                    return (r.Availabilities, r.PaginationResponse?.TotalResults);
                });
                var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
                var slot = items.FirstOrDefault(a =>
                    a.StartDateTime.HasValue && a.Staff?.Id is not null && a.Location?.Id is not null
                    && Wall(a.StartDateTime) <= wall
                    && wall <= (a.BookableEndDateTime.HasValue ? Wall(a.BookableEndDateTime)
                                : Wall(a.EndDateTime ?? a.StartDateTime).Subtract(length))
                    && (!staffId.HasValue || a.Staff.Id == staffId));
                if (slot is null)
                {
                    if (truncated) throw new StudioException(503, "Could not check trainer availability; try again.");
                    throw StudioException.Conflict("No trainer is free at that time.");
                }

                var resp = await _mb.Write((tok, ro, cc) => _mb.Client.AppointmentApi.AddAppointment(
                    new AddAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new M.AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = slot.Location!.Id!.Value,
                            SessionTypeId = sessionType,
                            StaffId = slot.Staff!.Id,
                            StartDateTime = ToWire(wall),
                            PartnerExternalId = key,
                            SendEmail = false,
                        },
                    }, ro, cc), c);
                if (resp.Appointment?.Id is null)
                    throw new StudioException(502, "The studio did not confirm the appointment.", true);
                _logger.LogInformation("Booked client {ClientId} into session type {Type}", clientId, sessionType);
                return Dto(resp.Appointment with { EndDateTime = resp.Appointment.EndDateTime ?? ToWire(wall + length) });
            }, ct);
    }

    // ================================================================ 4. cancel

    public async Task<CancelledDto> CancelClassBooking(string username, string bookingId, CancellationToken ct)
    {
        var notYours = StudioException.NotFound("You have no class booking with that id.");
        var clientId = await RequireExistingClient(username, ct);
        var parts = (bookingId ?? "").Split('-');
        if (parts.Length != 4
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var classId)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var visitId)
            || !DateTime.TryParseExact(parts[2], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[3].ToUpperInvariant()),
                   Encoding.ASCII.GetBytes(BookingMac(clientId, classId, visitId))))
            throw notYours;
        var done = new CancelledDto(bookingId!, "Cancelled");

        async Task<bool> Standing(CancellationToken c) =>
            (await ClientVisitsAround(clientId, day, c)).Any(v => v.Id == visitId && v.ClientId == clientId && IsActive(v));

        if (!await Standing(ct)) return done;     // the studio forgets a cancelled visit: already cancelled

        return await _converge.Once($"cancel-class:{clientId}:{bookingId}",
            async c => await Standing(c) ? null : done,
            async c =>
            {
                await _mb.Write((tok, ro, cc) => _mb.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new M.RemoveClientFromClassRequest
                        {
                            ClassId = classId,
                            ClientId = clientId,
                            VisitId = (int)visitId,
                            LateCancel = false,
                            SendEmail = false,
                        },
                    }, ro, cc), c);
                _logger.LogInformation("Cancelled class booking {BookingId} of {ClientId}", bookingId, clientId);
                return done;
            }, ct);
    }

    public async Task<CancelledDto> CancelAppointmentBooking(string username, string bookingIdText, CancellationToken ct)
    {
        if (!long.TryParse(bookingIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var bookingId))
            throw StudioException.NotFound("You have no appointment booking with that id.");
        var clientId = await RequireExistingClient(username, ct);
        var zone = await _mb.GetZoneAsync(ct);
        var today = SiteNow(_time, zone).Date;

        async Task<M.Appointment?> Lookup(CancellationToken c)
        {
            var list = await ClientAppointments(clientId, today.AddDays(-60), today.AddDays(400), null, c);
            return list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
        }

        _ = await Lookup(ct) ?? throw StudioException.NotFound("You have no appointment booking with that id.");
        var done = new CancelledDto(bookingIdText, "Cancelled");
        return await _converge.Once($"cancel-appt:{clientId}:{bookingId}",
            async c => await Lookup(c) is { } a && !IsActive(a) ? done : null,
            async c =>
            {
                await _mb.Write((tok, ro, cc) => _mb.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = tok,
                        Body = new M.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, ro, cc), c);
                _logger.LogInformation("Cancelled appointment {BookingId} of {ClientId}", bookingId, clientId);
                return done;
            }, ct);
    }

    // ================================================================ 5. trainers

    public async Task<TrainerListDto> ListTrainers(CancellationToken ct)
    {
        var (staff, truncated, total) = await PageAll<M.Staff>(async (limit, offset) =>
        {
            var r = await _mb.Read((tok, ro, c) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var trainers = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        if (trainers.Count > 0 && trainers.All(t => t.Email is null && t.MobilePhone is null && t.HomePhone is null && t.WorkPhone is null && t.Address is null))
            _logger.LogWarning("Staff contact details are empty; the studio staff user may lack permission to view them");
        return new TrainerListDto(trainers, truncated, total);
    }
}
