using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft, bool IsWaitlistAvailable);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher);

public record StudioBookingDto(long BookingId, string Type, int? ClassId, int? SessionTypeId, long? TrainerId,
    DateTimeOffset StartTime, DateTimeOffset EndTime, string Status);

public record StudioCancelDto(long BookingId, string Type, string Status);

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioRegistration
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class StudioService
{
    private const int MaxClassRangeDays = 366;
    private const int MaxSlots = 100_000;
    private const int LookAheadDays = 366;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _mb;
    private readonly StudioClaims _claims;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioClaims claims, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _claims = claims;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ================================================================ 1. classes

    public async Task<IReadOnlyList<StudioClassDto>> ListClasses(DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var zone = await _mb.GetSiteZone(ct);
        var today = StudioTime.TodayAtStudio(_mb.UtcNow, zone);
        var first = from ?? today;
        var last = to ?? (from is null ? today.AddDays(7) : first.AddDays(7));
        if (to is not null && from is null) first = last <= today ? last : today;
        if (last < first) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber >= MaxClassRangeDays)
            throw StudioException.BadRequest($"Ask for at most {MaxClassRangeDays} days at a time.");

        var classes = await LoadClasses(first, last, null, ct);
        var now = _mb.UtcNow;
        return classes
            .Where(c => IsOfferedToShoppers(c, zone, now))
            .Select(c => ToDto(c, zone))
            .OrderBy(c => c.StartTime).ThenBy(c => c.Id)
            .ToList();
    }

    private async Task<List<Class>> LoadClasses(DateOnly first, DateOnly last, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZone(ct);
        var all = await _mb.ReadAll(async (offset, limit) =>
        {
            var r = await _mb.Read((c, auth, t) => c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = auth,
                RequestStartDateTime = StudioTime.ToWire(first, zone),
                RequestEndDateTime = StudioTime.ToWire(last, zone),
                RequestClassIds = ids,
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, t), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
        return all.Where(c => c.Id is not null).ToList();
    }

    /// <summary>Whether a class is one a shopper can attend: shown to clients, not cancelled, bookable, not started.</summary>
    private static bool IsOfferedToShoppers(Class c, TimeZoneInfo zone, DateTimeOffset now) =>
        c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null
        && c.Active == true && c.IsCanceled != true && c.IsAvailable != false
        && StudioTime.FromStudioClock(c.StartDateTime.Value, zone) > now;

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        c.ClassDescription?.Description,
        StudioTime.FromStudioClock(c.StartDateTime!.Value, zone),
        StudioTime.FromStudioClock(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.Name ?? c.Staff?.DisplayName,
        c.MaxCapacity is int cap && c.TotalBooked is int booked ? Math.Max(cap - booked, 0) : null,
        c.IsWaitlistAvailable == true);

    /// <summary>The class with this id from the whole timetable (no visibility filter), or null.</summary>
    private async Task<Class?> FindClass(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.TodayAtStudio(_mb.UtcNow, zone);
        var found = await LoadClasses(today.AddDays(-1), today.AddDays(LookAheadDays), [classId], ct);
        return found.FirstOrDefault(c => c.Id == classId);
    }

    // ================================================================ 2. session times

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlots(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' are required (yyyy-MM-dd).");
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");

        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var type = await RequireAppointmentType(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0) throw StudioException.Unprocessable("That session type has no set length.");

        var zone = await _mb.GetSiteZone(ct);
        var times = await StartTimesOfDay(type.Id!.Value, ct);

        var days = to.Value.DayNumber - from.Value.DayNumber + 1;
        if ((long)days * times.Count > MaxSlots)
            throw StudioException.Unprocessable($"That range holds more than {MaxSlots} session times; ask for fewer days.");

        var slots = new List<StudioSlotDto>(days * times.Count);
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(time);
                if (!StudioTime.ExistsAtStudio(wall, zone)) continue; // skipped by the spring-forward clock change
                slots.Add(new StudioSlotDto(type.Id.Value,
                    StudioTime.AtStudio(wall, zone),
                    StudioTime.AtStudio(wall.AddMinutes(length.Value), zone)));
            }
        }
        return slots;
    }

    private async Task<SessionType> RequireAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypes(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw StudioException.NotFound("The studio offers no such session type.");
        if (type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.BadRequest("That is not a one-to-one session type.");
        return type;
    }

    /// <summary>The times of day a session of this type can start, whether or not a trainer is free then.</summary>
    private async Task<List<TimeOnly>> StartTimesOfDay(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Read((c, auth, t) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
        }, null, t), ct);

        IEnumerable<string?> raw;
        var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        if (perType?.ActiveSessionTimes is not null)
        {
            raw = perType.ActiveSessionTimes; // not paged: always whole
        }
        else
        {
            var paged = await _mb.ReadAll(async (offset, limit) =>
            {
                var page = await _mb.Read((c, auth, t) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
                    RequestLimit = limit, RequestOffset = offset,
                }, null, t), ct);
                return (page.ActiveSessionTimes, page.PaginationResponse?.TotalResults);
            });
            raw = paged;
        }

        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
        }
        return times.ToList();
    }

    // ================================================================ studio client (created once)

    private async Task<StudioClientLink?> FindLink(string userName, CancellationToken ct) =>
        await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, ct);

    private async Task<string> EnsureClient(string userName, StudioRegistration? reg, CancellationToken ct)
    {
        var link = await FindLink(userName, ct);
        if (link is not null) return link.MindbodyClientId;

        var details = await ValidateRegistration(reg, ct);
        var zone = await _mb.GetSiteZone(ct);
        var user = await _users.FindByNameAsync(userName)
            ?? throw StudioException.NotFound("Your account could not be found.");
        var (first, last) = NamesFor(user, reg!);

        async Task<string?> FindExisting()
        {
            var dup = await _mb.Read((c, auth, t) => c.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = auth,
                RequestEmail = user.Email, RequestFirstName = first, RequestLastName = last,
            }, null, t), ct);
            return dup.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id))?.Id;
        }

        var outcome = await _claims.RunOnce($"client:{userName}", StudioClaims.KindClient, userName,
            work: async () =>
            {
                var existing = string.IsNullOrWhiteSpace(user.Email) ? null : await FindExisting();
                if (existing is not null) return ClientOutcome(existing);
                var added = await _mb.Write((c, auth, t) => c.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth,
                    Body = new AddClientRequest
                    {
                        FirstName = first, LastName = last, Email = user.Email,
                        AddressLine1 = details.StreetAddress, City = details.City, State = details.State,
                        PostalCode = details.PostalCode, MobilePhone = details.MobilePhone,
                        BirthDate = StudioTime.ToWire(details.DateOfBirth!.Value, zone),
                        ReferredBy = details.ReferralSource,
                        HomeLocation = new Location { Id = details.HomeLocationId },
                    },
                }, MindbodyGateway.WriteOptions, t), ct);
                var id = added.Client?.Id;
                if (string.IsNullOrEmpty(id)) throw new StudioException(502, "The studio service is unavailable.");
                return ClientOutcome(id);
            },
            reconcile: async () =>
            {
                var existing = await FindExisting();
                return existing is null ? null : ClientOutcome(existing);
            }, ct);

        var clientId = JsonSerializer.Deserialize<ClientRef>(outcome.Json, Json)!.ClientId;
        await SaveLink(userName, clientId, details.HomeLocationId!.Value, ct);
        return clientId;
    }

    private sealed record ClientRef(string ClientId);

    private static StudioOutcome ClientOutcome(string clientId) =>
        new(JsonSerializer.Serialize(new ClientRef(clientId), Json), null);

    private async Task SaveLink(string userName, string clientId, int homeLocationId, CancellationToken ct)
    {
        _db.StudioClientLinks.Add(new StudioClientLink
        {
            UserName = userName, MindbodyClientId = clientId, HomeLocationId = homeLocationId,
            CreatedUtc = _mb.UtcNow.UtcDateTime,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            if (!await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserName == userName, ct)) throw;
        }
    }

    private async Task<StudioRegistration> ValidateRegistration(StudioRegistration? reg, CancellationToken ct)
    {
        var missing = new List<string>();
        if (reg is null) reg = new StudioRegistration();
        if (reg.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(reg.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(reg.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(reg.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(reg.PostalCode)) missing.Add("postalCode");
        if (reg.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(reg.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(reg.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking needs these details: " + string.Join(", ", missing) + ".");

        if (reg.DateOfBirth > DateOnly.FromDateTime(_mb.UtcNow.UtcDateTime))
            throw StudioException.BadRequest("'dateOfBirth' must be in the past.");

        var locations = await _mb.GetLocations(ct);
        if (!locations.Any(l => l.Id == reg.HomeLocationId))
            throw StudioException.BadRequest("'homeLocationId' is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypes(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, reg.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("'referralSource' must be one of: " + string.Join(", ", referrals) + ".");

        return new StudioRegistration
        {
            HomeLocationId = reg.HomeLocationId, FirstName = reg.FirstName, LastName = reg.LastName,
            StreetAddress = reg.StreetAddress!.Trim(), City = reg.City!.Trim(), State = reg.State!.Trim(),
            PostalCode = reg.PostalCode!.Trim(), DateOfBirth = reg.DateOfBirth, MobilePhone = reg.MobilePhone!.Trim(),
            ReferralSource = referral,
        };
    }

    /// <summary>The eShop identity holds a user name and an email only, so the client's name comes from the shopper if they give one, else from the identity.</summary>
    private static (string First, string Last) NamesFor(ApplicationUser user, StudioRegistration reg)
    {
        if (!string.IsNullOrWhiteSpace(reg.FirstName) && !string.IsNullOrWhiteSpace(reg.LastName))
            return (reg.FirstName.Trim(), reg.LastName.Trim());
        var source = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = source.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) parts = ["Shopper"];
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(reg.FirstName) ? reg.FirstName.Trim() : Cap(parts[0]);
        var last = !string.IsNullOrWhiteSpace(reg.LastName) ? reg.LastName.Trim()
            : parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Cap)) : Cap(parts[0]);
        return (first, last);
    }

    // ================================================================ 3. book a class

    public async Task<string> BookClass(string userName, int classId, StudioRegistration? reg, CancellationToken requestAborted) =>
        await BookClassCore(userName, classId, reg, adminBooking: false, requestAborted);

    public async Task<string> AdminBookClass(string shopper, int classId, CancellationToken requestAborted)
    {
        var user = await _users.FindByNameAsync(shopper ?? "")
            ?? throw StudioException.NotFound("There is no such shopper.");
        return await BookClassCore(user.UserName!, classId, null, adminBooking: true, requestAborted);
    }

    private async Task<string> BookClassCore(string userName, int classId, StudioRegistration? reg, bool adminBooking, CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var zone = await _mb.GetSiteZone(ct);

        string clientId;
        var link = await FindLink(userName, ct);
        if (link is null)
        {
            if (adminBooking)
                throw StudioException.Unprocessable("That shopper has no studio client yet; they must make their first booking themselves.");
            await RequireBookableClass(classId, zone, false, ct); // do not create a client for a class that cannot be booked
            clientId = await EnsureClient(userName, reg, ct);
        }
        else
        {
            clientId = link.MindbodyClientId;
        }

        Class? booked = null;
        var outcome = await _claims.RunOnce($"class:{userName.ToLowerInvariant()}:{classId}", StudioClaims.KindBookClass, userName,
            work: async () =>
            {
                booked = await RequireBookableClass(classId, zone, adminBooking, ct);
                var added = await _mb.Write((c, auth, t) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, MindbodyGateway.WriteOptions, t), ct);
                var visit = added.Visit;
                if (visit?.Id is null) throw new StudioException(502, "The studio service is unavailable.");
                return ClassBookingOutcome(visit.Id.Value, classId,
                    visit.StartDateTime ?? booked.StartDateTime, visit.EndDateTime ?? booked.EndDateTime, zone);
            },
            reconcile: async () =>
            {
                var cls = booked ?? await FindClass(classId, zone, ct);
                if (cls?.StartDateTime is null) return null;
                var day = DateOnly.FromDateTime(cls.StartDateTime.Value.DateTime);
                var visits = await ClientVisits(clientId, day, day, ct);
                var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && !IsCancelled(v));
                return visit is null ? null
                    : ClassBookingOutcome(visit.Id!.Value, classId, visit.StartDateTime ?? cls.StartDateTime, visit.EndDateTime ?? cls.EndDateTime, zone);
            }, ct);
        return outcome.Json;
    }

    private async Task<Class> RequireBookableClass(int classId, TimeZoneInfo zone, bool admin, CancellationToken ct)
    {
        var cls = await FindClass(classId, zone, ct);
        if (cls is null)
            throw StudioException.NotFound(admin ? "That class is not in the timetable." : "There is no such class.");
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (admin)
        {
            if (cls.MaxCapacity is int cap && cls.TotalBooked is int booked && booked >= cap)
                throw StudioException.Conflict("That class is full.");
        }
        else if (!IsOfferedToShoppers(cls, zone, _mb.UtcNow))
        {
            // The same test the class list applies: a class the list does not show cannot be booked by a shopper.
            throw StudioException.NotFound("There is no such class open for booking.");
        }
        return cls;
    }

    private StudioOutcome ClassBookingOutcome(long visitId, int classId, DateTimeOffset? start, DateTimeOffset? end, TimeZoneInfo zone)
    {
        if (start is null || end is null) throw new StudioException(502, "The studio service is unavailable.");
        var dto = new StudioBookingDto(visitId, "class", classId, null, null,
            StudioTime.FromStudioClock(start.Value, zone), StudioTime.FromStudioClock(end.Value, zone), "booked");
        return new StudioOutcome(JsonSerializer.Serialize(dto, Json), visitId);
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true || v.AppointmentStatus is { } s && (s == AppointmentStatus.Cancelled || s == AppointmentStatus.LateCancelled);

    private async Task<List<VisitWithWaitlistInfo>> ClientVisits(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZone(ct);
        return await _mb.ReadAll(async (offset, limit) =>
        {
            var r = await _mb.Read((c, auth, t) => c.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = StudioTime.ToWire(from, zone), RequestEndDate = StudioTime.ToWire(to, zone),
                RequestLimit = limit, RequestOffset = offset,
            }, null, t), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
    }

    // ================================================================ 3. book a one-to-one session

    public async Task<string> BookAppointment(string userName, int sessionTypeId, DateTimeOffset startTime, long? staffId,
        StudioRegistration? reg, CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var zone = await _mb.GetSiteZone(ct);

        var link = await FindLink(userName, ct);
        string clientId;
        if (link is null)
        {
            await RequireBookableStart(sessionTypeId, startTime, staffId, zone, ct);
            clientId = await EnsureClient(userName, reg, ct);
        }
        else
        {
            clientId = link.MindbodyClientId;
        }

        var wall = StudioTime.StudioClock(startTime, zone);
        var key = $"appt:{userName.ToLowerInvariant()}:{sessionTypeId}:{startTime.UtcTicks}";
        var outcome = await _claims.RunOnce(key, StudioClaims.KindBookAppointment, userName,
            work: async () =>
            {
                var (type, slot) = await RequireBookableStart(sessionTypeId, startTime, staffId, zone, ct);
                var length = type.DefaultTimeLength ?? type.StaffTimeLength;
                var added = await _mb.Write((c, auth, t) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = slot.Staff!.Id,
                        StartDateTime = StudioTime.ToWire(wall, zone),
                    },
                }, MindbodyGateway.WriteOptions, t), ct);
                var appt = added.Appointment;
                if (appt?.Id is null) throw new StudioException(502, "The studio service is unavailable.");
                return AppointmentOutcome(appt, sessionTypeId, startTime, length, zone);
            },
            reconcile: async () =>
            {
                var day = DateOnly.FromDateTime(wall);
                var appts = await ClientAppointments(clientId, day, day, null, ct);
                var match = appts.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.Id is not null
                    && a.StartDateTime is not null && DateTime.SpecifyKind(a.StartDateTime.Value.DateTime, DateTimeKind.Unspecified) == wall
                    && !IsCancelled(a));
                return match is null ? null : AppointmentOutcome(match, sessionTypeId, startTime, null, zone);
            }, ct);
        return outcome.Json;
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is { } s && (s == Status.Cancelled || s == Status.LateCancelled);

    private StudioOutcome AppointmentOutcome(Appointment appt, int sessionTypeId, DateTimeOffset requested, int? length, TimeZoneInfo zone)
    {
        var start = appt.StartDateTime is { } s ? StudioTime.FromStudioClock(s, zone) : requested;
        var end = appt.EndDateTime is { } e ? StudioTime.FromStudioClock(e, zone)
            : length is int l ? start.AddMinutes(l) : start;
        var dto = new StudioBookingDto(appt.Id!.Value, "appointment", null, sessionTypeId, appt.StaffId, start, end, "booked");
        return new StudioOutcome(JsonSerializer.Serialize(dto, Json), appt.Id);
    }

    /// <summary>
    /// A session start must be one the session type's start increments allow and fall inside a trainer's bookable
    /// window; the location comes from that window, never from the caller.
    /// </summary>
    private async Task<(SessionType Type, Availability Slot)> RequireBookableStart(int sessionTypeId, DateTimeOffset startTime,
        long? staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        var type = await RequireAppointmentType(sessionTypeId, ct);
        if (startTime <= _mb.UtcNow) throw StudioException.BadRequest("'startTime' must be in the future.");
        var wall = StudioTime.StudioClock(startTime, zone);

        var times = await StartTimesOfDay(sessionTypeId, ct);
        if (!times.Contains(TimeOnly.FromDateTime(wall)))
            throw StudioException.BadRequest("That is not a time a session of this type can start.");

        var day = DateOnly.FromDateTime(wall);
        var windows = await _mb.ReadAll(async (offset, limit) =>
        {
            var r = await _mb.Read((c, auth, t) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = StudioTime.ToWire(day, zone), RequestEndDate = StudioTime.ToWire(day, zone),
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestLimit = limit, RequestOffset = offset,
            }, null, t), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        var slot = windows.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null
            && Clock(a.StartDateTime.Value) <= wall
            && wall <= LastStart(a));
        if (slot is null) throw StudioException.Conflict("No trainer is free to start a session then.");
        return (type, slot);

        static DateTime Clock(DateTimeOffset v) => DateTime.SpecifyKind(v.DateTime, DateTimeKind.Unspecified);

        // The last moment a session can start in this window: what Mindbody says, else the window's end less the session length.
        DateTime LastStart(Availability a) =>
            a.BookableEndDateTime is { } b ? Clock(b)
            : a.EndDateTime is { } e ? Clock(e).AddMinutes(-(type.DefaultTimeLength ?? type.StaffTimeLength ?? 0))
            : Clock(a.StartDateTime!.Value);
    }

    private async Task<List<Appointment>> ClientAppointments(string? clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZone(ct);
        return await _mb.ReadAll(async (offset, limit) =>
        {
            var r = await _mb.Read((c, auth, t) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = auth, RequestClientId = clientId, RequestAppointmentIds = ids,
                RequestStartDate = StudioTime.ToWire(from, zone), RequestEndDate = StudioTime.ToWire(to, zone),
                RequestLimit = limit, RequestOffset = offset,
            }, null, t), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
    }

    // ================================================================ 4. cancel

    public async Task<string> CancelClassBooking(string userName, long bookingId, CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var key = $"cancel-class:{bookingId}";
        var done = await _claims.FindCompleted(key, userName, ct);
        if (done is not null) return done.Json; // the same cancel again: the same success

        var link = await FindLink(userName, ct) ?? throw StudioException.NotFound("There is no such booking.");
        var zone = await _mb.GetSiteZone(ct);
        var today = StudioTime.TodayAtStudio(_mb.UtcNow, zone);
        var visit = (await ClientVisits(link.MindbodyClientId, today.AddDays(-1), today.AddDays(LookAheadDays), ct))
            .FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && !IsCancelled(v))
            ?? throw StudioException.NotFound("There is no such booking.");
        var classId = visit.ClassId!.Value;
        var classDay = DateOnly.FromDateTime(visit.StartDateTime?.DateTime ?? today.ToDateTime(TimeOnly.MinValue));

        var outcome = await _claims.RunOnce(key, StudioClaims.KindCancelClass, userName,
            work: async () =>
            {
                await _mb.Write((c, auth, t) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth,
                    Body = new RemoveClientFromClassRequest { ClientId = link.MindbodyClientId, ClassId = classId, VisitId = (int)bookingId },
                }, MindbodyGateway.WriteOptions, t), ct);
                return CancelOutcome(bookingId, "class");
            },
            reconcile: async () =>
            {
                var visits = await ClientVisits(link.MindbodyClientId, classDay, classDay, ct);
                var still = visits.Any(v => v.Id == bookingId && !IsCancelled(v));
                return still ? null : CancelOutcome(bookingId, "class");
            }, ct);
        await _claims.ReleaseBookingClaims(bookingId);
        return outcome.Json;
    }

    public async Task<string> CancelAppointmentBooking(string userName, long bookingId, CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var key = $"cancel-appt:{bookingId}";
        var done = await _claims.FindCompleted(key, userName, ct);
        if (done is not null) return done.Json;

        var link = await FindLink(userName, ct) ?? throw StudioException.NotFound("There is no such booking.");
        if (bookingId is < 1 or > int.MaxValue) throw StudioException.NotFound("There is no such booking.");
        var zone = await _mb.GetSiteZone(ct);
        var today = StudioTime.TodayAtStudio(_mb.UtcNow, zone);
        var appt = (await ClientAppointments(link.MindbodyClientId, today.AddDays(-1), today.AddDays(LookAheadDays), [(int)bookingId], ct))
            .FirstOrDefault(a => a.Id == bookingId && a.ClientId == link.MindbodyClientId)
            ?? throw StudioException.NotFound("There is no such booking.");
        var apptDay = DateOnly.FromDateTime(appt.StartDateTime?.DateTime ?? today.ToDateTime(TimeOnly.MinValue));

        var outcome = await _claims.RunOnce(key, StudioClaims.KindCancelAppointment, userName,
            work: async () =>
            {
                if (IsCancelled(appt)) return CancelOutcome(bookingId, "appointment");
                var updated = await _mb.Write((c, auth, t) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = auth,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, MindbodyGateway.WriteOptions, t), ct);
                if (updated.Appointment is { Status: { } status } && !IsCancelled(updated.Appointment))
                {
                    _logger.LogError("Mindbody answered the cancel of appointment {Id} with status {Status}", bookingId, status.Value);
                    throw new StudioException(502, "The studio service is unavailable.");
                }
                return CancelOutcome(bookingId, "appointment");
            },
            reconcile: async () =>
            {
                var again = (await ClientAppointments(link.MindbodyClientId, apptDay, apptDay, [(int)bookingId], ct))
                    .FirstOrDefault(a => a.Id == bookingId);
                return again is null || IsCancelled(again) ? CancelOutcome(bookingId, "appointment") : null;
            }, ct);
        await _claims.ReleaseBookingClaims(bookingId);
        return outcome.Json;
    }

    private static StudioOutcome CancelOutcome(long bookingId, string type) =>
        new(JsonSerializer.Serialize(new StudioCancelDto(bookingId, type, "cancelled"), Json), bookingId);

    // ================================================================ 5. trainers

    public async Task<IReadOnlyList<StudioTrainerDto>> ListTrainers(CancellationToken requestAborted)
    {
        using var budget = _mb.StartBudget(requestAborted);
        var ct = budget.Token;
        var staff = await _mb.ReadAll(async (offset, limit) =>
        {
            var r = await _mb.Read((c, auth, t) => c.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = auth, RequestIncludeInactive = true,
                RequestLimit = limit, RequestOffset = offset,
            }, null, t), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        return staff
            .Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
                s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
    }
}
