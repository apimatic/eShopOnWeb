using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. Every Mindbody call goes through <see cref="StudioGateway"/>.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int MaxClassRangeDays = 31;
    private const int MaxSlotRangeDays = 62;
    private const int MaxSlots = 2000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly StudioGateway _gw;
    private readonly StudioClaims _claims;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, StudioClaims claims, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _claims = claims;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ 1. classes

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var nowWall = StudioTime.NowWall(zone);
        var start = from ?? DateOnly.FromDateTime(nowWall);
        var end = to ?? (from == null ? start.AddDays(7) : start);
        if (end < start) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MaxClassRangeDays)
            throw new StudioException(400, "range_too_large", $"Ask for at most {MaxClassRangeDays} days at a time.");

        var result = new List<StudioClassDto>();
        var offset = 0;
        var complete = false;
        int? next = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var response = await _gw.ReadAsync((site, token, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = site,
                Authorization = token,
                RequestStartDateTime = StudioTime.Instant(start.ToDateTime(TimeOnly.MinValue), zone),
                RequestEndDateTime = StudioTime.Instant(end.ToDateTime(TimeOnly.MinValue), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: c), ct);

            var classes = response.Classes ?? [];
            foreach (var c in classes)
            {
                if (!IsAttendable(c, zone, nowWall, out var s, out var e)) continue;
                result.Add(ToDto(c, s, e, zone));
            }

            offset += classes.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (classes.Count == 0 || (total != null && offset >= total)) { complete = true; break; }
            next = offset;
        }

        result = result.OrderBy(c => c.StartTime, StringComparer.Ordinal).ThenBy(c => c.ClassId).ToList();
        return new StudioClassListDto(result, complete, complete ? null : next);
    }

    private static bool IsAttendable(Class c, TimeZoneInfo zone, DateTime nowWall, out DateTime start, out DateTime end)
    {
        start = end = default;
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (c.IsCanceled == true || c.Active != true) return false;
        start = StudioTime.Wall(c.StartDateTime.Value, zone);
        end = StudioTime.Wall(c.EndDateTime.Value, zone);
        if (start <= nowWall) return false;
        if (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, DateTime start, DateTime end, TimeZoneInfo zone)
    {
        int? spots = c.WebCapacity is > 0 && c.WebBooked != null ? Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value) : null;
        var staff = c.Staff;
        var trainer = staff == null ? null : (staff.DisplayName ?? staff.Name ?? $"{staff.FirstName} {staff.LastName}".Trim());
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name ?? "Class", StudioTime.Iso(start, zone), StudioTime.Iso(end, zone),
            c.Location?.Id, c.Location?.Name, trainer, spots, c.IsWaitlistAvailable == true);
    }

    private async Task<Class?> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.NowWall(zone).Date;
        var response = await _gw.ReadAsync((site, token, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = site,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = StudioTime.Instant(today.AddDays(-1), zone),
            RequestEndDateTime = StudioTime.Instant(today.AddDays(366), zone),
            RequestLimit = PageSize,
        }, cancellationToken: c), ct);
        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ------------------------------------------------------------------ 2. session times

    public async Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId == null) throw new StudioException(400, "session_type_required", "'sessionTypeId' is required.");
        if (from == null || to == null) throw new StudioException(400, "range_required", "'from' and 'to' dates are required.");
        if (to < from) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber >= MaxSlotRangeDays)
            throw new StudioException(400, "range_too_large", $"Ask for at most {MaxSlotRangeDays} days at a time.");

        var zone = await _gw.GetZoneAsync(ct);
        var sessionType = await RequireAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = sessionType.DefaultTimeLength;
        if (length is null or <= 0)
            throw new StudioException(422, "session_length_unknown", "This session type has no default length, so its times cannot be listed.");

        var times = await GetOfferedTimesAsync(sessionTypeId.Value, ct);
        var nowWall = StudioTime.NowWall(zone);
        var slots = new List<StudioSlotDto>();
        var complete = true;
        for (var day = from.Value; day <= to.Value && complete; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = day.ToDateTime(t);
                if (start <= nowWall) continue;
                if (slots.Count >= MaxSlots) { complete = false; break; }
                slots.Add(new StudioSlotDto(StudioTime.Iso(start, zone), StudioTime.Iso(start.AddMinutes(length.Value), zone)));
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, slots, complete);
    }

    private async Task<SessionType> RequireAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var response = await _gw.ReadAsync((site, token, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = site, Authorization = token, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: c), ct);
            var items = response.SessionTypes ?? [];
            var found = items.FirstOrDefault(s => s.Id == id);
            if (found != null)
            {
                if (found.Type?.Is("Appointment") != true)
                    throw new StudioException(404, "unknown_session_type", $"Session type {id} is not a one-to-one session type.");
                return found;
            }
            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total != null && offset >= total))
                throw new StudioException(404, "unknown_session_type", $"The studio has no session type {id}.");
        }
        throw new StudioException(503, "studio_unavailable", "The studio's session types could not be read completely.");
    }

    /// <summary>The start times of day offered for a session type (the studio's grid, trainer availability ignored).</summary>
    private async Task<List<TimeOnly>> GetOfferedTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((site, token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = site, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: c), ct);
        var entry = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        var times = new List<TimeOnly>();
        foreach (var text in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeOnly.TryParseExact(text, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw new StudioException(503, "studio_unavailable", "The studio returned session times in an unexpected format.");
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    // ------------------------------------------------------------------ 3. book

    public async Task<string> BookClassAsync(string username, BookClassRequest request, CancellationToken ct)
    {
        if (request.ClassId == null) throw new StudioException(400, "class_required", "'classId' is required.");
        var zone = await _gw.GetZoneAsync(ct);
        var cls = await FindClassAsync(request.ClassId.Value, zone, ct)
            ?? throw new StudioException(404, "unknown_class", $"The studio has no class {request.ClassId}.");
        if (!IsAttendable(cls, zone, StudioTime.NowWall(zone), out _, out _))
            throw new StudioException(409, "class_not_bookable", "This class cannot be booked (it is cancelled, closed to shoppers, full or has started).");

        var clientId = await EnsureClientAsync(username, request.Details(), ct);
        return await BookClassCoreAsync(username, clientId, cls, zone, ct);
    }

    public async Task<string> AdminBookClassAsync(string shopper, int? classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "shopper_required", "'shopper' is required.");
        if (classId == null) throw new StudioException(400, "class_required", "'classId' is required.");
        var user = await _users.FindByNameAsync(shopper) ?? throw new StudioException(404, "unknown_shopper", $"There is no shopper '{shopper}'.");
        var username = user.UserName!;
        var studioClient = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username.ToLower(), ct)
            ?? throw new StudioException(409, "shopper_not_a_client", "This shopper has not made a first booking yet, so is not a studio client.");

        var zone = await _gw.GetZoneAsync(ct);
        var cls = await FindClassAsync(classId.Value, zone, ct) ?? throw new StudioException(404, "unknown_class", $"The studio has no class {classId}.");
        if (cls.IsCanceled == true) throw new StudioException(409, "class_not_bookable", "This class is cancelled.");
        var start = StudioTime.Wall(cls.StartDateTime ?? throw new StudioException(503, "studio_unavailable", "The class has no start time."), zone);
        if (start <= StudioTime.NowWall(zone)) throw new StudioException(409, "class_not_bookable", "This class has already started.");

        return await BookClassCoreAsync(username, studioClient.MindbodyClientId, cls, zone, ct);
    }

    private Task<string> BookClassCoreAsync(string username, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = StudioTime.Wall(cls.StartDateTime!.Value, zone);
        var end = StudioTime.Wall(cls.EndDateTime ?? cls.StartDateTime.Value, zone);

        return _claims.RunAsync($"class:{username.ToLowerInvariant()}:{classId}", "class-booking", username.ToLowerInvariant(), async reconcile =>
        {
            async Task<(string, string?)?> Existing(CancellationToken xt)
            {
                var visit = (await GetVisitsAsync(clientId, start.Date.AddDays(-1), start.Date.AddDays(1), xt)).FirstOrDefault(v => v.ClassId == classId && v.Id != null);
                return visit == null ? null : (Serialize(ClassBooking(visit.Id!.ToString()!, cls, start, end, zone)), visit.Id.ToString());
            }

            if (reconcile && await Existing(ct) is { } already) return already;
            try
            {
                var response = await _gw.WriteAsync((site, token, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = site, Authorization = token,
                    Body = new AddClientToClassRequest { ClassId = classId, ClientId = clientId },
                }, cancellationToken: c), ct);
                var id = response.Visit?.Id?.ToString(CultureInfo.InvariantCulture)
                    ?? throw new StudioException(503, "studio_unavailable", "The studio did not confirm the booking.");
                return (Serialize(ClassBooking(id, cls, start, end, zone)), id);
            }
            catch (UnknownOutcomeException)
            {
                if (await SettleAsync(Existing) is { } found) return found;
                throw new StudioException(503, "outcome_unknown", "The studio did not confirm the booking; please try again.");
            }
            catch (StudioException ex) when (ex.Status < 500)
            {
                // Mindbody already holds this booking (an earlier attempt, another instance): that is success.
                if (await Existing(ct) is { } held) return held;
                throw;
            }
        }, ct);
    }

    private static StudioBookingDto ClassBooking(string id, Class cls, DateTime start, DateTime end, TimeZoneInfo zone) =>
        new(id, "class", StudioTime.Iso(start, zone), StudioTime.Iso(end, zone), cls.Id, null, cls.Location?.Id, null);

    public async Task<string> BookAppointmentAsync(string username, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId == null) throw new StudioException(400, "session_type_required", "'sessionTypeId' is required.");
        if (request.StartTime == null) throw new StudioException(400, "start_required", "'startTime' is required.");
        if (request.LocationId == null) throw new StudioException(400, "location_required", "'locationId' is required.");

        var zone = await _gw.GetZoneAsync(ct);
        var sessionType = await RequireAppointmentSessionTypeAsync(request.SessionTypeId.Value, ct);
        var wall = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone).DateTime;
        if (wall <= StudioTime.NowWall(zone)) throw new StudioException(409, "slot_not_bookable", "That time has already passed.");

        var offered = await GetOfferedTimesAsync(sessionType.Id!.Value, ct);
        if (!offered.Contains(TimeOnly.FromDateTime(wall)))
            throw new StudioException(409, "slot_not_offered", "That is not a time the studio offers for this session type.");
        await RequireLocationAsync(request.LocationId.Value, ct);
        var trainers = await ResolveTrainersAsync(sessionType.Id.Value, request.LocationId.Value, wall, request.StaffId, ct);
        var staffId = trainers[0];

        var clientId = await EnsureClientAsync(username, request.Details(), ct);
        var length = sessionType.DefaultTimeLength ?? 60;
        var sessionTypeId = sessionType.Id.Value;
        var locationId = request.LocationId.Value;
        var startUtc = StudioTime.Instant(wall, zone).UtcDateTime.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);

        return await _claims.RunAsync($"appt:{username.ToLowerInvariant()}:{sessionTypeId}:{startUtc}", "appointment-booking", username.ToLowerInvariant(), async reconcile =>
        {
            async Task<(string, string?)?> Existing(CancellationToken xt)
            {
                var visit = (await GetVisitsAsync(clientId, wall.Date.AddDays(-1), wall.Date.AddDays(1), xt))
                    .FirstOrDefault(v => v.AppointmentId != null && v.StartDateTime != null && StudioTime.Wall(v.StartDateTime.Value, zone) == wall);
                if (visit == null) return null;
                var end = wall.AddMinutes(length);
                var id = visit.AppointmentId!.Value.ToString(CultureInfo.InvariantCulture);
                return (Serialize(new StudioBookingDto(id, "appointment", StudioTime.Iso(wall, zone), StudioTime.Iso(end, zone), null, sessionTypeId, visit.LocationId ?? locationId, visit.StaffId ?? staffId)), id);
            }

            if (reconcile && await Existing(ct) is { } already) return already;
            try
            {
                // A trainer free in the availability list may still be refused (not an instructor for this service,
                // double-booked): try the next free trainer before giving up.
                StudioException? refused = null;
                foreach (var candidate in trainers)
                {
                    try
                    {
                        var response = await _gw.WriteAsync((site, token, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = site, Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId, LocationId = locationId, SessionTypeId = sessionTypeId, StaffId = candidate,
                                StartDateTime = StudioTime.BodyTime(wall),
                            },
                        }, cancellationToken: c), ct);
                        var appt = response.Appointment ?? throw new StudioException(503, "studio_unavailable", "The studio did not confirm the booking.");
                        var id = appt.Id?.ToString(CultureInfo.InvariantCulture) ?? throw new StudioException(503, "studio_unavailable", "The studio did not confirm the booking.");
                        var end = wall.AddMinutes(appt.Duration is > 0 ? appt.Duration.Value : length);
                        return (Serialize(new StudioBookingDto(id, "appointment", StudioTime.Iso(wall, zone), StudioTime.Iso(end, zone), null, sessionTypeId, locationId, appt.StaffId ?? candidate)), id);
                    }
                    catch (StudioException ex) when (ex.Status < 500 && trainers.Count > 1)
                    {
                        if (await Existing(ct) is { } held) return held;
                        refused = ex;
                    }
                }
                throw refused!;
            }
            catch (UnknownOutcomeException)
            {
                if (await SettleAsync(Existing) is { } found) return found;
                throw new StudioException(503, "outcome_unknown", "The studio did not confirm the booking; please try again.");
            }
            catch (StudioException ex) when (ex.Status < 500)
            {
                if (await Existing(ct) is { } held) return held;
                throw;
            }
        }, ct);
    }

    /// <summary>Settle an unknown outcome: re-read Mindbody on a fresh, short budget (the request's own may be spent).</summary>
    private static async Task<(string, string?)?> SettleAsync(Func<CancellationToken, Task<(string, string?)?>> existing)
    {
        using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await existing(fresh.Token); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { return null; }
    }

    private async Task<List<long>> ResolveTrainersAsync(int sessionTypeId, int locationId, DateTime wall, long? requested, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var response = await _gw.ReadAsync((site, token, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = site, Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId],
            RequestStartDate = StudioTime.Instant(wall.Date, zone),
            RequestEndDate = StudioTime.Instant(wall.Date, zone),
            RequestLimit = PageSize,
        }, cancellationToken: c), ct);

        var free = (response.Availabilities ?? [])
            .Where(a => a.Staff?.Id != null && a.StartDateTime != null
                && StudioTime.Wall(a.StartDateTime.Value, zone) <= wall
                && wall <= StudioTime.Wall((a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value, zone))
            .Select(a => a.Staff!.Id!.Value)
            .Distinct().ToList();
        if (requested != null)
            return free.Contains(requested.Value) ? [requested.Value]
                : throw new StudioException(409, "trainer_not_free", "That trainer is not free at that time.");
        return free.Count > 0 ? free : throw new StudioException(409, "no_trainer_free", "No trainer is free at that time.");
    }

    private async Task RequireLocationAsync(int locationId, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var response = await _gw.ReadAsync((site, token, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = site, Authorization = token, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: c), ct);
            var items = response.Locations ?? [];
            if (items.Any(l => l.Id == locationId)) return;
            offset += items.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || (total != null && offset >= total))
                throw new StudioException(400, "unknown_location", $"The studio has no location {locationId}.");
        }
        throw new StudioException(503, "studio_unavailable", "The studio's locations could not be read completely.");
    }

    // ------------------------------------------------------------------ client creation

    private static string NewClientId(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.ToLowerInvariant()));
        return "eshop" + Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    /// <summary>The caller's studio client: created once from their eShop identity, at the home location they choose.</summary>
    private async Task<string> EnsureClientAsync(string username, StudioClientDetails d, CancellationToken ct)
    {
        var key = username.ToLowerInvariant();
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == key, ct);
        if (existing != null) return existing.MindbodyClientId;

        var missing = new List<string>();
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth == null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "client_details_required", "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "invalid_date_of_birth", "'dateOfBirth' must be in the past.");

        await RequireLocationAsync(d.HomeLocationId!.Value, ct);
        var referral = await RequireReferralTypeAsync(d.ReferredBy!, ct);

        var zone = await _gw.GetZoneAsync(ct);
        var newId = NewClientId(username);
        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? (username.Contains('@') ? username : null);
        var local = username.Contains('@') ? username[..username.IndexOf('@')] : username;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName!.Trim();
        var locationId = d.HomeLocationId.Value;

        var clientId = await _claims.RunAsync($"client:{key}", "client", key, async reconcile =>
        {
            async Task<(string, string?)?> Existing(CancellationToken xt)
            {
                var found = await _gw.ReadAsync((site, token, c) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
                {
                    SiteId = site, Authorization = token, RequestClientIDs = [newId], RequestIncludeInactive = true,
                }, cancellationToken: c), xt);
                var client = found.Clients?.FirstOrDefault(x => x.Id == newId);
                return client == null ? null : (newId, null);
            }

            // The provider may already hold the client (an earlier attempt, another instance).
            if (await Existing(ct) is { } already) return already;
            try
            {
                var response = await _gw.WriteAsync((site, token, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = site, Authorization = token,
                    Body = new AddClientRequest
                    {
                        NewId = newId, FirstName = first, LastName = last, Email = email,
                        AddressLine1 = d.StreetAddress!.Trim(), City = d.City!.Trim(), State = d.State!.Trim(), PostalCode = d.PostalCode!.Trim(),
                        BirthDate = StudioTime.BodyTime(d.DateOfBirth.Value.ToDateTime(TimeOnly.MinValue)),
                        MobilePhone = d.MobilePhone!.Trim(), ReferredBy = referral,
                        HomeLocation = new Location { Id = locationId },
                        SendAccountEmails = false, SendScheduleEmails = false, SendPromotionalEmails = false,
                    },
                }, cancellationToken: c), ct);
                var id = response.Client?.Id ?? throw new StudioException(503, "studio_unavailable", "The studio did not confirm the new client.");
                return (id, null);
            }
            catch (UnknownOutcomeException)
            {
                if (await SettleAsync(Existing) is { } found) return found;
                throw new StudioException(503, "outcome_unknown", "The studio did not confirm your registration; please try again.");
            }
            catch (StudioException ex) when (ex.Status < 500)
            {
                if (await Existing(ct) is { } held) return held;
                throw;
            }
        }, ct);

        await SaveClientAsync(key, clientId, locationId);
        return clientId;
    }

    private async Task SaveClientAsync(string key, string clientId, int locationId)
    {
        _db.ChangeTracker.Clear();
        if (await _db.StudioClients.AnyAsync(c => c.Username == key, CancellationToken.None)) return;
        _db.StudioClients.Add(new StudioClient { Username = key, MindbodyClientId = clientId, HomeLocationId = locationId });
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) { _db.ChangeTracker.Clear(); /* a concurrent request stored the same mapping */ }
    }

    private async Task<string> RequireReferralTypeAsync(string referredBy, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((site, token, c) => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = site, Authorization = token,
        }, cancellationToken: c), ct);
        var types = response.ReferralTypes ?? [];
        return types.FirstOrDefault(t => string.Equals(t, referredBy.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "unknown_referral_type", "'referredBy' must be one of: " + string.Join(", ", types) + ".");
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<bool> CancelClassBookingAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "cancel-class", async (clientId, visit) =>
        {
            await _gw.WriteAsync((site, token, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = site, Authorization = token,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = visit.ClassId!.Value, VisitId = checked((int)visit.Id!.Value) },
            }, cancellationToken: c), ct);
        }, v => v.ClassId != null && v.Id == bookingId, ct);

    public Task<bool> CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "cancel-appointment", async (clientId, visit) =>
        {
            await _gw.WriteAsync((site, token, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = site, Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, cancellationToken: c), ct);
        }, v => v.AppointmentId != null && v.AppointmentId == bookingId, ct);

    private async Task<bool> CancelAsync(string username, long bookingId, string kind, Func<string, VisitWithWaitlistInfo, Task> cancel,
        Func<VisitWithWaitlistInfo, bool> match, CancellationToken ct)
    {
        var key = username.ToLowerInvariant();
        var studioClient = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == key, ct)
            ?? throw new StudioException(404, "unknown_booking", "You have no such booking.");
        var clientId = studioClient.MindbodyClientId;
        var zone = await _gw.GetZoneAsync(ct);
        var today = StudioTime.NowWall(zone).Date;

        async Task<VisitWithWaitlistInfo?> Find(CancellationToken xt) =>
            (await GetVisitsAsync(clientId, today.AddDays(-1), today.AddDays(366), xt)).FirstOrDefault(match);

        await _claims.RunAsync($"{kind}:{key}:{bookingId}", kind, key, async reconcile =>
        {
            // Ownership: the booking must be one of THE CALLER's own visits; Mindbody itself checks none.
            var visit = await Find(ct);
            if (visit == null)
            {
                if (reconcile) return ("{}", bookingId.ToString(CultureInfo.InvariantCulture)); // an earlier attempt already cancelled it
                throw new StudioException(404, "unknown_booking", "You have no such booking.");
            }
            try
            {
                await cancel(clientId, visit);
            }
            catch (UnknownOutcomeException)
            {
                if (await SettleAsync(async xt => await Find(xt) == null ? ("{}", null) : null) == null)
                    throw new StudioException(503, "outcome_unknown", "The studio did not confirm the cancellation; please try again.");
            }
            catch (StudioException ex) when (ex.Status < 500)
            {
                if (await Find(ct) != null) throw;
            }
            return ("{}", bookingId.ToString(CultureInfo.InvariantCulture));
        }, ct);

        await _claims.ReleaseBookingAsync(key, bookingId.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    private async Task<List<VisitWithWaitlistInfo>> GetVisitsAsync(string clientId, DateTime from, DateTime to, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var all = new List<VisitWithWaitlistInfo>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var response = await _gw.ReadAsync((site, token, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = site, Authorization = token, RequestClientId = clientId,
                RequestStartDate = StudioTime.Instant(from.Date, zone), RequestEndDate = StudioTime.Instant(to.Date, zone),
                RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: c), ct);
            var visits = response.Visits ?? [];
            all.AddRange(visits);
            offset += visits.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (visits.Count == 0 || (total != null && offset >= total)) return all;
        }
        throw new StudioException(503, "studio_unavailable", "Your bookings could not be read completely; please try again.");
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var trainers = new List<StudioTrainerDto>();
        var offset = 0;
        for (var page = 0; page < 20; page++)
        {
            var o = offset;
            var response = await _gw.ReadAsync((site, token, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = site, Authorization = token, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: c), ct);
            var staff = response.StaffMembers ?? [];
            foreach (var s in staff)
            {
                if (s.ClassTeacher == false && s.AppointmentInstructor == false) continue; // front desk etc., not a trainer
                trainers.Add(new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl,
                    s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                    s.ClassTeacher, s.AppointmentInstructor));
            }
            offset += staff.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (staff.Count == 0 || (total != null && offset >= total)) return new StudioTrainerListDto(trainers, true, null);
        }
        return new StudioTrainerListDto(trainers, false, offset);
    }

    private static string Serialize(StudioBookingDto dto) => JsonSerializer.Serialize(dto, Json);
}
