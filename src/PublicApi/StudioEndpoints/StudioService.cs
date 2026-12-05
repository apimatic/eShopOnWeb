using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features: lists, bookings, cancellations and staff views, all through the Mindbody SDK.</summary>
public class StudioService
{
    private const int MaxPages = 20;
    private const int MaxRangeDays = 731;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly StudioGateway _gw;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, CatalogContext db, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _db = db;
        _logger = logger;
    }

    // =========================================================================================
    // 1. Classes
    // =========================================================================================

    public async Task<StudioClassListDto> ListClasses(DateTime? from, DateTime? to, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZone(ct);
        var today = TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).Date;
        var start = (from ?? today).Date;
        var end = (to ?? (from == null ? today.AddDays(7) : start.AddDays(7))).Date;
        ValidateRange(start, end);

        var (classes, partial) = await LoadClasses(start, end, null, ct);
        var now = _gw.UtcNow;
        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!TryTimes(c, zone, out var s, out var e)) continue;
            if (!IsOpenToShoppers(c, zone, s, now)) continue;
            list.Add(ToDto(c, s, e));
        }
        return new StudioClassListDto(list.OrderBy(c => c.StartTime).ToList(), partial);
    }

    private async Task<(List<Class> Classes, bool Partial)> LoadClasses(DateTime start, DateTime end, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZone(ct);
        return await _gw.ReadAll<Class>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = StudioGateway.DateForQuery(start, zone),
                RequestEndDateTime = StudioGateway.DateForQuery(end, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClassIds = ids,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse);
        }, MaxPages, ct);
    }

    private static bool TryTimes(Class c, TimeZoneInfo zone, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.StartDateTime is not { } s || c.EndDateTime is not { } e) return false;
        start = StudioGateway.AtSite(s, zone);
        end = StudioGateway.AtSite(e, zone);
        return true;
    }

    /// <summary>The classes a shopper can attend: scheduled, bookable online, not full, not started, inside its booking window.</summary>
    private static bool IsOpenToShoppers(Class c, TimeZoneInfo zone, DateTimeOffset start, DateTimeOffset now)
    {
        if (c.Id is null) return false;
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (start <= now) return false;
        var scheduleType = c.ClassDescription?.Program?.ScheduleType;
        if (scheduleType != null && !scheduleType.Is("Class")) return false;   // enrollments / courses are not drop-in
        if ((c.WebCapacity ?? 0) <= 0) return false;                           // not offered for online booking
        if ((c.WebBooked ?? 0) >= c.WebCapacity) return false;                 // full
        if (c.BookingWindow is { } w)
        {
            if (w.StartDateTime is { } ws && StudioGateway.AtSite(ws, zone) > now) return false;
            if (w.EndDateTime is { } we && StudioGateway.AtSite(we, zone) < now) return false;
        }
        return true;
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name,
        start,
        end,
        c.WebCapacity is { } cap ? Math.Max(0, cap - (c.WebBooked ?? 0)) : null);

    // =========================================================================================
    // 2. Session times
    // =========================================================================================

    public async Task<StudioSlotListDto> ListSlots(int? sessionTypeId, DateTime? from, DateTime? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (from is null || to is null) throw StudioException.BadRequest("from and to dates are required.");
        var start = from.Value.Date;
        var end = to.Value.Date;
        ValidateRange(start, end);

        var type = await FindAppointmentType(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value
            : throw StudioException.Unprocessable("This session type has no set length, so its times cannot be listed.");

        var zone = await _gw.GetSiteZone(ct);
        var (times, partial) = await _gw.ReadAll<string>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.ActiveSessionTimes, r.PaginationResponse);
        }, MaxPages, ct);
        if (partial) throw StudioException.Unavailable("The studio's session times could not be read in full. Try again shortly.");

        var starts = new List<TimeSpan>();
        foreach (var t in times)
        {
            if (TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts)) starts.Add(ts);
            else if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) starts.Add(dt.TimeOfDay);
        }
        starts = starts.Distinct().OrderBy(x => x).ToList();

        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var s in starts)
            {
                var wall = day + s;
                if (zone.IsInvalidTime(wall)) continue;   // does not exist on a spring-forward day
                var st = StudioGateway.AtSite(wall, zone);
                slots.Add(new StudioSlotDto(st, st.AddMinutes(length)));
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, slots);
    }

    private async Task<SessionType> FindAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var (types, partial) = await _gw.ReadAll<SessionType>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, MaxPages, ct);
        var match = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (match == null)
        {
            if (partial) throw StudioException.Unavailable("The studio's session types could not be read in full. Try again shortly.");
            throw StudioException.NotFound($"Session type {sessionTypeId} is not offered.");
        }
        if (match.Type == null || !match.Type.Is("Appointment"))
            throw StudioException.Unprocessable($"Session type {sessionTypeId} is not a one-to-one session.");
        return match;
    }

    // =========================================================================================
    // 3. Booking
    // =========================================================================================

    public async Task<StudioBookingDto> BookClass(string identity, ClassBookingRequest req, CancellationToken ct)
    {
        identity = NormalizeIdentity(identity);
        if (req.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _gw.GetSiteZone(ct);
        var cls = await FindClass(req.ClassId, zone, ct);
        if (!IsOpenToShoppers(cls.Class, zone, cls.Start, _gw.UtcNow))
            throw StudioException.Unprocessable("This class is not open for booking.");

        var clientId = await EnsureClient(identity, req, ct);
        return await BookClassFor(identity, clientId, cls, zone, ct);
    }

    public async Task<StudioBookingDto> BookClassForShopper(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw StudioException.BadRequest("shopper is required.");
        if (req.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var identity = NormalizeIdentity(req.Shopper);
        var zone = await _gw.GetSiteZone(ct);
        var cls = await FindClass(req.ClassId, zone, ct);
        if (cls.Class.IsCanceled == true) throw StudioException.Unprocessable("This class is cancelled.");

        var clientId = await ExistingClient(identity, ct)
            ?? throw StudioException.Unprocessable("This shopper is not a studio client yet; they become one with their first booking.");
        return await BookClassFor(identity, clientId, cls, zone, ct);
    }

    private sealed record FoundClass(Class Class, DateTimeOffset Start, DateTimeOffset End);

    private async Task<FoundClass> FindClass(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).Date;
        var (classes, _) = await LoadClasses(today, today.AddDays(366), new[] { classId }, ct);
        var c = classes.FirstOrDefault(x => x.Id == classId);
        if (c == null || !TryTimes(c, zone, out var s, out var e))
            throw StudioException.NotFound($"Class {classId} was not found in the timetable.");
        return new FoundClass(c, s, e);
    }

    private Task<StudioBookingDto> BookClassFor(string identity, string clientId, FoundClass cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Class.Id!.Value;
        StudioBookingDto Dto(long bookingId) => new(bookingId, "class", cls.Start, cls.End, classId, null,
            cls.Class.Staff?.Id, cls.Class.Location?.Id, cls.Class.ClassDescription?.Name);

        return Once($"class:{identity}:{classId}", "class", identity,
            work: async () =>
            {
                var r = await _gw.Write(t => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, cancellationToken: ct), ct);
                var id = r.Visit?.Id ?? throw StudioException.Unavailable("The studio did not confirm the booking.");
                return (Dto(id), id.ToString(CultureInfo.InvariantCulture));
            },
            reconcile: async rct =>
            {
                // Re-read by the reference we sent: the class id on the client's own schedule.
                var day = cls.Start.DateTime.Date;
                var visits = await ClientVisits(clientId, day, day.AddDays(1), rct);
                var v = visits.FirstOrDefault(x => x.ClassId == classId && !IsCancelled(x));
                return v?.Id is { } vid ? (Dto(vid), vid.ToString(CultureInfo.InvariantCulture)) : null;
            }, ct);
    }

    public async Task<StudioBookingDto> BookAppointment(string identity, AppointmentBookingRequest req, CancellationToken ct)
    {
        identity = NormalizeIdentity(identity);
        if (req.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (req.StartTime is not { } startTime) throw StudioException.BadRequest("startTime is required (ISO-8601 with offset).");

        var type = await FindAppointmentType(req.SessionTypeId, ct);
        var zone = await _gw.GetSiteZone(ct);
        var offers = await FindAvailability(req, type, startTime, zone, ct);

        var clientId = await EnsureClient(identity, req, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);
        var startUtc = startTime.UtcDateTime;
        var endTime = startTime + length;
        StudioBookingDto Dto(long id, Offer offer) => new(id, "appointment", TimeZoneInfo.ConvertTime(startTime, zone), TimeZoneInfo.ConvertTime(endTime, zone),
            null, req.SessionTypeId, offer.StaffId, offer.LocationId, type.Name);

        return await Once($"appt:{identity}:{req.SessionTypeId}:{startUtc.Ticks}", "appointment", identity,
            work: async () =>
            {
                // Try each trainer the studio lists for this time until one accepts (the studio refuses a trainer who is not free).
                for (var i = 0; i < offers.Count; i++)
                {
                    var offer = offers[i];
                    try
                    {
                        var r = await _gw.Write(t => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Authorization = t,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = offer.LocationId,
                                SessionTypeId = req.SessionTypeId,
                                StaffId = offer.StaffId,
                                StartDateTime = TimeZoneInfo.ConvertTime(startTime, zone),
                            },
                        }, cancellationToken: ct), ct);
                        var id = r.Appointment?.Id ?? throw StudioException.Unavailable("The studio did not confirm the booking.");
                        return (Dto(id, offer), id.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (StudioRefusalException) when (i < offers.Count - 1)
                    {
                        _logger.LogInformation("Studio refused trainer {Staff} for this time; trying the next one", offer.StaffId);
                    }
                }
                throw StudioException.Unprocessable("That time is not available for this session type.");
            },
            reconcile: async rct =>
            {
                var day = TimeZoneInfo.ConvertTime(startTime, zone).Date;
                var appts = await ClientAppointments(clientId, day, day.AddDays(1), null, rct);
                var a = appts.FirstOrDefault(x => x.SessionTypeId == req.SessionTypeId && x.StartDateTime is { } s
                    && AppointmentInstantUtc(s) == startUtc && !IsCancelled(x));
                return a?.Id is { } aid ? (Dto(aid, new Offer(startTime, endTime, a.StaffId ?? 0, a.LocationId ?? 0)), aid.ToString(CultureInfo.InvariantCulture)) : null;
            }, ct);
    }

    /// <summary>The studio lists appointments in UTC without an offset: the wall clock of the parsed value is the UTC time.</summary>
    private static DateTime AppointmentInstantUtc(DateTimeOffset parsed) => DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Utc);

    private sealed record Offer(DateTimeOffset Start, DateTimeOffset End, long StaffId, int LocationId);

    /// <summary>The start must be one the studio offers: inside a bookable block of this session type (and location/trainer if named).</summary>
    private async Task<List<Offer>> FindAvailability(AppointmentBookingRequest req, SessionType type, DateTimeOffset startTime, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTime(startTime, zone).Date;
        var (items, partial) = await _gw.ReadAll<Availability>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { req.SessionTypeId },
                RequestStartDate = StudioGateway.DateForQuery(day, zone),
                RequestEndDate = StudioGateway.DateForQuery(day, zone),
                RequestLocationIds = req.LocationId is { } l ? new[] { l } : null,
                RequestStaffIds = req.StaffId is { } s ? new[] { s } : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse);
        }, MaxPages, ct);

        var found = new List<Offer>();
        foreach (var a in items)
        {
            if (a.StartDateTime is not { } s || a.EndDateTime is not { } e) continue;
            var blockStart = StudioGateway.AtSite(s, zone);
            var blockEnd = StudioGateway.AtSite(e, zone);
            // The session must start inside the block and finish before it ends.
            var span = type.DefaultTimeLength is > 0 and var len ? TimeSpan.FromMinutes(len) : TimeSpan.Zero;
            if (startTime < blockStart || startTime + span > blockEnd) continue;
            if (a.Staff?.Id is not { } staffId || a.Location?.Id is not { } locId) continue;
            if (!found.Any(o => o.StaffId == staffId && o.LocationId == locId)) found.Add(new Offer(blockStart, blockEnd, staffId, locId));
        }
        if (found.Count > 0) return found;
        if (partial) throw StudioException.Unavailable("The studio's availability could not be read in full. Try again shortly.");
        throw StudioException.Unprocessable("That time is not available for this session type.");
    }

    // ---- clients -----------------------------------------------------------------------------

    private async Task<string?> ExistingClient(string identity, CancellationToken ct)
    {
        var link = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == ClientKey(identity), ct);
        if (link is { State: StudioClaim.Done, ResultId: { } id }) return id;
        return await FindClientByEmail(identity, ct);
    }

    private static string ClientKey(string identity) => $"client:{identity}";

    private async Task<string?> FindClientByEmail(string email, CancellationToken ct)
    {
        if (!email.Contains('@')) return null;
        var (clients, partial) = await _gw.ReadAll<ClientWithSuspensionInfo>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Clients, r.PaginationResponse);
        }, MaxPages, ct);
        var found = clients.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) && c.Id != null);
        if (found == null && partial)
            throw StudioException.Conflict("The studio's client list could not be searched in full; try again shortly.");
        return found?.Id;
    }

    /// <summary>The shopper's studio client, created once from their eShop identity with their first booking.</summary>
    private async Task<string> EnsureClient(string identity, StudioProfileRequest profile, CancellationToken ct)
    {
        var key = ClientKey(identity);
        var link = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (link is { State: StudioClaim.Done, ResultId: { } existing }) return existing;

        if (!identity.Contains('@'))
            throw StudioException.BadRequest("Your account has no email address, which the studio needs to create your client record.");
        // Already a client at the studio (made there, or this app lost its link): adopt it, no profile needed.
        var adopted = await FindClientByEmail(identity, ct);
        if (adopted != null)
        {
            await SaveLink(key, identity, adopted);
            return adopted;
        }

        RequireProfile(profile);
        await ValidateProfileChoices(profile, ct);

        var result = await Once(key, "client", identity,
            work: async () =>
            {
                var already = await FindClientByEmail(identity, ct);
                if (already != null) return (already, already);
                var id = await AddClient(identity, profile, ct);
                return (id, id);
            },
            reconcile: async rct =>
            {
                var found = await FindClientByEmail(identity, rct);
                return found == null ? null : (found, found);
            }, ct);
        return result;
    }

    private async Task SaveLink(string key, string identity, string clientId)
    {
        _db.StudioClaims.Add(new StudioClaim { Key = key, Kind = "client", Identity = identity, State = StudioClaim.Done, ResultId = clientId });
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // Someone linked it first; the link is the same client.
            foreach (var entry in _db.ChangeTracker.Entries<StudioClaim>().ToList()) entry.State = EntityState.Detached;
        }
    }

    private async Task<string> AddClient(string email, StudioProfileRequest p, CancellationToken ct)
    {
        try
        {
            var r = await _gw.Write(t => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = t,
                Body = new AddClientRequest
                {
                    FirstName = p.FirstName!.Trim(),
                    LastName = p.LastName!.Trim(),
                    Email = email,
                    AddressLine1 = p.StreetAddress!.Trim(),
                    City = p.City!.Trim(),
                    State = p.State!.Trim(),
                    PostalCode = p.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(DateTime.SpecifyKind(p.DateOfBirth!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
                    MobilePhone = p.MobilePhone!.Trim(),
                    ReferredBy = p.ReferralSource!.Trim(),
                    HomeLocation = new Location { Id = p.HomeLocationId },
                },
            }, cancellationToken: ct), ct);
            return r.Client?.Id ?? throw StudioException.Unavailable("The studio did not confirm the new client.");
        }
        catch (StudioRefusalException ex)
        {
            // Refusal remedy: "client already exists" (another request or the studio made it): use that client.
            var found = await FindClientByEmail(email, ct);
            if (found != null)
            {
                _logger.LogWarning("AddClient refused ({Code}); using the existing studio client", ex.Code);
                return found;
            }
            throw;
        }
    }

    private static void RequireProfile(StudioProfileRequest p)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(p.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(p.LastName)) missing.Add("lastName");
        if (p.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw StudioException.BadRequest("With your first booking the studio needs: " + string.Join(", ", missing) + ".");
        if (p.DateOfBirth!.Value.Date >= DateTime.UtcNow.Date)
            throw StudioException.BadRequest("dateOfBirth must be in the past.");
    }

    private async Task ValidateProfileChoices(StudioProfileRequest p, CancellationToken ct)
    {
        var (locations, lPartial) = await _gw.ReadAll<Location>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse);
        }, MaxPages, ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId))
        {
            if (lPartial) throw StudioException.Unavailable("The studio's locations could not be read in full. Try again shortly.");
            throw StudioException.BadRequest($"homeLocationId {p.HomeLocationId} is not a studio location.");
        }

        var referrals = await _gw.Read(t => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = t,
        }, cancellationToken: ct), ct);
        var match = referrals.ReferralTypes?.FirstOrDefault(x => string.Equals(x, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw StudioException.BadRequest("referralSource must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");
        p.ReferralSource = match;
    }

    // =========================================================================================
    // 4. Cancel
    // =========================================================================================

    public async Task CancelClassBooking(string identity, long bookingId, CancellationToken ct)
    {
        identity = NormalizeIdentity(identity);
        var key = $"cancel:class:{bookingId}";
        if (await AlreadyCancelledByCaller(key, identity, ct)) return;

        var clientId = await ExistingClient(identity, ct) ?? throw StudioException.NotFound("Booking not found.");
        var zone = await _gw.GetSiteZone(ct);
        var today = TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).Date;
        var visits = await ClientVisits(clientId, today.AddDays(-1), today.AddDays(366), ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null)
            ?? throw StudioException.NotFound("Booking not found.");
        if (IsCancelled(visit)) return;
        var classId = visit.ClassId!.Value;
        if (bookingId > int.MaxValue) throw StudioException.NotFound("Booking not found.");

        await Once<bool>(key, "cancel", identity,
            work: async () =>
            {
                await _gw.Write(t => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId },
                }, cancellationToken: ct), ct);
                return (true, bookingId.ToString(CultureInfo.InvariantCulture));
            },
            reconcile: async rct =>
            {
                var again = await ClientVisits(clientId, today.AddDays(-1), today.AddDays(366), rct);
                var v = again.FirstOrDefault(x => x.Id == bookingId);
                return v == null || IsCancelled(v) ? (true, bookingId.ToString(CultureInfo.InvariantCulture)) : null;
            }, ct, verifyDone: false);
    }

    public async Task CancelAppointmentBooking(string identity, long bookingId, CancellationToken ct)
    {
        identity = NormalizeIdentity(identity);
        var key = $"cancel:appointment:{bookingId}";
        if (await AlreadyCancelledByCaller(key, identity, ct)) return;

        var clientId = await ExistingClient(identity, ct) ?? throw StudioException.NotFound("Booking not found.");
        if (bookingId is <= 0 or > int.MaxValue) throw StudioException.NotFound("Booking not found.");
        var appt = await GetAppointment(bookingId, clientId, ct)
            ?? throw StudioException.NotFound("Booking not found.");
        if (IsCancelled(appt)) return;

        await Once<bool>(key, "cancel", identity,
            work: async () =>
            {
                await _gw.Write(t => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: ct), ct);
                return (true, bookingId.ToString(CultureInfo.InvariantCulture));
            },
            reconcile: async rct =>
            {
                var a = await GetAppointment(bookingId, clientId, rct);
                return a == null || IsCancelled(a) ? (true, bookingId.ToString(CultureInfo.InvariantCulture)) : null;
            }, ct, verifyDone: false);
    }

    private async Task<bool> AlreadyCancelledByCaller(string key, string identity, CancellationToken ct)
    {
        var done = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (done == null) return false;
        if (done.Identity != identity) throw StudioException.NotFound("Booking not found.");
        return done.State == StudioClaim.Done;
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true || (v.AppointmentStatus != null && (v.AppointmentStatus.Is("Cancelled") || v.AppointmentStatus.Is("LateCancelled")));

    private static bool IsCancelled(Appointment a) =>
        a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"));

    private async Task<List<VisitWithWaitlistInfo>> ClientVisits(string clientId, DateTime from, DateTime to, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZone(ct);
        var (visits, partial) = await _gw.ReadAll<VisitWithWaitlistInfo>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioGateway.DateForQuery(from, zone),
                RequestEndDate = StudioGateway.DateForQuery(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse);
        }, MaxPages, ct);
        if (partial) throw StudioException.Unavailable("Your bookings could not be read in full. Try again shortly.");
        return visits;
    }

    private async Task<List<Appointment>> ClientAppointments(string clientId, DateTime from, DateTime to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZone(ct);
        var (appts, partial) = await _gw.ReadAll<Appointment>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = StudioGateway.DateForQuery(from, zone),
                RequestEndDate = StudioGateway.DateForQuery(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse);
        }, MaxPages, ct);
        if (partial) throw StudioException.Unavailable("Your bookings could not be read in full. Try again shortly.");
        return appts;
    }

    private async Task<Appointment?> GetAppointment(long id, string clientId, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZone(ct);
        var today = TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).Date;
        var list = await ClientAppointments(clientId, today.AddYears(-1), today.AddYears(2), new[] { (int)id }, ct);
        return list.FirstOrDefault(a => a.Id == id && a.ClientId == clientId);
    }

    // =========================================================================================
    // 5. Trainers (admin)
    // =========================================================================================

    public async Task<StudioTrainerListDto> ListTrainers(CancellationToken ct)
    {
        var (staff, partial) = await _gw.ReadAll<Staff>(async (token, limit, offset) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse);
        }, MaxPages, ct);

        var trainers = staff
            .Where(s => s.Id != null && (s.AppointmentInstructor == true || s.ClassTeacher == true))
            .Select(s => new StudioTrainerDto(s.Id!.Value, s.FirstName, s.LastName, s.DisplayName ?? s.Name,
                s.Active ?? false, s.AppointmentInstructor == true, s.ClassTeacher == true,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.Bio, s.ImageUrl))
            .ToList();
        return new StudioTrainerListDto(trainers, partial);
    }

    // =========================================================================================
    // claims
    // =========================================================================================

    /// <summary>
    /// claim -> Mindbody call -> record the result. The claim is a row whose primary key is the claim key, so a
    /// second caller is refused by the store before it reaches Mindbody; a repeat after success is answered
    /// with the stored result.
    /// </summary>
    private async Task<T> Once<T>(string key, string kind, string identity,
        Func<Task<(T Value, string ResultId)>> work,
        Func<CancellationToken, Task<(T Value, string ResultId)?>> reconcile,
        CancellationToken ct, bool verifyDone = true)
    {
        for (var round = 0; ; round++)
        {
            var claim = new StudioClaim { Key = key, Kind = kind, Identity = identity, State = StudioClaim.Pending, CreatedUtc = DateTime.UtcNow };
            _db.StudioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
            {
                // The store refused the second claim for this key (the in-memory store reports it as an ArgumentException).
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
                if (existing == null)
                {
                    if (round >= 2) throw StudioException.Unavailable("The booking could not be recorded. Try again shortly.", ex);
                    continue;   // released between our insert and read
                }
                if (existing.Identity != identity) throw StudioException.Conflict("This is already being handled for someone else.");

                if (existing.State == StudioClaim.Done)
                {
                    if (!verifyDone && Deserialize<T>(existing.Detail) is { } replay0) return replay0;
                    if (!verifyDone && typeof(T) == typeof(bool)) return (T)(object)true;
                    // A booking that no longer exists at the studio (cancelled there) is not a booking to replay.
                    var still = await reconcile(ct);
                    if (still != null) return still.Value.Value;
                    await Release(key);
                }
                else if (DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
                {
                    // Another request holds the claim: wait for it (inside our budget) and answer with its result.
                    var waited = await WaitForDone(key, ct);
                    if (waited != null && Deserialize<T>(waited.Detail) is { } replay) return replay;
                    if (waited != null && typeof(T) == typeof(bool)) return (T)(object)true;
                    throw StudioException.Conflict("This request is already being processed. Try again in a moment.");
                }
                else
                {
                    // The earlier attempt never finished: settle it from Mindbody, or take it over.
                    var settled = await reconcile(ct);
                    if (settled != null)
                    {
                        await Complete(key, settled.Value);
                        return settled.Value.Value;
                    }
                    await Release(key);
                }
                if (round >= 2) throw StudioException.Conflict("This request is already being processed. Try again in a moment.");
                continue;
            }

            try
            {
                // Already done at the studio (an earlier answer was lost, or it was made another way): answer with that.
                if (await reconcile(ct) is { } pre)
                {
                    await Complete(key, pre);
                    return pre.Value;
                }
                var (value, resultId) = await work();
                await Complete(key, (value, resultId));
                return value;
            }
            catch (StudioRefusalException)
            {
                // Remedy: a refusal because it is already done — answer with what the studio holds.
                var found = await TryReconcile(reconcile);
                if (found != null)
                {
                    await Complete(key, found.Value);
                    return found.Value.Value;
                }
                await Release(key);
                throw;
            }
            catch (Exception ex) when (ex is StudioUnknownOutcomeException or OperationCanceledException)
            {
                // The write may have landed: settle it from Mindbody before answering.
                var found = await TryReconcile(reconcile);
                if (found != null)
                {
                    _logger.LogWarning("Studio write {Kind} had an unknown outcome and was found at the studio", kind);
                    await Complete(key, found.Value);
                    return found.Value.Value;
                }
                await Release(key);
                if (ex is OperationCanceledException) throw;
                throw StudioException.Unavailable("The studio did not confirm this request. Nothing was booked; please try again.", ex);
            }
            catch
            {
                await Release(key);
                throw;
            }
        }
    }

    private async Task<StudioClaim?> WaitForDone(string key, CancellationToken ct)
    {
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(300, ct);
            var row = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (row == null) return null;                       // released: the other request failed
            if (row.State == StudioClaim.Done) return row;
        }
        return null;
    }

    private async Task<(T Value, string ResultId)?> TryReconcile<T>(Func<CancellationToken, Task<(T Value, string ResultId)?>> reconcile)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await reconcile(cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Studio re-read to settle a write failed");
            return null;
        }
    }

    private async Task Complete<T>(string key, (T Value, string ResultId) result)
    {
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (row == null) return;
        row.State = StudioClaim.Done;
        row.ResultId = result.ResultId;
        row.Detail = JsonSerializer.Serialize(result.Value, Json);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task Release(string key)
    {
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (row == null) return;
        _db.StudioClaims.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static T? Deserialize<T>(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return default;
        try { return JsonSerializer.Deserialize<T>(detail, Json); }
        catch (JsonException) { return default; }
    }

    // =========================================================================================

    private static string NormalizeIdentity(string identity)
    {
        if (string.IsNullOrWhiteSpace(identity)) throw new StudioException(401, "Sign in to use studio bookings.");
        return identity.Trim().ToLowerInvariant();
    }

    private static void ValidateRange(DateTime start, DateTime end)
    {
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if ((end - start).TotalDays > MaxRangeDays) throw StudioException.BadRequest($"The range may not exceed {MaxRangeDays} days.");
    }
}
