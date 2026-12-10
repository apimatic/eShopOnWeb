using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed record ShopperIdentity(string UserName, string? Email);

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class BookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public sealed record ClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    long? TrainerId, string? TrainerName, int? Capacity, int? Booked);
public sealed record ClassListDto(string From, string To, IReadOnlyList<ClassDto> Classes, bool Truncated, int TotalResults, int NextOffset);
public sealed record SlotDto(string StartTime, string EndTime);
public sealed record SlotListDto(int SessionTypeId, string From, string To, IReadOnlyList<SlotDto> Slots, bool Truncated, string? NextFrom);
public sealed record ClassBookingDto(long BookingId, int ClassId, string? Name, string StartTime, string EndTime);
public sealed record AppointmentBookingDto(long BookingId, int SessionTypeId, long? StaffId, int? LocationId, string StartTime, string EndTime);
public sealed record CancelDto(long BookingId, string Status);
public sealed record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, bool? Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl);
public sealed record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int TotalResults, int NextOffset, bool ContactDetailsMissing);

internal sealed record ClientRef(string Id);

public sealed class StudioService
{
    private const int MaxDays = 366;
    private const int MaxListPages = 20;
    private const int MaxSlots = 20000;
    private static readonly TimeSpan DoneCancelRetention = TimeSpan.FromHours(24);

    private readonly StudioGateway _g;
    private readonly Converge _converge;
    // Cancelled visits/appointments vanish from the studio's records, so a resent cancel is recognised from this
    // short-lived note of the ones this process has carried out. It only ever turns a "not found" into the success.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cancelled = new();

    public StudioService(StudioGateway gateway, Converge converge)
    {
        _g = gateway;
        _converge = converge;
    }

    // ---------------------------------------------------------------- time helpers

    /// <summary>
    /// A studio wall-clock value. The studio sends class and appointment times without an offset, in its own time zone, and the
    /// SDK attaches whatever offset the host machine has: only the clock part is the studio's, so the offset must be ignored.
    /// </summary>
    private static DateTime Wall(DateTimeOffset v) => DateTime.SpecifyKind(v.DateTime, DateTimeKind.Unspecified);

