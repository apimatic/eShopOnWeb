using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. Singleton: no per-request state is kept.</summary>
public class StudioService
{
    private const int DefaultClassDays = 7;
    private const int ClassLookAheadDays = 366;

    private readonly StudioGateway _gw;
    private readonly StudioLedger _ledger;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, StudioLedger ledger, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _ledger = ledger;
        _logger = logger;
    }

    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static async Task<T> WithLock<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        // Serialises identical in-flight requests (a client resend racing the original). Striped, so it never grows.
        var gate = Gates[(uint)key.GetHashCode() % (uint)Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    // ------------------------------------------------------------------------------------------
    // time helpers
    // ------------------------------------------------------------------------------------------

    /// <summary>Instant of a class time as returned by Mindbody (see <see cref="StudioGateway"/> zone handling).</summary>
    private static DateTimeOffset ClassInstant(DateTimeOffset? value, TimeZoneInfo zone)
    {
        // Mindbody class times are site wall-clock values; the SDK parses them with an unrelated offset.
        return StudioGateway.FromSiteWallClock(value!.Value.DateTime, zone);
    }

    private static DateTimeOffset StartOfSiteDay(DateOnly day, TimeZoneInfo zone) =>
        StudioGateway.FromSiteWallClock(day.ToDateTime(TimeOnly.MinValue), zone);

    private async Task<(DateOnly Today, TimeZoneInfo Zone)> SiteTodayAsync(CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return (DateOnly.FromDateTime(StudioGateway.InSite(_gw.UtcNow, zone).DateTime), zone);
    }

    /// <summary>Midnight of a site-local day carrying the site's offset, so Mindbody reads the intended date.</summary>
    private static DateTimeOffset DateParam(DateOnly day, TimeZoneInfo zone) => StartOfSiteDay(day, zone);

    // ------------------------------------------------------------------------------------------
    // 1. classes
    // ------------------------------------------------------------------------------------------

    private async Task<List<Class>> ReadClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, bool shopperView, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return await _gw.ReadAllAsync<Class>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = DateParam(from, zone),
                RequestEndDateTime = DateParam(to, zone),
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
        }, false, ct));
    }

    private static bool Attendable(Class c, DateTimeOffset now, TimeZoneInfo zone)
    {
        return c.Id != null && c.StartDateTime != null && c.EndDateTime != null
            && c.IsCanceled != true
            && c.Active != false
            && ClassInstant(c.StartDateTime, zone) > now;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        int? spots = c.MaxCapacity != null ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null;
        return new StudioClassDto(
            c.Id!.Value,
            c.ClassDescription?.Name ?? "Class",
            StudioTime.Iso(ClassInstant(c.StartDateTime, zone)),
            StudioTime.Iso(ClassInstant(c.EndDateTime, zone)),
            c.Location?.Id,
            c.Location?.Name,
            c.Staff?.Name ?? c.Staff?.DisplayName,
            spots,
            spots == 0,
            c.IsWaitlistAvailable == true);
    }

    public async Task<IReadOnlyList<StudioClassDto>> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (today, zone) = await SiteTodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from == null ? today.AddDays(DefaultClassDays) : start.AddDays(DefaultClassDays));
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        var all = new List<Class>();
        // Mindbody answers large windows slowly; walk it in monthly chunks.
        for (var chunk = start; chunk <= end; chunk = chunk.AddDays(31))
        {
            var chunkEnd = chunk.AddDays(30) < end ? chunk.AddDays(30) : end;
            all.AddRange(await ReadClassesAsync(chunk, chunkEnd, null, true, ct));
        }

        var now = _gw.UtcNow;
        return all.Where(c => Attendable(c, now, zone))
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .OrderBy(c => ClassInstant(c.StartDateTime, zone))
            .Select(c => ToDto(c, zone))
            .ToList();
    }

    // ------------------------------------------------------------------------------------------
    // 2. session times
    // ------------------------------------------------------------------------------------------

    private async Task<SessionType> GetOnlineSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _gw.ReadAllAsync<SessionType>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, false, ct));
        return types.FirstOrDefault(t => t.Id == id && t.Type == Type1.Appointment) ?? throw new StudioException(404, $"Session type {id} is not offered.");
    }

    private async Task<List<TimeOnly>> ReadStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gw.CallAsync((token, o, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestScheduleType = MindbodyPublicApi.Models.Enums.RequestScheduleType.Appointment,
            RequestLimit = 200,
        }, o, c), false, ct);

        var raw = response.SessionTypeActiveSessionTimes?.Where(g => g.SessionTypeId == sessionTypeId).SelectMany(g => g.ActiveSessionTimes ?? Array.Empty<string>()).ToList()
            ?? new List<string>();
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                times.Add(t);
            }
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            {
                times.Add(TimeOnly.FromDateTime(dt));
            }
        }

        if (raw.Count > 0 && times.Count == 0)
        {
            throw new StudioException(502, "The studio returned session times in an unexpected format.");
        }

        return times.ToList();
    }

    private static IEnumerable<DateTimeOffset> ExpandStarts(List<TimeOnly> grid, DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall))
                {
                    continue; // the clock skips this time on a daylight-saving change
                }

                yield return StudioGateway.FromSiteWallClock(wall, zone);
            }
        }
    }

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        var zone = await _gw.GetSiteZoneAsync(ct);
        var type = await GetOnlineSessionTypeAsync(sessionTypeId, ct);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var grid = await ReadStartGridAsync(sessionTypeId, ct);
        return ExpandStarts(grid, from, to, zone)
            .Select(s => new StudioSlotDto(StudioTime.Iso(s), StudioTime.Iso(s.AddMinutes(length))))
            .ToList();
    }

    // ------------------------------------------------------------------------------------------
    // studio client (created once from the eShop identity)
    // ------------------------------------------------------------------------------------------

    private static string NormaliseEmail(string identity) => identity.Trim().ToLowerInvariant();

    private async Task<ClientWithSuspensionInfo?> FindClientAsync(string email, CancellationToken ct)
    {
        var found = await _gw.ReadAllAsync<ClientWithSuspensionInfo>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<ClientWithSuspensionInfo>?)r.Clients, r.PaginationResponse?.TotalResults);
        }, false, ct));

        return found.Where(c => string.Equals(c.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id))
            .OrderByDescending(c => c.Active == true)
            .ThenBy(c => c.UniqueId)
            .FirstOrDefault();
    }

    private static IReadOnlyList<string> MissingProfileFields(StudioClientProfile p, IReadOnlyCollection<string> required)
    {
        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", p.HomeLocationId != null);
        Need("addressLine1", !string.IsNullOrWhiteSpace(p.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(p.City));
        Need("state", !string.IsNullOrWhiteSpace(p.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(p.PostalCode));
        Need("birthDate", p.BirthDate != null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(p.MobilePhone));
        Need("referralSource", !string.IsNullOrWhiteSpace(p.ReferralSource));
        return missing;
    }

    /// <summary>Returns the studio client id for the identity, creating the client once if needed.</summary>
    public async Task<(string ClientId, bool Created)> EnsureClientAsync(string identity, StudioClientProfile? profile, bool createIfMissing, CancellationToken ct)
    {
        var email = NormaliseEmail(identity);
        var existing = await FindClientAsync(email, ct);
        if (existing != null)
        {
            return (existing.Id!, false);
        }

        if (!createIfMissing)
        {
            throw new StudioException(404, "No studio client exists for this shopper.");
        }

        return await WithLock("client:" + email, async () =>
        {
            // A concurrent request for the same shopper may have created the client meanwhile.
            var again = await FindClientAsync(email, ct);
            if (again != null)
            {
                return (again.Id!, false);
            }

            return (await CreateClientAsync(email, profile, ct), true);
        }, ct);
    }

    private async Task<string> CreateClientAsync(string email, StudioClientProfile? p, CancellationToken ct)
    {
        if (p == null)
        {
            throw new StudioException(400, "First booking: please provide homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referralSource.");
        }

        var required = (await _gw.CallAsync((token, o, c) => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
        }, o, c), false, ct)).RequiredClientFields ?? Array.Empty<string>();

        var missing = MissingProfileFields(p, required);
        if (missing.Count > 0)
        {
            throw new StudioException(400, "Missing details for a new studio client: " + string.Join(", ", missing) + ".");
        }

        // the home location and referral source must be ones the studio offers
        var locations = await ReadLocationsAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == p.HomeLocationId)
            ?? throw new StudioException(400, $"Location {p.HomeLocationId} is not one of the studio's locations.");

        var referral = (await _gw.CallAsync((token, o, c) => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
        }, o, c), false, ct)).ReferralTypes ?? Array.Empty<string>();
        var matched = referral.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "referralSource must be one of: " + string.Join(", ", referral) + ".");

        var local = email.Contains('@') ? email.Split('@')[0] : email;
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? "Shopper" : p.LastName!.Trim();
        var contactEmail = email.Contains('@') ? email : p.Email?.Trim();

        try
        {
            var added = await _gw.CallAsync((token, o, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = contactEmail,
                    AddressLine1 = p.AddressLine1!.Trim(),
                    City = p.City!.Trim(),
                    State = p.State!.Trim(),
                    PostalCode = p.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(p.BirthDate!.Value.Date, TimeSpan.Zero),
                    MobilePhone = p.MobilePhone!.Trim(),
                    ReferredBy = matched,
                    HomeLocation = new Location { Id = home.Id },
                },
            }, o, c), true, ct);

            if (string.IsNullOrEmpty(added.Client?.Id))
            {
                throw new StudioException(502, "The studio did not return the new client.");
            }

            return added.Client!.Id!;
        }
        catch (StudioException ex) when (ex.StatusCode is 503 or 504 or 502)
        {
            // The write may have landed even though we got no usable answer: settle by looking it up.
            var settled = await FindClientAsync(email, ct);
            if (settled != null)
            {
                return settled.Id!;
            }

            throw;
        }
    }

    private async Task<List<Location>> ReadLocationsAsync(CancellationToken ct)
    {
        return await _gw.ReadAllAsync<Location>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }, false, ct));
    }

    // ------------------------------------------------------------------------------------------
    // visits & appointments of one client
    // ------------------------------------------------------------------------------------------

    private async Task<List<Visit>> ReadVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return await _gw.ReadAllAsync<Visit>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DateParam(from, zone),
                RequestEndDate = DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Visit>?)r.Visits, r.PaginationResponse?.TotalResults);
        }, false, ct));
    }

    private static bool VisitCancelled(Visit v) => v.LateCancelled == true || v.Action == Action1.Removed;

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return await _gw.ReadAllAsync<Appointment>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = DateParam(from, zone),
                RequestEndDate = DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse?.TotalResults);
        }, false, ct));
    }

    private static bool AppointmentCancelled(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    // ------------------------------------------------------------------------------------------
    // 3. book a class (shopper and front desk)
    // ------------------------------------------------------------------------------------------

    public Task<(StudioBookingDto Booking, bool Replay)> BookClassAsync(string identity, BookClassRequest req, CancellationToken ct) =>
        BookClassCoreAsync(identity, req.ClassId, req.Waitlist, req, shopperView: true, ct);

    public Task<(StudioBookingDto Booking, bool Replay)> BookClassForAsync(AdminBookClassRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper))
        {
            throw new StudioException(400, "shopper is required.");
        }

        return BookClassCoreAsync(req.Shopper!, req.ClassId, req.Waitlist, req.Client, shopperView: false, ct);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(string identity, int? classId, bool? waitlist, StudioClientProfile? profile, bool shopperView, CancellationToken ct)
    {
        if (classId is null or <= 0)
        {
            throw new StudioException(400, "classId is required.");
        }

        var (today, zone) = await SiteTodayAsync(ct);
        var now = _gw.UtcNow;

        // the class must come from the timetable this caller is allowed to see
        var candidates = await ReadClassesAsync(today.AddDays(-1), today.AddDays(ClassLookAheadDays), new[] { classId.Value }, shopperView, ct);
        var cls = candidates.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, $"Class {classId} was not found in the timetable.");
        if (cls.IsCanceled == true)
        {
            throw new StudioException(409, "This class has been cancelled.");
        }

        if (cls.StartDateTime == null || ClassInstant(cls.StartDateTime, zone) <= now)
        {
            throw new StudioException(409, "This class has already started.");
        }

        if (shopperView && cls.Active == false)
        {
            throw new StudioException(404, $"Class {classId} was not found in the timetable.");
        }

        var (clientId, created) = await EnsureClientAsync(identity, profile, true, ct);
        var classDay = DateOnly.FromDateTime(cls.StartDateTime.Value.DateTime);
        var startIso = StudioTime.Iso(ClassInstant(cls.StartDateTime, zone));
        var endIso = StudioTime.Iso(ClassInstant(cls.EndDateTime, zone));

        var result = await WithLock($"book-class:{clientId}:{classId}", async () =>
        {
            // a repeat of a booking that already succeeded is a success, not an error
            var visits = await ReadVisitsAsync(clientId, classDay, classDay, ct);
            var prior = visits.FirstOrDefault(v => v.ClassId == classId && !VisitCancelled(v));
            if (prior?.Id != null)
            {
                return (new StudioBookingDto(prior.Id.Value, "class", "Booked", created, startIso, endIso, false), true);
            }

            var full = cls.MaxCapacity != null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity;
            if (full && !(waitlist == true && cls.IsWaitlistAvailable == true))
            {
                throw new StudioException(409, cls.IsWaitlistAvailable == true ? "This class is full; set waitlist to join the waitlist." : "This class is full.");
            }

            try
            {
                var added = await _gw.CallAsync((token, o, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId.Value,
                        Waitlist = full ? true : null,
                        SendEmail = false,
                    },
                }, o, c), true, ct);

                if (added.Visit?.WaitlistEntryId != null)
                {
                    return (new StudioBookingDto(added.Visit.WaitlistEntryId.Value, "class", "Waitlisted", created, startIso, endIso, true), false);
                }

                var id = added.Visit?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                return (new StudioBookingDto(id, "class", "Booked", created, startIso, endIso, false), false);
            }
            catch (StudioException ex) when (ex.StatusCode is 503 or 504 or 502)
            {
                // outcome unknown: look for the visit before reporting anything
                var settled = (await ReadVisitsAsync(clientId, classDay, classDay, ct)).FirstOrDefault(v => v.ClassId == classId && !VisitCancelled(v));
                if (settled?.Id != null)
                {
                    return (new StudioBookingDto(settled.Id.Value, "class", "Booked", created, startIso, endIso, false), false);
                }

                throw;
            }
        }, ct);

        await _ledger.RecordAsync(NormaliseEmail(identity), StudioBooking.CLASS, result.Item1.BookingId, ct);
        return result;
    }

    // ------------------------------------------------------------------------------------------
    // 3. book a one-to-one session
    // ------------------------------------------------------------------------------------------

    public async Task<(StudioBookingDto, bool)> BookAppointmentAsync(string identity, BookAppointmentRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId is null or <= 0 || req.LocationId is null or <= 0 || req.StartTime is null)
        {
            throw new StudioException(400, "sessionTypeId, locationId and startTime are required.");
        }

        var zone = await _gw.GetSiteZoneAsync(ct);
        var type = await GetOnlineSessionTypeAsync(req.SessionTypeId.Value, ct);
        var locations = await ReadLocationsAsync(ct);
        if (locations.All(l => l.Id != req.LocationId))
        {
            throw new StudioException(400, $"Location {req.LocationId} is not one of the studio's locations.");
        }

        var start = req.StartTime.Value;
        if (start <= _gw.UtcNow)
        {
            throw new StudioException(409, "That time has already passed.");
        }

        // the start must be one of the times the studio offers for that session type on that day
        var local = StudioGateway.InSite(start, zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        var grid = await ReadStartGridAsync(type.Id!.Value, ct);
        var offered = ExpandStarts(grid, day, day, zone).Any(s => s == start);
        if (!offered)
        {
            throw new StudioException(422, "That is not a time at which this session type can start.");
        }

        // and a trainer must actually be free then
        var bookable = await ReadBookableAsync(type.Id.Value, req.LocationId.Value, day, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? type.StaffTimeLength ?? 60);
        var free = bookable.Where(a => a.Staff?.Id != null && a.StartDateTime != null
                && StudioGateway.FromSiteWallClock(a.StartDateTime.Value.DateTime, zone) <= start
                && start <= StudioGateway.FromSiteWallClock((a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime, zone)
                && (req.StaffId == null || a.Staff!.Id == req.StaffId))
            .Select(a => a.Staff!.Id!.Value).Distinct().ToList();
        if (free.Count == 0)
        {
            throw new StudioException(422, req.StaffId != null ? "That trainer is not free at that time." : "No trainer is free at that time.");
        }

        var staffId = req.StaffId ?? free[0];
        var (clientId, created) = await EnsureClientAsync(identity, req, true, ct);
        var startIso = StudioTime.Iso(start);
        var endIso = StudioTime.Iso(start + length);

        var result = await WithLock($"book-appt:{clientId}:{type.Id}:{start.UtcTicks}", async () =>
        {
            var existing = await FindAppointmentAsync(clientId, type.Id.Value, start, zone, ct);
            if (existing?.Id != null)
            {
                return (new StudioBookingDto(existing.Id.Value, "appointment", "Booked", created, startIso, endIso, false), true);
            }

            try
            {
                var added = await _gw.CallAsync((token, o, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = req.LocationId.Value,
                        SessionTypeId = type.Id,
                        StaffId = staffId,
                        StartDateTime = new DateTimeOffset(local.DateTime, TimeSpan.Zero),
                        SendEmail = false,
                    },
                }, o, c), true, ct);

                var id = added.Appointment?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                return (new StudioBookingDto(id, "appointment", "Booked", created, startIso, endIso, false), false);
            }
            catch (StudioException ex) when (ex.StatusCode is 503 or 504 or 502)
            {
                var settled = await FindAppointmentAsync(clientId, type.Id.Value, start, zone, ct);
                if (settled?.Id != null)
                {
                    return (new StudioBookingDto(settled.Id.Value, "appointment", "Booked", created, startIso, endIso, false), false);
                }

                throw;
            }
        }, ct);

        await _ledger.RecordAsync(NormaliseEmail(identity), StudioBooking.APPOINTMENT, result.Item1.BookingId, ct);
        return result;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(StudioGateway.InSite(start, zone).DateTime);
        var list = await ReadAppointmentsAsync(clientId, day, day, null, ct);
        return list.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && !AppointmentCancelled(a) && a.StartDateTime != null
            && StudioGateway.FromSiteWallClock(a.StartDateTime.Value.DateTime, zone) == start);
    }

    private async Task<List<Availability>> ReadBookableAsync(int sessionTypeId, int locationId, DateOnly day, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return await _gw.ReadAllAsync<Availability>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = DateParam(day, zone),
                RequestEndDate = DateParam(day.AddDays(1), zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
        }, false, ct));
    }

    // ------------------------------------------------------------------------------------------
    // 4. cancel
    // ------------------------------------------------------------------------------------------

    public async Task CancelClassBookingAsync(string identity, long bookingId, CancellationToken ct)
    {
        var (today, zone) = await SiteTodayAsync(ct);
        var (clientId, _) = await EnsureClientAsync(identity, null, false, ct);

        await WithLock($"cancel-class:{clientId}:{bookingId}", async () =>
        {
            var visits = await ReadVisitsAsync(clientId, today.AddDays(-1), today.AddDays(ClassLookAheadDays), ct);
            // only the caller's own visits are searched, so someone else's id is simply not found
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null);
            if (visit == null)
            {
                // Mindbody forgets a cancelled visit. If it was this shopper's booking, a resent cancel succeeds.
                if (await _ledger.ExistsAsync(NormaliseEmail(identity), StudioBooking.CLASS, bookingId, ct))
                {
                    return 0;
                }

                throw new StudioException(404, "Booking not found.");
            }

            if (VisitCancelled(visit))
            {
                return 0; // a resend of a cancel that already went through
            }

            if (visit.StartDateTime != null && ClassInstant(visit.StartDateTime, zone) <= _gw.UtcNow)
            {
                throw new StudioException(409, "This class has already started and can no longer be cancelled.");
            }

            try
            {
                await _gw.CallAsync((token, o, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        SendEmail = false,
                    },
                }, o, c), true, ct);
            }
            catch (StudioException ex) when (ex.StatusCode is 503 or 504 or 502)
            {
                var after = (await ReadVisitsAsync(clientId, today.AddDays(-1), today.AddDays(ClassLookAheadDays), ct)).FirstOrDefault(v => v.Id == bookingId);
                if (after == null || VisitCancelled(after))
                {
                    return 0;
                }

                throw;
            }

            return 0;
        }, ct);
    }

    public async Task CancelAppointmentBookingAsync(string identity, long bookingId, CancellationToken ct)
    {
        var (today, zone) = await SiteTodayAsync(ct);
        var (clientId, _) = await EnsureClientAsync(identity, null, false, ct);
        if (bookingId > int.MaxValue)
        {
            throw new StudioException(404, "Booking not found.");
        }

        await WithLock($"cancel-appt:{clientId}:{bookingId}", async () =>
        {
            var list = await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(ClassLookAheadDays), new[] { (int)bookingId }, ct);
            var appt = list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
            if (appt == null)
            {
                if (await _ledger.ExistsAsync(NormaliseEmail(identity), StudioBooking.APPOINTMENT, bookingId, ct))
                {
                    return 0;
                }

                throw new StudioException(404, "Booking not found.");
            }

            if (AppointmentCancelled(appt))
            {
                return 0;
            }

            if (appt.StartDateTime != null && StudioGateway.FromSiteWallClock(appt.StartDateTime.Value.DateTime, zone) <= _gw.UtcNow)
            {
                throw new StudioException(409, "This session has already started and can no longer be cancelled.");
            }

            try
            {
                await _gw.CallAsync((token, o, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, o, c), true, ct);
            }
            catch (StudioException ex) when (ex.StatusCode is 503 or 504 or 502)
            {
                // Mindbody stops listing a cancelled appointment, so absence (we saw it before) means cancelled.
                var after = (await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(ClassLookAheadDays), new[] { (int)bookingId }, ct)).FirstOrDefault();
                if (after == null || AppointmentCancelled(after))
                {
                    return 0;
                }

                throw;
            }

            return 0;
        }, ct);
    }

    // ------------------------------------------------------------------------------------------
    // 5. trainers
    // ------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gw.ReadAllAsync<Staff>((limit, offset) => _gw.CallAsync(async (token, o, c) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, false, ct));

        return staff.Where(s => s.Id != null)
            .Select(s => new StudioTrainerDto(
                s.Id!.Value, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.AppointmentInstructor, s.ClassTeacher,
                s.Bio, s.ImageUrl))
            .ToList();
    }
}
