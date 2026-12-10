using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio features on top of Mindbody. Every provider call goes through <see cref="MindbodyGateway"/>.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    public const int MaxDays = 31;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _mb;
    private readonly Converge _converge;
    private readonly ILogger<StudioService> _logger;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _memory;

    private (DateTimeOffset At, IReadOnlyList<Location> Value)? _locations;
    private (DateTimeOffset At, IReadOnlyList<string> Value)? _referrals;
    private (DateTimeOffset At, IReadOnlyList<string> Value)? _required;

    public StudioService(MindbodyGateway mb, Converge converge, ILogger<StudioService> logger,
        Microsoft.Extensions.Caching.Memory.IMemoryCache memory)
    {
        _memory = memory;
        _mb = mb;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- identity

    /// <summary>The studio client key for an eShop user: one client per user, never a caller-supplied id.</summary>
    public static string ClientKey(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "esw" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    private async Task<string?> FindClientAsync(string key, CancellationToken ct)
    {
        var response = await _mb.Call(false, ct, (token, ro, c) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClientIDs = [key],
            RequestIncludeInactive = true,
        }, ro, c));

        return response.Clients?.FirstOrDefault(x => string.Equals(x.Id, key, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>Finds the studio client of this user; creates it (once) from the first-booking details when absent.</summary>
    private async Task<string> ResolveClientAsync(string userName, NewClientDetails? details, CancellationToken ct)
    {
        var key = ClientKey(userName);
        if (await FindClientAsync(key, ct) is { } existing) return existing;

        if (details is null)
        {
            throw StudioException.NotFound("This shopper has no studio client yet.");
        }

        // Validate everything the studio asks of a new client BEFORE any write.
        var missing = details.Missing();
        var required = await RequiredClientFieldsAsync(ct);
        foreach (var field in required)
        {
            if (details.IsMissing(field) && !missing.Contains(field, StringComparer.OrdinalIgnoreCase)) missing.Add(field);
        }

        if (missing.Count > 0)
        {
            throw StudioException.BadRequest("A first booking needs these details: " + string.Join(", ", missing) + ".");
        }

        var locations = await LocationsAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == details.HomeLocationId);
        if (home is null)
        {
            throw StudioException.BadRequest($"homeLocationId {details.HomeLocationId} is not one of the studio's locations.");
        }

        var referrals = await ReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, details.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");
        }

        return await _converge.Once<string>("client:" + key,
            c => FindClientAsync(key, c),
            async c =>
            {
                var response = await _mb.Call(true, c, (token, ro, cc) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = details.FirstName!.Trim(),
                        LastName = details.LastName!.Trim(),
                        NewId = key,
                        Email = userName.Contains('@') ? userName.Trim() : null,
                        AddressLine1 = details.AddressLine1!.Trim(),
                        City = details.City!.Trim(),
                        State = details.State!.Trim(),
                        PostalCode = details.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(details.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = details.MobilePhone!.Trim(),
                        ReferredBy = referral,
                        HomeLocation = new Location { Id = home.Id },
                    },
                }, ro, cc));

                if (!string.Equals(response.Status, "Success", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("AddClient answered status {Status}", response.Status);
                }

                return response.Client?.Id ?? key;
            }, ct);
    }

    private async Task<IReadOnlyList<Location>> LocationsAsync(CancellationToken ct)
    {
        if (_locations is { } c && _mb.Now - c.At < CacheTtl) return c.Value;
        var all = new List<Location>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ro, cc));
            all.AddRange(r.Locations ?? []);
            if ((r.Locations?.Count ?? 0) < PageSize) break;
        }

        _locations = (_mb.Now, all);
        return all;
    }

    private async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
    {
        if (_referrals is { } c && _mb.Now - c.At < CacheTtl) return c.Value;
        var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
        }, ro, cc));
        IReadOnlyList<string> list = r.ReferralTypes ?? [];
        _referrals = (_mb.Now, list);
        return list;
    }

    private async Task<IReadOnlyList<string>> RequiredClientFieldsAsync(CancellationToken ct)
    {
        if (_required is { } c && _mb.Now - c.At < CacheTtl) return c.Value;
        var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
        }, ro, cc));
        IReadOnlyList<string> list = r.RequiredClientFields ?? [];
        _required = (_mb.Now, list);
        return list;
    }

    // ---------------------------------------------------------------- classes

    /// <summary>
    /// One predicate for what a shopper may attend: the list and the booking check both use it. Whether a given shopper
    /// has paid for a place is the studio's to decide when the booking is made, so it is not part of the list.
    /// </summary>
    public static bool ShopperCanAttend(Class c, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (c.Active != true || c.IsCanceled == true) return false;
        if (c.WebCapacity is not > 0) return false;
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return false;
        if (c.WebBooked is { } wb && wb >= c.WebCapacity) return false;
        if (c.StartDateTime is { } start && ToSite(start, zone) <= now) return false;
        return true;
    }

    public async Task<ClassListResponse> ListClassesAsync(string userName, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_mb.Now, zone).DateTime);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start);
        ValidateRange(start, end);

        var now = _mb.Now;
        var rangeStart = LocalMidnight(start, zone);
        var rangeEnd = LocalMidnight(end.AddDays(1), zone);

        var (classes, truncated, nextOffset) = await FetchClassesAsync(zone, rangeStart, rangeEnd, ct);
        var items = classes
            .Where(c => c.StartDateTime is { } s && ToSite(s, zone) >= rangeStart && ToSite(s, zone) < rangeEnd)
            .Where(c => ShopperCanAttend(c, now, zone))
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, zone))
            .ToList();

        return new ClassListResponse { Classes = items, Truncated = truncated, NextOffset = nextOffset };
    }

    private async Task<(List<Class> Classes, bool Truncated, int? NextOffset)> FetchClassesAsync(
        TimeZoneInfo zone, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var all = new List<Class>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, ro, cc));

            var got = r.Classes ?? [];
            all.AddRange(got);
            var total = r.PaginationResponse?.TotalResults;
            offset += got.Count;
            if (got.Count == 0 || got.Count < PageSize && total is null || total is { } t && offset >= t) return (all, false, null);
        }

        return (all, true, offset);
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id ?? 0,
        Name = c.ClassDescription?.Name,
        StartTime = ToSite(c.StartDateTime!.Value, zone),
        EndTime = ToSite(c.EndDateTime ?? c.StartDateTime!.Value, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpacesLeft = c.MaxCapacity is { } m && c.TotalBooked is { } b ? Math.Max(0, m - b) : null,
    };

    // ---------------------------------------------------------------- session times

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var zone = await _mb.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId, ct);
        var times = await StartTimesAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var slots = new List<SlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var local = day.ToDateTime(t);
                if (zone.IsInvalidTime(local)) continue;
                var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
                var startAt = new DateTimeOffset(local, offset);
                slots.Add(new SlotDto { StartTime = startAt, EndTime = startAt.Add(length) });
            }
        }

        return new SlotListResponse { SessionTypeId = sessionTypeId, Slots = slots };
    }

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ro, cc));
            var found = r.SessionTypes?.FirstOrDefault(s => s.Id == id);
            if (found is not null) return found;
            if ((r.SessionTypes?.Count ?? 0) < PageSize) break;
        }

        throw StudioException.NotFound($"Session type {id} is not offered online.");
    }

    /// <summary>The times of day a session of this type can start, whether or not a trainer is free.</summary>
    private async Task<List<TimeOnly>> StartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, ro, cc));

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t)) times.Add(t);
            else _logger.LogWarning("Unrecognised active session time '{Value}'.", s);
        }

        return times.ToList();
    }

    // ---------------------------------------------------------------- bookings

    public async Task<BookingResponse> BookClassAsync(string userName, BookClassRequest request, CancellationToken ct)
    {
        var clientId = await ResolveClientAsync(userName, request, ct);
        return await BookClassCoreAsync(clientId, request.ClassId, admin: false, ct);
    }

    public async Task<BookingResponse> BookClassForShopperAsync(string shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        var clientId = await ResolveClientAsync(shopper, null, ct);
        return await BookClassCoreAsync(clientId, classId, admin: true, ct);
    }

    private async Task<BookingResponse> BookClassCoreAsync(string clientId, int classId, bool admin, CancellationToken ct)
    {
        var zone = await _mb.GetZoneAsync(ct);
        var visit = await _converge.Once<Visit>($"class:{clientId}:{classId}",
            c => FindVisitAsync(clientId, v => v.ClassId == classId && IsActive(v), c),
            async c =>
            {
                var cls = await GetClassAsync(classId, clientId, c);
                if (cls is null) throw StudioException.NotFound($"Class {classId} is not in the timetable.");
                if (cls.IsCanceled == true) throw StudioException.Conflict("This class has been cancelled.");
                if (!admin && !ShopperCanAttend(cls, _mb.Now, zone))
                {
                    throw StudioException.Conflict("This class is not available for booking.");
                }

                var r = await _mb.Call(true, c, (token, ro, cc) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Test = false },
                }, ro, cc));

                // The id AddClientToClass answers with is not the id the visit list carries (sandbox: it is one lower).
                // The booking id handed out must be the one a later lookup or cancel will match, so read the provider's record.
                if (await FindVisitAsync(clientId, x => x.ClassId == classId && IsActive(x), c) is { } recorded) return recorded;

                var v = r.Visit;
                return new Visit
                {
                    Id = v?.Id,
                    ClassId = v?.ClassId ?? classId,
                    ClientId = clientId,
                    StartDateTime = v?.StartDateTime ?? cls.StartDateTime,
                    EndDateTime = v?.EndDateTime ?? cls.EndDateTime,
                };
            }, ct);

        return new BookingResponse
        {
            BookingId = visit.Id?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ClassId = classId,
            StartTime = visit.StartDateTime is { } s ? ToSite(s, zone) : null,
            EndTime = visit.EndDateTime is { } e ? ToSite(e, zone) : null,
        };
    }

    private static bool IsActive(Visit v) => v.Action != MindbodyPublicApi.Models.Enums.Action1.Removed && v.LateCancelled != true;

    private async Task<Class?> GetClassAsync(int classId, string clientId, CancellationToken ct)
    {
        var from = _mb.Now.AddDays(-1);
        var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestClientId = clientId,
            RequestStartDateTime = from,
            RequestEndDateTime = from.AddDays(90),
            RequestSchedulingWindow = true,
        }, ro, cc));
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<Visit?> FindVisitAsync(string clientId, Func<Visit, bool> match, CancellationToken ct)
    {
        var from = _mb.Now.AddDays(-1);
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = from,
                RequestEndDate = from.AddDays(366),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ro, cc));
            var visits = r.Visits ?? [];
            var found = visits.FirstOrDefault(v => string.Equals(v.ClientId, clientId, StringComparison.OrdinalIgnoreCase) && match(v));
            if (found is not null) return found;
            if (visits.Count < PageSize) return null;
        }

        throw new ProviderException(503, "The booking lookup was incomplete; please retry.");
    }

    public async Task<BookingResponse> BookAppointmentAsync(string userName, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is not > 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 with UTC offset).");

        var clientId = await ResolveClientAsync(userName, request, ct);
        var zone = await _mb.GetZoneAsync(ct);
        var type = await FindSessionTypeAsync(request.SessionTypeId.Value, ct);
        var start = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone); // the studio reads wall-clock site time
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? 60);

        var appointment = await _converge.Once<Appointment>($"appt:{clientId}:{type.Id}:{start.UtcTicks}",
            c => FindAppointmentAsync(clientId, a => a.SessionTypeId == type.Id && a.StartDateTime is { } at && ToSite(at, zone) == start && !IsCancelled(a), start.AddDays(-1), start.AddDays(2), c),
            async c =>
            {
                // A free trainer decides whether the session can start then (the session times list ignores trainers).
                var slot = await FindBookableAsync(type.Id.Value, start, length, request.StaffId, zone, c);
                if (slot is null)
                {
                    throw StudioException.Conflict("No trainer is free at that time.");
                }

                var r = await _mb.Call(true, c, (token, ro, cc) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location?.Id ?? 0,
                        SessionTypeId = type.Id,
                        StartDateTime = start,
                        StaffId = slot.Staff?.Id,
                    },
                }, ro, cc));

                return r.Appointment ?? throw new ProviderException(502, "The studio system did not confirm the appointment.");
            }, ct);

        return new BookingResponse
        {
            BookingId = appointment.Id?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            SessionTypeId = type.Id,
            StartTime = ToSite(appointment.StartDateTime ?? start, zone),
            EndTime = ToSite(appointment.EndDateTime ?? start.Add(length), zone),
        };
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;

    private async Task<Availability?> FindBookableAsync(int sessionTypeId, DateTimeOffset start, TimeSpan length, long? staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
            RequestStartDate = start,
            RequestEndDate = start.Add(length),
            RequestStaffIds = staffId is { } s ? [s] : null,
            RequestLimit = PageSize,
        }, ro, cc));

        return r.Availabilities?.FirstOrDefault(a =>
            a.StartDateTime is { } s && ToSite(s, zone) <= start &&
            (a.BookableEndDateTime ?? a.EndDateTime) is { } e && ToSite(e, zone) >= start.Add(length) &&
            (staffId is null || a.Staff?.Id == staffId));
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, Func<Appointment, bool> match,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct, IReadOnlyList<int>? ids = null)
    {
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = from,
                RequestEndDate = to,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ro, cc));
            var list = r.Appointments ?? [];
            var found = list.FirstOrDefault(a => string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase) && match(a));
            if (found is not null) return found;
            if (list.Count < PageSize) return null;
        }

        throw new ProviderException(503, "The booking lookup was incomplete; please retry.");
    }

    // ---------------------------------------------------------------- cancel

    // GetClientVisits stops listing a visit once it is cancelled (checked in the sandbox), so after a successful cancel the
    // provider can no longer tell "already cancelled" from "never existed". The shopper's app resends a cancel it got no
    // answer to; to answer that resend with the success it is owed, a cancel this process carried out is remembered for a
    // while (bounded by its expiry, so nothing accumulates over a weeks-long run). Nothing else is ever turned away by it.
    private static readonly TimeSpan CancelledMemory = TimeSpan.FromDays(7);

    private bool WasCancelled(string kind, string clientId, long bookingId) =>
        _memory.TryGetValue($"cancelled:{kind}:{clientId}:{bookingId}", out _);

    private void RememberCancelled(string kind, string clientId, long bookingId) =>
        _memory.Set($"cancelled:{kind}:{clientId}:{bookingId}", true, _mb.Now.Add(CancelledMemory));

    public async Task CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var clientId = await FindClientAsync(ClientKey(userName), ct)
                       ?? throw StudioException.NotFound("Booking not found.");

        await _converge.Once<object>($"cancel-class:{clientId}:{bookingId}",
            async c =>
            {
                if (WasCancelled("class", clientId, bookingId)) return new object();
                var v = await FindVisitAsync(clientId, x => x.Id == bookingId, c)
                        ?? throw StudioException.NotFound("Booking not found.");
                return IsActive(v) ? null : new object();
            },
            async c =>
            {
                var v = await FindVisitAsync(clientId, x => x.Id == bookingId, c);
                if (v is null || !IsActive(v)) return new object();
                if (v.ClassId is not { } classId || bookingId > int.MaxValue)
                {
                    throw StudioException.BadRequest("This booking cannot be cancelled here.");
                }

                try
                {
                    await _mb.Call(true, c, (token, ro, cc) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId, Test = false },
                    }, ro, cc));
                }
                catch (ProviderException)
                {
                    // The answer may be unreadable though the cancel was carried out: the provider's record decides.
                    var still = await FindVisitAsync(clientId, x => x.Id == bookingId, c);
                    if (still is not null && IsActive(still)) throw;
                }

                RememberCancelled("class", clientId, bookingId);
                return new object();
            }, ct);
    }

    public async Task CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var clientId = await FindClientAsync(ClientKey(userName), ct)
                       ?? throw StudioException.NotFound("Booking not found.");
        if (bookingId > int.MaxValue) throw StudioException.NotFound("Booking not found.");
        var from = _mb.Now.AddDays(-1);
        var to = from.AddDays(366);

        Task<Appointment?> Lookup(CancellationToken c) =>
            FindAppointmentAsync(clientId, x => x.Id == bookingId, from, to, c, [(int)bookingId]);

        await _converge.Once<object>($"cancel-appt:{clientId}:{bookingId}",
            async c =>
            {
                if (WasCancelled("appt", clientId, bookingId)) return new object();
                var a = await Lookup(c) ?? throw StudioException.NotFound("Booking not found.");
                return IsCancelled(a) ? new object() : null;
            },
            async c =>
            {
                try
                {
                    await _mb.Call(true, c, (token, ro, cc) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", Test = false },
                    }, ro, cc));
                }
                catch (ProviderException)
                {
                    var still = await Lookup(c);
                    if (still is not null && !IsCancelled(still)) throw;
                }

                RememberCancelled("appt", clientId, bookingId);
                return new object();
            }, ct);
    }

    // ---------------------------------------------------------------- trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _mb.Call(false, ct, (token, ro, cc) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, ro, cc));
            var got = r.StaffMembers ?? [];
            all.AddRange(got);
            offset += got.Count;
            var total = r.PaginationResponse?.TotalResults;
            if (got.Count == 0 || (total is { } t ? offset >= t : got.Count < PageSize))
            {
                return new TrainerListResponse { Trainers = all.Select(ToTrainer).ToList() };
            }
        }

        return new TrainerListResponse { Trainers = all.Select(ToTrainer).ToList(), Truncated = true, NextOffset = offset };
    }

    private static TrainerDto ToTrainer(Staff s) => new()
    {
        Id = s.Id,
        FirstName = s.FirstName,
        LastName = s.LastName,
        DisplayName = s.DisplayName,
        Email = s.Email,
        MobilePhone = s.MobilePhone,
        HomePhone = s.HomePhone,
        WorkPhone = s.WorkPhone,
        Address = s.Address,
        City = s.City,
        State = s.State,
        PostalCode = s.PostalCode,
        Country = s.Country,
        Bio = s.Bio,
        ImageUrl = s.ImageUrl,
        Active = s.Active,
        ClassTeacher = s.ClassTeacher,
        AppointmentInstructor = s.AppointmentInstructor,
    };

    // ---------------------------------------------------------------- time helpers

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxDays) throw StudioException.BadRequest($"The range may cover at most {MaxDays} days.");
    }

    private static DateTimeOffset LocalMidnight(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>
    /// A date-time read from Mindbody, as an instant with the site's UTC offset at that instant.
    /// Mindbody sends class, visit and appointment times as site-local wall-clock text with no offset; the JSON reader
    /// gives such a value this host's offset, which is wrong. A value whose offset is the host's own for that wall
    /// time is therefore taken as site wall-clock time; one carrying any other offset is a real instant and is converted.
    /// </summary>
    public static DateTimeOffset ToSite(DateTimeOffset value, TimeZoneInfo zone)
    {
        var wall = value.DateTime;
        if (value.Offset == TimeZoneInfo.Local.GetUtcOffset(wall))
        {
            if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
            var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
            return new DateTimeOffset(wall, offset);
        }

        return TimeZoneInfo.ConvertTime(value, zone);
    }
}