    private static DateTimeOffset At(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall)) offset = zone.GetAmbiguousTimeOffsets(wall).Max();   // the earlier of the two
        else offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    private static string Iso(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset NoonUtc(DateOnly d) => new(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);

    private DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_g.Clock.GetUtcNow(), zone).DateTime);

    private static bool TryParseDay(string? s, TimeZoneInfo zone, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return true;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto) && HasOffset(s))
        {
            day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
            return true;
        }
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            day = DateOnly.FromDateTime(dt);
            return true;
        }
        return false;
    }

    private static bool HasOffset(string s) => Regex.IsMatch(s, @"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase);

    private (DateOnly From, DateOnly To) Range(string? from, string? to, TimeZoneInfo zone)
    {
        DateOnly f, t;
        var today = Today(zone);
        if (string.IsNullOrWhiteSpace(from)) f = today;
        else if (!TryParseDay(from, zone, out f)) throw Bad("invalid_from", "'from' must be a date such as 2026-03-01.");
        if (string.IsNullOrWhiteSpace(to)) t = string.IsNullOrWhiteSpace(from) ? today.AddDays(7) : f.AddDays(7);
        else if (!TryParseDay(to, zone, out t)) throw Bad("invalid_to", "'to' must be a date such as 2026-03-08.");
        if (t < f) throw Bad("invalid_range", "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxDays) throw Bad("range_too_large", $"The range may not exceed {MaxDays} days.");
        return (f, t);
    }

    private static StudioException Bad(string reason, string message) => new(400, reason, message);

    // ---------------------------------------------------------------- 1. classes

    public async Task<ClassListDto> ListClasses(string? from, string? to, CancellationToken ct)
    {
        var zone = await _g.GetZoneAsync(ct);
        var (f, t) = Range(from, to, zone);
        var now = _g.Clock.GetUtcNow();
        var (items, complete, total, next) = await StudioGateway.ReadPages<Class>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestStartDateTime = NoonUtc(f),
                RequestEndDateTime = NoonUtc(t),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.Classes, r.PaginationResponse);
        }, MaxListPages, ct);

        var list = items
            .Where(c => c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null)
            .Where(c => c.IsCanceled != true && c.Active != false)
            .Where(c => At(zone, Wall(c.EndDateTime!.Value)) > now)
            .Where(c => !IsFull(c))
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new ClassListDto(f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"), list, !complete, total, next);
    }

    private static bool IsFull(Class c)
    {
        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max) return true;
        if (c.WebCapacity is int wmax && wmax > 0 && c.WebBooked is int wb && wb >= wmax) return true;
        return false;
    }

    private static ClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var trainer = c.Staff;
        var trainerName = trainer is null ? null : (trainer.DisplayName ?? trainer.Name ?? $"{trainer.FirstName} {trainer.LastName}".Trim());
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name,
            Iso(At(zone, Wall(c.StartDateTime!.Value))), Iso(At(zone, Wall(c.EndDateTime!.Value))),
            c.Location?.Id, c.Location?.Name, trainer?.Id, trainerName, c.MaxCapacity, c.TotalBooked);
    }

    // ---------------------------------------------------------------- 2. session times

    public async Task<SlotListDto> ListSlots(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw Bad("session_type_required", "'sessionTypeId' is required.");
        var zone = await _g.GetZoneAsync(ct);
        var (f, t) = Range(from, to, zone);
        var type = await GetAppointmentType(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0)
            throw new StudioException(422, "session_length_unknown", "The studio has not set a length for this session type.");

        var r = await _g.Call(false, (tok, o, cc) => _g.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = tok,
            RequestSessionTypeIds = new[] { sessionTypeId.Value },
        }, o, cc), ct);
        var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? new List<string>();
        var starts = new List<TimeOnly>();
        foreach (var s in times)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var to1)) starts.Add(to1);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) starts.Add(TimeOnly.FromDateTime(dt));
        }
        starts = starts.Distinct().OrderBy(x => x).ToList();

        var slots = new List<SlotDto>();
        string? nextFrom = null;
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            if (slots.Count + starts.Count > MaxSlots) { nextFrom = day.ToString("yyyy-MM-dd"); break; }
            foreach (var s in starts)
            {
                var wall = day.ToDateTime(s);
                if (zone.IsInvalidTime(wall)) continue;   // does not exist on that day (clocks go forward)
                var start = At(zone, wall);
                var end = TimeZoneInfo.ConvertTime(start.AddMinutes(length.Value), zone);
                slots.Add(new SlotDto(Iso(start), Iso(end)));
            }
        }
        return new SlotListDto(sessionTypeId.Value, f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"), slots, nextFrom is not null, nextFrom);
    }

    private async Task<SessionType> GetAppointmentType(int id, CancellationToken ct)
    {
        var types = await StudioGateway.ReadAllForLookup<SessionType>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        var type = types.FirstOrDefault(s => s.Id == id);
        if (type is null) throw new StudioException(404, "session_type_not_found", "There is no such session type.");
        if (!string.Equals(type.Type, "Appointment", StringComparison.OrdinalIgnoreCase))
            throw Bad("not_an_appointment_type", "That session type is not a one-to-one session.");
        return type;
    }

    // ---------------------------------------------------------------- studio client

    public static string ClientIdFor(string userName) =>
        "ES" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant())))[..24];

    private async Task<ClientWithSuspensionInfo?> FindClient(string id, CancellationToken ct)
    {
        var r = await _g.Call(false, (tok, o, cc) => _g.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = tok,
            RequestClientIDs = new[] { id },
            RequestIncludeInactive = true,
        }, o, cc), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
    }

    /// <summary>The studio client of a shopper: found by the id derived from their eShop identity, created once if missing.</summary>
    private async Task<string> EnsureClient(ShopperIdentity who, BookingDetails? details, CancellationToken ct)
    {
        var id = ClientIdFor(who.UserName);
        var existing = await _converge.Once("client:" + id,
            async c =>
            {
                var found = await FindClient(id, c);
                if (found is null) return null;
                if (found.Active == false)
                    throw new StudioException(409, "client_inactive", "Your studio account is inactive, please contact the front desk.");
                return new ClientRef(id);
            },
            async c =>
            {
                await CreateClient(who, id, details, c);
                return new ClientRef(id);
            }, ct);
        return existing.Id;
    }

    private async Task CreateClient(ShopperIdentity who, string id, BookingDetails? d, CancellationToken ct)
    {
        d ??= new BookingDetails();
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
            throw new StudioException(400, "client_details_required",
                "This is your first booking: the studio needs " + string.Join(", ", missing) + ".");

        if (!TryParseBirthDate(d.DateOfBirth!, out var birth) || birth > DateOnly.FromDateTime(_g.Clock.GetUtcNow().UtcDateTime))
            throw Bad("invalid_date_of_birth", "'dateOfBirth' must be a date in the past such as 1990-05-17.");

        // Every value the studio keeps a list of must be one of that list.
        var locations = await StudioGateway.ReadAllForLookup<Location>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw Bad("invalid_home_location", "'homeLocationId' is not one of the studio's locations.");

        var referrals = await _g.Call(false, (tok, o, cc) => _g.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = tok,
        }, o, cc), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(x => string.Equals(x, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw Bad("invalid_referred_by", "'referredBy' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? new List<string>()) + ".");

        var required = await _g.Call(false, (tok, o, cc) => _g.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _g.SiteId,
            Authorization = tok,
        }, o, cc), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "Address", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "HomeLocationId",
        };
        var unsupported = (required.RequiredClientFields ?? new List<string>()).Where(x => !supplied.Contains(x)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "client_field_unsupported", "The studio also requires " + string.Join(", ", unsupported) + ", which this app cannot collect.");

        // The eShop identity has a user name (normally the email address); names default from it.
        var email = !string.IsNullOrWhiteSpace(who.Email) ? who.Email : (who.UserName.Contains('@') ? who.UserName : null);
        var local = who.UserName.Contains('@') ? who.UserName[..who.UserName.IndexOf('@')] : who.UserName;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "eShop" : d.LastName.Trim();

        var response = await _g.Call(true, (tok, o, cc) => _g.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = tok,
            Body = new AddClientRequest
            {
                FirstName = first,
                LastName = last,
                NewId = id,
                Email = email,
                AddressLine1 = d.StreetAddress!.Trim(),
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.PostalCode!.Trim(),
                BirthDate = new DateTimeOffset(birth.Year, birth.Month, birth.Day, 0, 0, 0, TimeSpan.Zero),
                MobilePhone = d.MobilePhone!.Trim(),
                ReferredBy = referral,
                HomeLocation = new Location { Id = d.HomeLocationId },
            },
        }, o, cc), ct);
        if (response.Client?.Id is { } created && !string.Equals(created, id, StringComparison.Ordinal))
        {
            _g.Logger.LogError("The studio created client {Created} instead of the requested id", created);
            throw new StudioException(502, "studio_bad_response", "The studio service returned a response that could not be processed.");
        }
    }

    private static bool TryParseBirthDate(string s, out DateOnly d)
    {
        if (DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return true;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) { d = DateOnly.FromDateTime(dt); return true; }
        return false;
    }

    private async Task<string> ExistingClient(ShopperIdentity who, CancellationToken ct)
    {
        var id = ClientIdFor(who.UserName);
        var found = await FindClient(id, ct);
        if (found is null) throw new StudioException(404, "client_not_found", "There is no studio client for this shopper yet.");
        return id;
    }

    // ---------------------------------------------------------------- 3. book a class (5.. admin too)

    public async Task<ClassBookingDto> BookClass(ShopperIdentity who, BookingDetails? details, int? classId, bool asStaff, CancellationToken ct)
    {
        if (classId is null or <= 0) throw Bad("class_required", "'classId' is required.");
        var zone = await _g.GetZoneAsync(ct);
        var cls = await FindClass(classId.Value, zone, ct)
                  ?? throw new StudioException(404, "class_not_found", "There is no such class.");
        var clientId = await EnsureClient(who, details, ct);
        var day = DateOnly.FromDateTime(Wall(cls.StartDateTime!.Value));

        var booked = await _converge.Once($"class:{clientId}:{classId}",
            async c =>
            {
                var visit = await FindClassVisit(clientId, classId.Value, day, c);
                return visit is null ? null : ToBooking(visit.Id, cls, zone);
            },
            async c =>
            {
                CheckBookable(cls, zone, asStaff);
                var r = await _g.Call(true, (tok, o, cc) => _g.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = tok,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value, SendEmail = false },
                }, o, cc), c);
                if (r.Visit?.Id is null)
                    throw new StudioException(502, "studio_bad_response", "The studio service returned a response that could not be processed.");
                return ToBooking(r.Visit.Id, cls, zone);
            }, ct);
        return booked;
    }

    private void CheckBookable(Class cls, TimeZoneInfo zone, bool asStaff)
    {
        if (cls.IsCanceled == true) throw new StudioException(409, "class_cancelled", "This class has been cancelled.");
        if (asStaff) return;
        if (cls.Active == false) throw new StudioException(409, "class_not_bookable", "This class cannot be booked.");
        if (At(zone, Wall(cls.EndDateTime!.Value)) <= _g.Clock.GetUtcNow())
            throw new StudioException(409, "class_over", "This class has already finished.");
        if (IsFull(cls)) throw new StudioException(409, "class_full", "This class is full.");
    }

    private static ClassBookingDto ToBooking(long? visitId, Class cls, TimeZoneInfo zone) =>
        new(visitId!.Value, cls.Id!.Value, cls.ClassDescription?.Name,
            Iso(At(zone, Wall(cls.StartDateTime!.Value))), Iso(At(zone, Wall(cls.EndDateTime!.Value))));

    /// <summary>Finds a class of the timetable (from today onwards) by id, cancelled or not.</summary>
    private async Task<Class?> FindClass(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = Today(zone);
        var items = await StudioGateway.ReadAllForLookup<Class>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestClassIds = new[] { classId },
                RequestStartDateTime = NoonUtc(today),
                RequestEndDateTime = NoonUtc(today.AddDays(MaxDays)),
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.Classes, r.PaginationResponse);
        }, ct);
        var cls = items.FirstOrDefault(c => c.Id == classId);
        return cls is { StartDateTime: not null, EndDateTime: not null } ? cls : null;
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisit(string clientId, int classId, DateOnly day, CancellationToken ct)
    {
        var visits = await ClientSchedule(clientId, day, day, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.ClientId == clientId && v.LateCancelled != true);
    }

    private Task<List<VisitWithWaitlistInfo>> ClientSchedule(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        StudioGateway.ReadAllForLookup<VisitWithWaitlistInfo>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = NoonUtc(from),
                RequestEndDate = NoonUtc(to),
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.Visits, r.PaginationResponse);
        }, ct);

    // ---------------------------------------------------------------- 3. book an appointment

    public async Task<AppointmentBookingDto> BookAppointment(ShopperIdentity who, BookingDetails? details, int? sessionTypeId,
        string? startTime, long? staffId, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw Bad("session_type_required", "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(startTime)) throw Bad("start_time_required", "'startTime' is required.");
        var zone = await _g.GetZoneAsync(ct);
        if (!TryParseStart(startTime, zone, out var start))
            throw Bad("invalid_start_time", "'startTime' must be a date-time such as 2026-03-01T09:00:00-08:00.");
        if (start <= _g.Clock.GetUtcNow())
            throw new StudioException(409, "slot_in_the_past", "That time has already passed.");
        await GetAppointmentType(sessionTypeId.Value, ct);
        var clientId = await EnsureClient(who, details, ct);
        var wallStart = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        var day = DateOnly.FromDateTime(wallStart);

        return await _converge.Once($"appointment:{clientId}:{sessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmm}",
            async c =>
            {
                var appt = await FindAppointment(clientId, day, day, c, a =>
                    a.SessionTypeId == sessionTypeId && Wall(a.StartDateTime!.Value) == wallStart);
                return appt is null ? null : ToBooking(appt, zone);
            },
            async c =>
            {
                var slots = await StudioGateway.ReadAllForLookup<Availability>(async (offset, cc2) =>
                {
                    var r = await _g.Call(false, (tok, o, cc) => _g.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                    {
                        SiteId = _g.SiteId,
                        Authorization = tok,
                        RequestSessionTypeIds = new[] { sessionTypeId.Value },
                        RequestStartDate = NoonUtc(day),
                        RequestEndDate = NoonUtc(day),
                        RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                        RequestLimit = 100,
                        RequestOffset = offset,
                    }, o, cc), cc2);
                    return (r.Availabilities, r.PaginationResponse);
                }, c);
                var match = slots
                    .Where(a => a.StartDateTime is not null && a.BookableEndDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
                    .Where(a => start >= a.StartDateTime!.Value && start <= a.BookableEndDateTime!.Value)
                    .OrderBy(a => a.Staff!.Id)
                    .FirstOrDefault();
                if (match is null)
                    throw new StudioException(409, "slot_not_available", "No trainer is free at that time for that session type.");

                var r2 = await _g.Call(true, (tok, o, cc) => _g.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = match.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = match.Staff!.Id,
                        // The studio reads the clock part of this value as its own local time, whatever offset it carries.
                        StartDateTime = new DateTimeOffset(wallStart, TimeSpan.Zero),
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, o, cc), c);
                if (r2.Appointment?.Id is null)
                    throw new StudioException(502, "studio_bad_response", "The studio service returned a response that could not be processed.");
                // The times in this answer are not reliable (the studio converts the value it was sent); what was booked is
                // the requested start for the length it reports, which is also what a later look-up of the booking returns.
                var appt = r2.Appointment;
                var minutes = appt.Duration is > 0
                    ? appt.Duration.Value
                    : (appt.StartDateTime is { } s0 && appt.EndDateTime is { } e0 ? (int)(e0 - s0).TotalMinutes : 0);
                var startZ = TimeZoneInfo.ConvertTime(start, zone);
                return new AppointmentBookingDto(appt.Id!.Value, sessionTypeId.Value, appt.StaffId ?? match.Staff!.Id,
                    appt.LocationId ?? match.Location!.Id, Iso(startZ), Iso(startZ.AddMinutes(minutes)));
            }, ct);
    }

    private static bool TryParseStart(string s, TimeZoneInfo zone, out DateTimeOffset start)
    {
        start = default;
        s = s.Trim();
        if (HasOffset(s))
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out start);
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return false;
        if (zone.IsInvalidTime(wall)) return false;
        start = At(zone, wall);
        return true;
    }

    private static AppointmentBookingDto ToBooking(Appointment a, TimeZoneInfo zone)
    {
        var start = At(zone, Wall(a.StartDateTime!.Value));
        var end = a.EndDateTime is { } e ? At(zone, Wall(e)) : start.AddMinutes(a.Duration ?? 0);
        return new AppointmentBookingDto(a.Id!.Value, a.SessionTypeId ?? 0, a.StaffId, a.LocationId, Iso(start), Iso(end));
    }

    private static bool Live(Appointment a) =>
        a.Status is null || !(a.Status == Status.Cancelled || a.Status == Status.LateCancelled || a.Status == Status.NoShow);

    private async Task<Appointment?> FindAppointment(string clientId, DateOnly from, DateOnly to, CancellationToken ct, Func<Appointment, bool> match)
    {
        var items = await StudioGateway.ReadAllForLookup<Appointment>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = NoonUtc(from),
                RequestEndDate = NoonUtc(to),
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        return items.FirstOrDefault(a => a.ClientId == clientId && a.Id is not null && a.StartDateTime is not null && Live(a) && match(a));
    }

    // ---------------------------------------------------------------- 4. cancel

    private bool WasCancelled(string key) =>
        _cancelled.TryGetValue(key, out var until) && until > _g.Clock.GetUtcNow();

    private void NoteCancelled(string key)
    {
        var now = _g.Clock.GetUtcNow();
        _cancelled[key] = now + DoneCancelRetention;
        if (_cancelled.Count > 1000)
            foreach (var k in _cancelled.Where(p => p.Value <= now).Select(p => p.Key).ToList()) _cancelled.TryRemove(k, out _);
    }

    public async Task<CancelDto> CancelClass(ShopperIdentity who, long bookingId, CancellationToken ct)
    {
        var zone = await _g.GetZoneAsync(ct);
        var clientId = await ExistingClient(who, ct);
        var key = $"cancel-class:{clientId}:{bookingId}";
        var today = Today(zone);
        var wrote = false;
        VisitWithWaitlistInfo? visit = null;
        await _converge.Once(key,
            async c =>
            {
                if (WasCancelled(key)) return new CancelDto(bookingId, "cancelled");
                var visits = await ClientSchedule(clientId, today.AddDays(-1), today.AddDays(MaxDays + 30), c);
                visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClientId == clientId && (v.ClassId ?? 0) > 0) ?? visit;
                var live = visits.Any(v => v.Id == bookingId && v.ClientId == clientId && (v.ClassId ?? 0) > 0);
                if (live) return null;
                if (wrote) return new CancelDto(bookingId, "cancelled");   // it was there, our cancel went out: it landed
                throw new StudioException(404, "booking_not_found", "There is no such booking.");
            },
            async c =>
            {
                wrote = true;
                await _g.Call(true, (tok, o, cc) => _g.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = tok,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClientId = clientId,
                        ClassId = visit!.ClassId!.Value,
                        VisitId = checked((int)bookingId),
                        SendEmail = false,
                    },
                }, o, cc), c);
                return new CancelDto(bookingId, "cancelled");
            }, ct);
        NoteCancelled(key);
        return new CancelDto(bookingId, "cancelled");
    }

    public async Task<CancelDto> CancelAppointment(ShopperIdentity who, long bookingId, CancellationToken ct)
    {
        var zone = await _g.GetZoneAsync(ct);
        var clientId = await ExistingClient(who, ct);
        var key = $"cancel-appointment:{clientId}:{bookingId}";
        var today = Today(zone);
        var wrote = false;
        await _converge.Once(key,
            async c =>
            {
                if (WasCancelled(key)) return new CancelDto(bookingId, "cancelled");
                var appt = await FindAppointment(clientId, today.AddDays(-1), today.AddDays(MaxDays + 30), c, a => a.Id == bookingId);
                if (appt is not null) return null;
                if (wrote) return new CancelDto(bookingId, "cancelled");
                throw new StudioException(404, "booking_not_found", "There is no such booking.");
            },
            async c =>
            {
                wrote = true;
                await _g.Call(true, (tok, o, cc) => _g.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = tok,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, o, cc), c);
                return new CancelDto(bookingId, "cancelled");
            }, ct);
        NoteCancelled(key);
        return new CancelDto(bookingId, "cancelled");
    }

    // ---------------------------------------------------------------- 5. trainers (staff only)

    public async Task<TrainerListDto> ListTrainers(CancellationToken ct)
    {
        var (items, complete, total, next) = await StudioGateway.ReadPages<Staff>(async (offset, c) =>
        {
            var r = await _g.Call(false, (tok, o, cc) => _g.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = tok,
                RequestIncludeInactive = true,
                RequestLimit = 100,
                RequestOffset = offset,
            }, o, cc), c);
            return (r.StaffMembers, r.PaginationResponse);
        }, MaxListPages, ct);

        var trainers = items.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
        var dtos = trainers.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Active,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl)).ToList();
        // The studio returns trimmed records, without saying so, when the staff login may not view contact details.
        var missing = trainers.Count > 0 && trainers.All(s => string.IsNullOrEmpty(s.Email) && string.IsNullOrEmpty(s.HomePhone) &&
            string.IsNullOrEmpty(s.MobilePhone) && string.IsNullOrEmpty(s.WorkPhone) && string.IsNullOrEmpty(s.Address));
        if (missing) _g.Logger.LogError("Every trainer came back without contact details: the studio login may lack permission to view them");
        return new TrainerListDto(dtos, !complete, total, next, missing);
    }
}
