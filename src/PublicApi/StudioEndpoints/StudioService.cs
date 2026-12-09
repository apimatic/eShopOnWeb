using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio business logic on top of the Mindbody SDK.</summary>
public class StudioService
{
    /// <summary>
    /// Mindbody sends site-local wall-clock times with no offset (despite documenting UTC); the SDK attaches an arbitrary offset, so only the clock part is used;
    /// see <see cref="ToSite"/>.
    /// </summary>
    private const int ClassHorizonDays = 180;
    private const int MaxRangeDays = 92;

    // Striped locks: two requests for the same intent in this process run one after the other, the second then
    // finds the first one's booking at Mindbody and returns it. Other instances are covered by the same re-read.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly StudioGateway _gw;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;

    public StudioService(StudioGateway gw, UserManager<ApplicationUser> users, IMemoryCache cache)
    {
        _gw = gw;
        _users = users;
        _cache = cache;
    }

    private static async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var sem = Locks[(uint)key.GetHashCode() % Locks.Length];
        await sem.WaitAsync(ct);
        return new Releaser(sem);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _s;
        public Releaser(SemaphoreSlim s) => _s = s;
        public void Dispose() => _s.Release();
    }

    // ---------------------------------------------------------------- time helpers

    /// <summary>Converts an SDK time (read as UTC) into a time with the site's offset.</summary>
    private static DateTimeOffset ToSite(DateTimeOffset sdkValue, TimeZoneInfo zone) =>
        StudioGateway.FromSiteWallClock(sdkValue.DateTime, zone);

    /// <summary>A site wall-clock time as the SDK sends it (a date-time written in UTC form).</summary>
    private static DateTimeOffset ToWire(DateTimeOffset siteTime) =>
        new(DateTime.SpecifyKind(siteTime.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static DateTimeOffset DateWire(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private async Task<(TimeZoneInfo Zone, DateOnly Today)> SiteNowAsync(CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        return (zone, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).DateTime));
    }

    // ---------------------------------------------------------------- 1. classes

    public async Task<StudioClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (zone, today) = await SiteNowAsync(ct);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? from.Value.AddDays(7) : today.AddDays(7));
        if (end < start)
        {
            throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        }

        if (end.DayNumber - start.DayNumber > MaxRangeDays)
        {
            throw new StudioException(400, "range_too_large", $"The range may span at most {MaxRangeDays} days.");
        }

        var classes = await FetchClassesAsync(start, end, null, onlineOnly: true, ct);
        var windowStart = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(start.ToDateTime(TimeOnly.MinValue)));
        var windowEnd = new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue),
            zone.GetUtcOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        var now = _gw.UtcNow;

        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c) || c.StartDateTime is null || c.EndDateTime is null)
            {
                continue;
            }

            var s = ToSite(c.StartDateTime.Value, zone);
            var e = ToSite(c.EndDateTime.Value, zone);
            if (e <= now || s < windowStart || s >= windowEnd)
            {
                continue;
            }

            list.Add(ToDto(c, s, e));
        }

        return new StudioClassesResponse(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"),
            list.OrderBy(x => x.StartTime, StringComparer.Ordinal).ThenBy(x => x.ClassId).ToList());
    }

    private static bool IsAttendable(Class c) =>
        c.IsCanceled != true && c.Active != false && c.ClassDescription?.Active != false;

    private static StudioClassDto ToDto(Class c, DateTimeOffset s, DateTimeOffset e)
    {
        var capacity = c.MaxCapacity;
        var booked = c.TotalBooked;
        return new StudioClassDto(c.Id ?? 0, c.ClassDescription?.Name, StudioGateway.Iso(s), StudioGateway.Iso(e),
            c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, capacity, booked,
            capacity.HasValue && booked.HasValue && booked >= capacity, c.IsWaitlistAvailable == true);
    }

    private Task<List<Class>> FetchClassesAsync(DateOnly start, DateOnly end, IReadOnlyList<int>? ids, bool onlineOnly,
        CancellationToken ct) =>
        _gw.PageAll<Class>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClassApi.GetClasses(
                new Req.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = DateWire(start),
                    RequestEndDateTime = DateWire(end.AddDays(1)),
                    RequestClassIds = ids,
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = onlineOnly,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse);
        });

    // ---------------------------------------------------------------- 2. slots

    public async Task<StudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
        {
            throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        }

        if (to.DayNumber - from.DayNumber > 366)
        {
            throw new StudioException(400, "range_too_large", "The range may span at most 366 days.");
        }

        var zone = await _gw.GetSiteZoneAsync(ct);
        var type = await GetSessionTypeAsync(sessionTypeId, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var response = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: ct), ct);

        // The per-session-type list is the complete set; the flat list is paged and is the fallback.
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(g => g.SessionTypeId == sessionTypeId)
                      ?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes
                  ?? new List<string>();

        var times = raw.Select(ParseTimeOfDay).Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();
        var now = _gw.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall))
                {
                    continue;
                }

                var s = StudioGateway.FromSiteWallClock(wall, zone);
                if (s <= now)
                {
                    continue;
                }

                slots.Add(new StudioSlotDto(StudioGateway.Iso(s), StudioGateway.Iso(s.AddMinutes(length))));
            }
        }

        return new StudioSlotsResponse(sessionTypeId, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots);
    }

    private static TimeOnly? ParseTimeOfDay(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)
            && s.Contains('T'))
        {
            return TimeOnly.FromDateTime(dto.DateTime);
        }

        return TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    private async Task<SessionType> GetSessionTypeAsync(int id, CancellationToken ct)
    {
        var all = await _gw.PageAll<SessionType>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.SiteApi.GetSessionTypes(
                new Req.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse);
        });

        return all.FirstOrDefault(t => t.Id == id && t.Type == Type1.Appointment)
               ?? throw new StudioException(400, "unknown_session_type", $"Session type {id} is not offered by the studio.");
    }

    // ---------------------------------------------------------------- client (shopper) resolution

    private static string ClientIdFor(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return "es" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private async Task<ApplicationUser> FindUserAsync(string? username, bool admin)
    {
        var user = string.IsNullOrWhiteSpace(username) ? null : await _users.FindByNameAsync(username);
        return user ?? throw new StudioException(admin ? 404 : 401, admin ? "shopper_not_found" : "unknown_user",
            admin ? "No such shopper." : "The signed-in user does not exist.");
    }

    private async Task<ClientWithSuspensionInfo?> GetClientAsync(string clientId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClients(
            new Req.ClientApi.GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientIDs = new[] { clientId },
                RequestIncludeInactive = true,
            }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns the shopper's studio client id, creating the client once from the eShop identity if needed.</summary>
    private async Task<string> EnsureClientAsync(ApplicationUser user, StudioProfile? profile, bool mayCreate, CancellationToken ct)
    {
        var clientId = ClientIdFor(user.Id);
        if (await GetClientAsync(clientId, ct) is { } existing)
        {
            if (existing.Active == false)
            {
                throw new StudioException(409, "client_inactive", "The studio account is inactive; please contact the studio.");
            }

            return clientId;
        }

        if (!mayCreate)
        {
            throw new StudioException(409, "client_not_registered", "The shopper is not yet a client of the studio.");
        }

        using var guard = await LockAsync("client:" + clientId, ct);
        if (await GetClientAsync(clientId, ct) != null)
        {
            return clientId;
        }

        var missing = new List<string>();
        if (profile?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(profile?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(profile?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(profile?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(profile?.PostalCode)) missing.Add("postalCode");
        if (profile?.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(profile?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(profile?.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
        {
            throw new StudioException(400, "client_profile_required",
                "A first booking needs these details: " + string.Join(", ", missing) + ".");
        }

        await ValidateLocationAsync(profile!.HomeLocationId!.Value, ct);
        await ValidateReferralAsync(profile.ReferralSource!, ct);

        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.UserName;
        var local = (email ?? "shopper").Split('@')[0];
        var request = new AddClientRequest
        {
            NewId = clientId,
            FirstName = string.IsNullOrWhiteSpace(profile.FirstName) ? local : profile.FirstName!.Trim(),
            LastName = string.IsNullOrWhiteSpace(profile.LastName) ? "eShop" : profile.LastName!.Trim(),
            Email = email,
            AddressLine1 = profile.AddressLine1!.Trim(),
            City = profile.City!.Trim(),
            State = profile.State!.Trim(),
            PostalCode = profile.PostalCode!.Trim(),
            MobilePhone = profile.MobilePhone!.Trim(),
            BirthDate = DateWire(profile.BirthDate!.Value),
            ReferredBy = profile.ReferralSource!.Trim(),
            HomeLocation = new Location { Id = profile.HomeLocationId },
        };

        try
        {
            await _gw.CallAsync(token => _gw.Client.ClientApi.AddClient(
                new Req.ClientApi.AddClientOperationRequest { SiteId = _gw.SiteId, Authorization = token, Body = request },
                cancellationToken: ct), ct);
        }
        catch (StudioException ex)
        {
            // Another attempt (or instance) may have created it, or the answer got lost: re-read by the id we sent.
            if (await GetClientAsync(clientId, ct) != null)
            {
                return clientId;
            }

            if (ex.Status == 409 || ex.Status == 400)
            {
                throw new StudioException(ex.Status, ex.Code, ex.Message, inner: ex);
            }

            throw;
        }

        return clientId;
    }

    private async Task ValidateLocationAsync(int id, CancellationToken ct)
    {
        var all = await _gw.PageAll<Location>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.SiteApi.GetLocations(
                new Req.SiteApi.GetLocationsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse);
        });
        if (all.All(l => l.Id != id))
        {
            throw new StudioException(400, "unknown_location", $"Location {id} is not one of the studio's locations.");
        }
    }

    private async Task ValidateReferralAsync(string source, CancellationToken ct)
    {
        var r = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClientReferralTypes(
            new Req.ClientApi.GetClientReferralTypesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestIncludeInactive = false,
            }, cancellationToken: ct), ct);
        var allowed = r.ReferralTypes ?? new List<string>();
        if (!allowed.Contains(source.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new StudioException(400, "unknown_referral_source",
                "referralSource must be one of: " + string.Join(", ", allowed) + ".");
        }
    }

    /// <summary>A shopper who is not a studio client has no bookings: report that as not-found, not as a studio error.</summary>
    private async Task<string> ExistingClientIdAsync(ApplicationUser user, CancellationToken ct)
    {
        var clientId = ClientIdFor(user.Id);
        return await GetClientAsync(clientId, ct) != null
            ? clientId
            : throw new StudioException(404, "booking_not_found", "No such booking.");
    }

    // ---------------------------------------------------------------- schedule lookups

    private Task<List<VisitWithWaitlistInfo>> ClientVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        _gw.PageAll<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClientSchedule(
                new Req.ClientApi.GetClientScheduleOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = DateWire(from),
                    RequestEndDate = DateWire(to),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse);
        });

    private Task<List<Appointment>> ClientAppointmentsAsync(string clientId, DateOnly from, DateOnly to,
        IReadOnlyList<int>? ids, CancellationToken ct) =>
        _gw.PageAll<Appointment>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(
                new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestAppointmentIds = ids,
                    RequestStartDate = DateWire(from),
                    RequestEndDate = DateWire(to),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse);
        });

    private static bool IsCancelled(Appointment a) =>
        a.Status is { } s && (s == Status.Cancelled || s == Status.LateCancelled);

    // ---------------------------------------------------------------- 3. book a class

    public Task<StudioBookingResponse> BookClassAsync(string? username, ClassBookingRequest request, CancellationToken ct) =>
        BookClassCoreAsync(username, request.ClassId, request, admin: false, ct);

    public Task<StudioBookingResponse> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct) =>
        BookClassCoreAsync(request.Shopper, request.ClassId, null, admin: true, ct);

    private async Task<StudioBookingResponse> BookClassCoreAsync(string? username, int classId, StudioProfile? profile,
        bool admin, CancellationToken ct)
    {
        if (classId <= 0)
        {
            throw new StudioException(400, "invalid_class", "classId is required.");
        }

        var user = await FindUserAsync(username, admin);
        var (zone, today) = await SiteNowAsync(ct);

        var found = await FetchClassesAsync(today, today.AddDays(ClassHorizonDays), new[] { classId }, onlineOnly: !admin, ct);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null || cls.IsCanceled == true
            || (!admin && !IsAttendable(cls)))
        {
            throw new StudioException(409, "class_not_bookable", "That class is not available for booking.");
        }

        var start = ToSite(cls.StartDateTime.Value, zone);
        var end = ToSite(cls.EndDateTime.Value, zone);
        if (end <= _gw.UtcNow)
        {
            throw new StudioException(409, "class_not_bookable", "That class has already taken place.");
        }

        var clientId = await EnsureClientAsync(user, profile, mayCreate: !admin, ct);
        var classDate = DateOnly.FromDateTime(start.DateTime);

        using var guard = await LockAsync($"class:{clientId}:{classId}", ct);

        // An earlier (or concurrent, or re-sent) request may already have placed the shopper: same success.
        if (await FindClassVisitAsync(clientId, classId, classDate, ct) is { } existing)
        {
            return ClassResult(existing.Id ?? 0, classId, start, end);
        }

        if (cls.MaxCapacity.HasValue && cls.TotalBooked >= cls.MaxCapacity && cls.IsWaitlistAvailable != true)
        {
            throw new StudioException(409, "class_full", "That class is full.");
        }

        try
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClassApi.AddClientToClass(
                new Req.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        SendEmail = false,
                        RequirePayment = false,
                    },
                }, cancellationToken: ct), ct);
            var visit = r.Visit;
            if (visit?.Id is { } id && visit.WaitlistEntryId is null)
            {
                return ClassResult(id, classId, start, end);
            }

            if (visit?.WaitlistEntryId is { } w)
            {
                return new StudioBookingResponse(w, "class", classId, StudioGateway.Iso(start), StudioGateway.Iso(end), "waitlisted");
            }
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status is 409)
        {
            // The write may have been applied (or the studio says the shopper is already in): settle by re-reading.
            if (await FindClassVisitAsync(clientId, classId, classDate, ct) is { } settled)
            {
                return ClassResult(settled.Id ?? 0, classId, start, end);
            }

            throw;
        }

        if (await FindClassVisitAsync(clientId, classId, classDate, ct) is { } after)
        {
            return ClassResult(after.Id ?? 0, classId, start, end);
        }

        throw new StudioException(502, "studio_bad_response", "The studio did not confirm the booking.", outcomeUnknown: true);
    }

    private static StudioBookingResponse ClassResult(long id, int classId, DateTimeOffset s, DateTimeOffset e) =>
        new(id, "class", classId, StudioGateway.Iso(s), StudioGateway.Iso(e), "booked");

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateOnly date, CancellationToken ct)
    {
        var visits = await ClientVisitsAsync(clientId, date.AddDays(-1), date.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
    }

    // ---------------------------------------------------------------- 3. book an appointment

    public async Task<StudioBookingResponse> BookAppointmentAsync(string? username, AppointmentBookingRequest request,
        CancellationToken ct)
    {
        if (request.SessionTypeId <= 0 || request.LocationId <= 0)
        {
            throw new StudioException(400, "invalid_request", "sessionTypeId and locationId are required.");
        }

        var user = await FindUserAsync(username, admin: false);
        var zone = await _gw.GetSiteZoneAsync(ct);
        var type = await GetSessionTypeAsync(request.SessionTypeId, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var start = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        if (start <= _gw.UtcNow)
        {
            throw new StudioException(409, "time_in_past", "That time has already passed.");
        }

        var day = DateOnly.FromDateTime(start.DateTime);
        var items = await _gw.PageAll<Availability>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetBookableItems(
                new Req.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new[] { request.SessionTypeId },
                    RequestLocationIds = new[] { request.LocationId },
                    RequestStartDate = DateWire(day),
                    RequestEndDate = DateWire(day),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse);
        });

        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null
            && (request.StaffId is null || a.Staff.Id == request.StaffId)
            && ToSite(a.StartDateTime.Value, zone) <= start
            && start <= ToSite(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone));
        if (match?.Staff?.Id is not { } staffId)
        {
            throw new StudioException(409, "no_trainer_available", "No trainer is free at that time.");
        }

        var clientId = await EnsureClientAsync(user, request, mayCreate: true, ct);

        using var guard = await LockAsync($"appt:{clientId}:{request.SessionTypeId}:{start.UtcDateTime:O}", ct);

        var existing = await FindAppointmentAsync(clientId, start, request.SessionTypeId, day, ct);
        if (existing != null)
        {
            return AppointmentResult(existing.Id ?? 0, start, start.AddMinutes(length));
        }

        try
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.AddAppointment(
                new Req.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = staffId,
                        StartDateTime = ToWire(start),
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, cancellationToken: ct), ct);
            if (r.Appointment?.Id is { } id)
            {
                return AppointmentResult(id, start, start.AddMinutes(length));
            }
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status is 409)
        {
            if (await FindAppointmentAsync(clientId, start, request.SessionTypeId, day, ct) is { } settled)
            {
                return AppointmentResult(settled.Id ?? 0, start, start.AddMinutes(length));
            }

            throw;
        }

        if (await FindAppointmentAsync(clientId, start, request.SessionTypeId, day, ct) is { } after)
        {
            return AppointmentResult(after.Id ?? 0, start, start.AddMinutes(length));
        }

        throw new StudioException(502, "studio_bad_response", "The studio did not confirm the booking.", outcomeUnknown: true);
    }

    private static StudioBookingResponse AppointmentResult(long id, DateTimeOffset s, DateTimeOffset e) =>
        new(id, "appointment", null, StudioGateway.Iso(s), StudioGateway.Iso(e), "booked");

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateTimeOffset start, int sessionTypeId,
        DateOnly day, CancellationToken ct)
    {
        var zone = await _gw.GetSiteZoneAsync(ct);
        var list = await ClientAppointmentsAsync(clientId, day, day, null, ct);
        return list.FirstOrDefault(a => !IsCancelled(a) && a.StartDateTime is not null
                                        && (a.SessionTypeId is null || a.SessionTypeId == sessionTypeId)
                                        && ToSite(a.StartDateTime.Value, zone) == start);
    }

    // ---------------------------------------------------------------- 4. cancel

    public async Task<StudioCancelResponse> CancelClassBookingAsync(string? username, long bookingId, CancellationToken ct)
    {
        var user = await FindUserAsync(username, admin: false);
        var clientId = await ExistingClientIdAsync(user, ct);
        var cacheKey = $"cancelled-class:{clientId}:{bookingId}";
        var (_, today) = await SiteNowAsync(ct);

        using var guard = await LockAsync(cacheKey, ct);
        var visits = await ClientVisitsAsync(clientId, today.AddDays(-1), today.AddDays(ClassHorizonDays), ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null);
        if (visit == null)
        {
            if (_cache.TryGetValue(cacheKey, out _))
            {
                return new StudioCancelResponse(bookingId, "cancelled");
            }

            throw new StudioException(404, "booking_not_found", "No such booking.");
        }

        if (visit.LateCancelled == true)
        {
            return new StudioCancelResponse(bookingId, "cancelled");
        }

        var classId = visit.ClassId!.Value;
        try
        {
            await _gw.CallAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(
                new Req.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = classId, ClientId = clientId, VisitId = (int)bookingId, SendEmail = false,
                    },
                }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var again = await ClientVisitsAsync(clientId, today.AddDays(-1), today.AddDays(ClassHorizonDays), ct);
            if (again.Any(v => v.Id == bookingId && v.LateCancelled != true))
            {
                throw;
            }
        }

        _cache.Set(cacheKey, true, TimeSpan.FromDays(7));
        return new StudioCancelResponse(bookingId, "cancelled");
    }

    public async Task<StudioCancelResponse> CancelAppointmentBookingAsync(string? username, long bookingId, CancellationToken ct)
    {
        if (bookingId > int.MaxValue || bookingId <= 0)
        {
            throw new StudioException(404, "booking_not_found", "No such booking.");
        }

        var user = await FindUserAsync(username, admin: false);
        var clientId = await ExistingClientIdAsync(user, ct);
        var (_, today) = await SiteNowAsync(ct);

        using var guard = await LockAsync($"cancel-appt:{clientId}:{bookingId}", ct);
        var list = await ClientAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(ClassHorizonDays),
            new[] { (int)bookingId }, ct);
        var appt = list.FirstOrDefault(a => a.Id == bookingId && string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
        if (appt == null)
        {
            throw new StudioException(404, "booking_not_found", "No such booking.");
        }

        if (IsCancelled(appt))
        {
            return new StudioCancelResponse(bookingId, "cancelled");
        }

        try
        {
            await _gw.CallAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(
                new Req.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var again = await ClientAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(ClassHorizonDays),
                new[] { (int)bookingId }, ct);
            if (!again.Any(a => a.Id == bookingId && IsCancelled(a)))
            {
                throw;
            }
        }

        return new StudioCancelResponse(bookingId, "cancelled");
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<StudioTrainersResponse> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gw.PageAll<Staff>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.StaffApi.GetStaff(
                new Req.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse);
        });

        return new StudioTrainersResponse(staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName,
            s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
            s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active)).ToList());
    }
}
