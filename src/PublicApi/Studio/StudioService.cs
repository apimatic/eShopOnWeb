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
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using static Microsoft.eShopWeb.PublicApi.Studio.MindbodyGateway;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio bookings: classes, session times, bookings, cancellations and staff views, all through Mindbody.</summary>
public sealed class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxSlotRows = 5000;
    private static readonly TimeSpan RefCacheTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _gateway;
    private readonly StudioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioClaimStore claims, UserManager<ApplicationUser> users,
        IMemoryCache cache, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    // =====================================================================================
    // 1. Classes
    // =====================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        using var call = _gateway.Begin(ct);
        var tz = await GetTimeZoneAsync(call);
        var today = TodayIn(tz);
        var start = from ?? (to.HasValue && to.Value < today ? to.Value : today);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");

        var (raw, partial) = await PageAsync<Class>(async offset =>
        {
            var r = await call.ReadAsync(c => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestStartDateTime = SiteMidnight(start, tz),
                RequestEndDateTime = SiteMidnight(end.AddDays(1), tz),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct));
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        var now = DateTimeOffset.UtcNow;
        var classes = new List<StudioClassDto>();
        DateOnly? lastSeen = null;
        foreach (var c in raw)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            var s = AsSite(c.StartDateTime.Value, tz);
            var e = AsSite(c.EndDateTime.Value, tz);
            var day = DateOnly.FromDateTime(s.DateTime);
            if (lastSeen is null || day > lastSeen) lastSeen = day;
            if (day < start || day > end) continue;
            if (ClassRefusal(c, s, now, tz, shopper: true) != null) continue;
            classes.Add(ToDto(c, s, e));
        }

        classes = classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return new StudioClassListResponse(start, end, classes, partial, partial ? lastSeen ?? start : null);
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end)
    {
        int? spots = null;
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked) spots = Math.Max(0, max - booked);
        if (c.WebCapacity is { } web && c.WebBooked is { } webBooked)
        {
            var webSpots = Math.Max(0, web - webBooked);
            spots = spots is null ? webSpots : Math.Min(spots.Value, webSpots);
        }

        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end, c.Location?.Id, c.Location?.Name,
            c.Staff?.Id, c.Staff?.Name, spots);
    }

    /// <summary>Why a shopper (or an operator) cannot be placed in the class, or null when they can.</summary>
    private static string? ClassRefusal(Class c, DateTimeOffset startSite, DateTimeOffset now, TimeZoneInfo tz, bool shopper)
    {
        if (c.IsCanceled == true) return "This class has been cancelled.";
        if (startSite <= now) return "This class has already started.";
        if (!shopper) return null;

        if (c.Active != true) return "This class is not open to shoppers.";
        if (c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max) return "This class is full.";
        if (c.WebCapacity is { } web && (web <= 0 || (c.WebBooked ?? 0) >= web)) return "This class is full.";
        var window = c.BookingWindow;
        if (window?.StartDateTime is { } ws && AsSite(ws, tz) > now) return "Booking for this class has not opened yet.";
        if (window?.EndDateTime is { } we && AsSite(we, tz) < now) return "Booking for this class has closed.";
        return null;
    }

    // =====================================================================================
    // 2. Session times
    // =====================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");

        using var call = _gateway.Begin(ct);
        var tz = await GetTimeZoneAsync(call);
        var sessionType = await GetAppointmentSessionTypeAsync(call, sessionTypeId);
        var times = await GetSessionStartTimesAsync(call, sessionTypeId);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);

        var slots = new List<StudioSlotDto>();
        var now = DateTimeOffset.UtcNow;
        var partial = false;
        DateOnly? next = null;
        if (times.Count > 0)
        {
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var rows = new List<StudioSlotDto>();
                foreach (var t in times)
                {
                    var local = day.ToDateTime(t);
                    if (tz.IsInvalidTime(local)) continue;
                    var s = AsSite(new DateTimeOffset(local, TimeSpan.Zero), tz);
                    if (s <= now) continue;
                    rows.Add(new StudioSlotDto(s, s + length));
                }

                if (slots.Count > 0 && slots.Count + rows.Count > MaxSlotRows)
                {
                    partial = true;
                    next = day;
                    break;
                }

                slots.AddRange(rows);
                if (day == DateOnly.MaxValue) break;
            }
        }

        return new StudioSlotListResponse(sessionTypeId, from, to, slots, partial, next);
    }

    private async Task<List<TimeOnly>> GetSessionStartTimesAsync(MindbodyCall call, int sessionTypeId)
    {
        var response = await call.ReadAsync(c => c.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLimit = 1000,
            }, c.Options, c.Ct));

        // The per-session-type list is not paginated; the merged list is.
        var strings = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)
            ?.ActiveSessionTimes ?? response.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
        }

        return times.ToList();
    }

    private async Task<SessionType> GetAppointmentSessionTypeAsync(MindbodyCall call, int sessionTypeId)
    {
        var types = await _cache.GetOrCreateAsync("studio:sessiontypes", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = RefCacheTime;
            var (items, partial) = await PageAsync<SessionType>(async offset =>
            {
                var r = await call.ReadAsync(c => c.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, c.Options, c.Ct));
                return (r.SessionTypes, r.PaginationResponse?.TotalResults);
            }, 20);
            if (partial) throw new StudioException(503, "The studio's session types could not be read in full.");
            return items;
        }) ?? [];

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw new StudioException(404, $"Session type {sessionTypeId} is not offered.");
        if (type.Type != null && !type.Type.Is("Appointment"))
        {
            throw new StudioException(422, $"Session type {sessionTypeId} is not a one-to-one session.");
        }

        return type;
    }

    // =====================================================================================
    // 5. Trainers (operators)
    // =====================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        using var call = _gateway.Begin(ct);
        var (staff, partial) = await PageAsync<Staff>(async offset =>
        {
            var r = await call.ReadAsync(c => c.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct));
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, MaxPages);

        var trainers = staff.Where(s => s.Id.HasValue).Select(s => new StudioTrainerDto(s.Id!.Value, s.FirstName,
            s.LastName, s.Name, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address,
            s.City, s.State, s.PostalCode, s.Country, s.Active ?? true, s.ClassTeacher ?? false,
            s.AppointmentInstructor ?? false, s.Bio, s.ImageUrl)).ToList();
        return new StudioTrainerListResponse(trainers, partial, partial ? staff.Count : null);
    }

    // =====================================================================================
    // 3. Book
    // =====================================================================================

    public async Task<StudioBookingDto> BookClassAsync(string userName, ClassBookingRequest request, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        return await BookClassForAsync(user, request.ClassId, request, shopper: true, ct);
    }

    public async Task<StudioBookingDto> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ShopperUserName))
        {
            throw new StudioException(400, "shopperUserName is required.");
        }

        var user = await _users.FindByNameAsync(request.ShopperUserName)
            ?? await _users.FindByEmailAsync(request.ShopperUserName)
            ?? throw new StudioException(404, "No such shopper.");
        return await BookClassForAsync(user, request.ClassId, request, shopper: false, ct);
    }

    private async Task<StudioBookingDto> BookClassForAsync(ApplicationUser user, int classId, StudioClientDetails details,
        bool shopper, CancellationToken ct)
    {
        if (classId <= 0) throw new StudioException(400, "classId is required.");

        using var call = _gateway.Begin(ct);
        var clientId = await EnsureClientAsync(call, user, details, ct);
        var key = $"class:{clientId}:{classId}";

        return await RunClaimedAsync(key, clientId, ct,
            async () =>
            {
                var tz = await GetTimeZoneAsync(call);
                var cls = await FindClassAsync(call, tz, classId)
                    ?? throw new StudioException(404, "No upcoming class with this id.");
                var start = AsSite(cls.StartDateTime!.Value, tz);
                var end = AsSite(cls.EndDateTime ?? cls.StartDateTime.Value, tz);
                var refusal = ClassRefusal(cls, start, DateTimeOffset.UtcNow, tz, shopper);
                if (refusal != null) throw new StudioException(422, refusal);

                var response = await call.WriteAsync(c => c.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, c.Options, c.Ct));

                if (response.Visit?.WaitlistEntryId is not null)
                {
                    throw new StudioException(422, "This class is full.");
                }

                var visitId = response.Visit?.Id
                    ?? throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);
                return new StudioBookingDto(visitId, "class", start, end, classId, null, cls.Staff?.Id);
            },
            async fresh => await FindClassBookingAsync(fresh, clientId, classId));
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (request.StartTime is null) throw new StudioException(400, "startTime is required (ISO-8601 with UTC offset).");
        var startUtc = request.StartTime.Value.ToUniversalTime();

        var user = await RequireUserAsync(userName);
        using var call = _gateway.Begin(ct);
        var clientId = await EnsureClientAsync(call, user, request, ct);
        // Keyed by who, what and when - not by trainer - so a repeat cannot book a second trainer.
        var key = $"appt:{clientId}:{request.SessionTypeId}:{startUtc.UtcTicks}";

        return await RunClaimedAsync(key, clientId, ct,
            async () =>
            {
                var tz = await GetTimeZoneAsync(call);
                var sessionType = await GetAppointmentSessionTypeAsync(call, request.SessionTypeId);
                var start = TimeZoneInfo.ConvertTime(startUtc, tz);
                if (start <= DateTimeOffset.UtcNow) throw new StudioException(422, "That session time has already passed.");

                var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);
                var grid = await GetSessionStartTimesAsync(call, request.SessionTypeId);
                if (!grid.Contains(TimeOnly.FromDateTime(start.DateTime)))
                {
                    throw new StudioException(422, "That is not a time a session of this type can start.");
                }

                var day = DateOnly.FromDateTime(start.DateTime);
                var (items, _) = await PageAsync<Availability>(async offset =>
                {
                    var r = await call.ReadAsync(c => c.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                    {
                        SiteId = c.SiteId,
                        Authorization = c.Authorization,
                        RequestSessionTypeIds = [request.SessionTypeId],
                        RequestStartDate = SiteMidnight(day, tz),
                        RequestEndDate = SiteMidnight(day, tz),
                        RequestStaffIds = request.StaffId is { } sid ? [sid] : null,
                        RequestLocationIds = request.LocationId is { } lid ? [lid] : null,
                        RequestLimit = PageSize,
                        RequestOffset = offset,
                    }, c.Options, c.Ct));
                    return (r.Availabilities, r.PaginationResponse?.TotalResults);
                }, 5);

                var slot = items.Where(a => a.Staff?.Id != null && a.Location?.Id != null && a.StartDateTime != null)
                    .OrderBy(a => a.Staff!.Id)
                    .FirstOrDefault(a =>
                    {
                        var s = AsSite(a.StartDateTime!.Value, tz);
                        var lastStart = a.BookableEndDateTime is { } b
                            ? AsSite(b, tz)
                            : AsSite(a.EndDateTime ?? a.StartDateTime.Value, tz) - length;
                        return s <= start && start <= lastStart;
                    })
                    ?? throw new StudioException(422, "No trainer is free at that time.");

                var response = await call.WriteAsync(c => c.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = slot.Staff!.Id,
                        StartDateTime = start,
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, c.Options, c.Ct));

                var id = response.Appointment?.Id
                    ?? throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);
                return new StudioBookingDto(id, "appointment", start, start + length, null, request.SessionTypeId, slot.Staff!.Id);
            },
            async fresh => await FindAppointmentBookingAsync(fresh, clientId, request.SessionTypeId, startUtc));
    }

    // =====================================================================================
    // 4. Cancel
    // =====================================================================================

    public async Task CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var clientId = await RequireLinkedClientAsync(user);
        using var call = _gateway.Begin(ct);

        await RunClaimedAsync($"cancel-class:{clientId}:{bookingId}", clientId, ct,
            async () =>
            {
                var tz = await GetTimeZoneAsync(call);
                var visit = (await GetVisitsAsync(call, tz, clientId)).FirstOrDefault(v => v.Id == bookingId && v.ClassId != null)
                    ?? throw new StudioException(404, "No such booking.");
                if (visit.LateCancelled == true) throw new StudioException(404, "No such booking.");

                await call.WriteAsync(c => c.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = checked((int)bookingId),
                        SendEmail = false,
                    },
                }, c.Options, c.Ct));

                // The place is free again: the same class can be booked again later.
                await _claims.ReleaseOperationAsync($"class:{clientId}:{visit.ClassId}");
                return new Cancelled(true);
            },
            async fresh =>
            {
                var tz = await GetTimeZoneAsync(fresh);
                var visits = await GetVisitsAsync(fresh, tz, clientId);
                var visit = visits.FirstOrDefault(v => v.Id == bookingId);
                return visit == null || visit.LateCancelled == true ? new Cancelled(true) : null;
            });
    }

    public async Task CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var clientId = await RequireLinkedClientAsync(user);
        using var call = _gateway.Begin(ct);

        await RunClaimedAsync($"cancel-appt:{clientId}:{bookingId}", clientId, ct,
            async () =>
            {
                var tz = await GetTimeZoneAsync(call);
                var appointment = (await GetAppointmentsAsync(call, tz, clientId)).FirstOrDefault(a => a.Id == bookingId)
                    ?? throw new StudioException(404, "No such booking.");
                if (IsCancelled(appointment)) throw new StudioException(404, "No such booking.");

                await call.WriteAsync(c => c.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, c.Options, c.Ct));

                await _claims.ReleaseOperationAsync(
                    $"appt:{clientId}:{appointment.SessionTypeId}:{AsSite(appointment.StartDateTime!.Value, tz).UtcTicks}");
                return new Cancelled(true);
            },
            async fresh =>
            {
                var tz = await GetTimeZoneAsync(fresh);
                var found = (await GetAppointmentsAsync(fresh, tz, clientId)).FirstOrDefault(a => a.Id == bookingId);
                return found == null || IsCancelled(found) ? new Cancelled(true) : null;
            });
    }

    private sealed record Cancelled(bool Done);

    private static bool IsCancelled(Appointment a) => a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"));

    // =====================================================================================
    // Reads used to settle unknown outcomes and to check ownership
    // =====================================================================================

    private async Task<StudioBookingDto?> FindClassBookingAsync(MindbodyCall call, string clientId, int classId)
    {
        var tz = await GetTimeZoneAsync(call);
        var visit = (await GetVisitsAsync(call, tz, clientId))
            .FirstOrDefault(v => v.ClassId == classId && v.Id != null && v.LateCancelled != true);
        if (visit == null) return null;
        var start = visit.StartDateTime is { } s ? AsSite(s, tz) : default;
        var end = visit.EndDateTime is { } e ? AsSite(e, tz) : start;
        return new StudioBookingDto(visit.Id!.Value, "class", start, end, classId, null, visit.StaffId);
    }

    private async Task<StudioBookingDto?> FindAppointmentBookingAsync(MindbodyCall call, string clientId, int sessionTypeId, DateTimeOffset startUtc)
    {
        var tz = await GetTimeZoneAsync(call);
        var appt = (await GetAppointmentsAsync(call, tz, clientId)).FirstOrDefault(a =>
            a.Id != null && a.SessionTypeId == sessionTypeId && a.StartDateTime != null && !IsCancelled(a)
            && AsSite(a.StartDateTime.Value, tz).UtcTicks == startUtc.UtcTicks);
        if (appt == null) return null;
        var start = AsSite(appt.StartDateTime!.Value, tz);
        var end = appt.EndDateTime is { } e ? AsSite(e, tz) : start;
        return new StudioBookingDto(appt.Id!.Value, "appointment", start, end, null, sessionTypeId, appt.StaffId);
    }

    private async Task<List<Visit>> GetVisitsAsync(MindbodyCall call, TimeZoneInfo tz, string clientId)
    {
        var today = TodayIn(tz);
        var (visits, partial) = await PageAsync<Visit>(async offset =>
        {
            var r = await call.ReadAsync(c => c.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestClientId = clientId,
                RequestStartDate = SiteMidnight(today.AddDays(-1), tz),
                RequestEndDate = SiteMidnight(today.AddDays(731), tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct));
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, 20);
        if (partial) throw new StudioException(503, "The studio's bookings could not be read in full; try again.");
        return visits;
    }

    private async Task<List<Appointment>> GetAppointmentsAsync(MindbodyCall call, TimeZoneInfo tz, string clientId)
    {
        var today = TodayIn(tz);
        var (items, partial) = await PageAsync<Appointment>(async offset =>
        {
            var r = await call.ReadAsync(c => c.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestClientId = clientId,
                RequestStartDate = SiteMidnight(today.AddDays(-1), tz),
                RequestEndDate = SiteMidnight(today.AddDays(731), tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct));
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, 20);
        if (partial) throw new StudioException(503, "The studio's bookings could not be read in full; try again.");
        return items;
    }

    private async Task<Class?> FindClassAsync(MindbodyCall call, TimeZoneInfo tz, int classId)
    {
        var today = TodayIn(tz);
        var response = await call.ReadAsync(c => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteMidnight(today, tz),
            RequestEndDateTime = SiteMidnight(today.AddDays(731), tz),
            RequestHideCanceledClasses = false,
            RequestSchedulingWindow = false,
            RequestLimit = 10,
        }, c.Options, c.Ct));
        return response.Classes?.FirstOrDefault(c => c.Id == classId && c.StartDateTime != null);
    }

    // =====================================================================================
    // The studio client of a shopper: created once, at the home location they choose
    // =====================================================================================

    private async Task<ApplicationUser> RequireUserAsync(string userName)
    {
        return await _users.FindByNameAsync(userName)
            ?? throw new StudioException(401, "Unknown user.");
    }

    private async Task<string> RequireLinkedClientAsync(ApplicationUser user)
    {
        var link = await _claims.GetLinkAsync(user.Id);
        if (link?.State == StudioClientLink.Linked && link.ClientId != null) return link.ClientId;
        throw new StudioException(404, "No such booking.");
    }

    private static string NewClientReference(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop:" + userId));
        return "ES" + Convert.ToHexString(hash)[..14];
    }

    private async Task<string> EnsureClientAsync(MindbodyCall call, ApplicationUser user, StudioClientDetails? details, CancellationToken ct)
    {
        var newId = NewClientReference(user.Id);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await _claims.GetLinkAsync(user.Id);
            if (link == null)
            {
                var missing = MissingDetails(details);
                if (missing.Count > 0)
                {
                    throw new StudioException(422,
                        "A first booking needs the client details the studio asks of every new client; missing: " + string.Join(", ", missing) + ".");
                }

                if (!await _claims.TryClaimLinkAsync(user.Id, newId)) continue;
                try
                {
                    var clientId = await CreateClientAsync(call, user, details!, newId);
                    await _claims.CompleteLinkAsync(user.Id, clientId);
                    return clientId;
                }
                catch (StudioException ex) when (!ex.OutcomeUnknown)
                {
                    await _claims.ReleaseLinkAsync(user.Id);
                    throw;
                }
                catch (Exception ex) when (ex is StudioException or OperationCanceledException)
                {
                    // The studio may have created the client. Settle it now, with a deadline of its own.
                    using var fresh = _gateway.Begin(CancellationToken.None);
                    var found = await TryFindClientAsync(fresh, user, newId);
                    if (found != null)
                    {
                        await _claims.CompleteLinkAsync(user.Id, found);
                        return found;
                    }

                    throw ex is StudioException ? ex : new StudioException(503, "The studio did not confirm the request in time; try again.", true, ex);
                }
            }

            if (link.State == StudioClientLink.Linked && link.ClientId != null) return link.ClientId;

            // Someone else is creating it (or an earlier attempt was cut short).
            var until = DateTime.UtcNow + PendingWait;
            while (link != null && link.State != StudioClientLink.Linked && DateTime.UtcNow < until)
            {
                await Task.Delay(250, ct);
                link = await _claims.GetLinkAsync(user.Id);
            }

            if (link == null) continue;
            if (link.State == StudioClientLink.Linked && link.ClientId != null) return link.ClientId;

            var existing = await TryFindClientAsync(call, user, newId);
            if (existing != null)
            {
                await _claims.CompleteLinkAsync(user.Id, existing);
                return existing;
            }

            if (DateTime.UtcNow - link.ClaimedAtUtc > StaleClaim)
            {
                await _claims.ReleaseLinkAsync(user.Id);
                continue;
            }

            throw new StudioException(409, "Your studio profile is being created; try again shortly.");
        }

        throw new StudioException(409, "Your studio profile is being created; try again shortly.");
    }

    private static List<string> MissingDetails(StudioClientDetails? d)
    {
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.ReferredBy)) missing.Add("referredBy");
        return missing;
    }

    private async Task<string> CreateClientAsync(MindbodyCall call, ApplicationUser user, StudioClientDetails d, string newId)
    {
        var email = user.Email ?? user.UserName ?? throw new StudioException(422, "Your account has no email address.");

        var locations = await GetLocationsAsync(call);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId)
            ?? throw new StudioException(400, $"Location {d.HomeLocationId} is not one of the studio's locations.");

        var referral = (await GetReferralTypesAsync(call))
            .FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "referredBy is not one of the ways the studio recognises: " + string.Join(", ", await GetReferralTypesAsync(call)) + ".");

        var required = await call.ReadAsync(c => c.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
        }, c.Options, c.Ct));
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !collected.Contains(f)).ToList();
        if (unmet.Count > 0)
        {
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ".");
        }

        var indexes = await call.ReadAsync(c => c.Client.ClientApi.GetClientIndexes(new GetClientIndexesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestRequiredOnly = true,
        }, c.Options, c.Ct));
        if (indexes.ClientIndexes?.Any(i => i.RequiredBusinessMode == true) == true)
        {
            throw new StudioException(422, "The studio requires client indexes this app does not collect.");
        }

        var first = Clean(d.FirstName) ?? Capitalise(email.Split('@')[0]);
        var last = Clean(d.LastName) ?? "Shopper";

        // The same person may already be known to the studio: use that client rather than a second one.
        var duplicate = await call.ReadAsync(c => c.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, c.Options, c.Ct));
        var known = duplicate.ClientDuplicates?.FirstOrDefault(x => !string.IsNullOrEmpty(x.Id));
        if (known != null) return known.Id!;

        var response = await call.WriteAsync(c => c.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            Body = new AddClientRequest
            {
                FirstName = first,
                LastName = last,
                Email = email,
                AddressLine1 = d.AddressLine1!.Trim(),
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.PostalCode!.Trim(),
                BirthDate = new DateTimeOffset(d.BirthDate!.Value.Date, TimeSpan.Zero),
                MobilePhone = d.MobilePhone!.Trim(),
                ReferredBy = referral,
                HomeLocation = new Location { Id = location.Id },
                NewId = newId,
                SendAccountEmails = false,
                SendScheduleEmails = false,
                SendPromotionalEmails = false,
            },
        }, c.Options, c.Ct));

        return response.Client?.Id
            ?? throw new StudioException(502, "The studio did not confirm the new client.", outcomeUnknown: true);
    }

    private async Task<string?> TryFindClientAsync(MindbodyCall call, ApplicationUser user, string newId)
    {
        var byRef = await call.ReadAsync(c => c.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestClientIDs = [newId],
            RequestIncludeInactive = true,
        }, c.Options, c.Ct));
        var found = byRef.Clients?.FirstOrDefault(x => !string.IsNullOrEmpty(x.Id));
        if (found != null) return found.Id;

        var email = user.Email ?? user.UserName;
        if (email == null) return null;
        var duplicates = await call.ReadAsync(c => c.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestFirstName = Capitalise(email.Split('@')[0]),
            RequestLastName = "Shopper",
            RequestEmail = email,
        }, c.Options, c.Ct));
        return duplicates.ClientDuplicates?.FirstOrDefault(x => !string.IsNullOrEmpty(x.Id))?.Id;
    }

    private async Task<List<Location>> GetLocationsAsync(MindbodyCall call)
    {
        return await _cache.GetOrCreateAsync("studio:locations", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = RefCacheTime;
            var (items, partial) = await PageAsync<Location>(async offset =>
            {
                var r = await call.ReadAsync(c => c.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, c.Options, c.Ct));
                return (r.Locations, r.PaginationResponse?.TotalResults);
            }, 20);
            if (partial) throw new StudioException(503, "The studio's locations could not be read in full.");
            return items;
        }) ?? [];
    }

    private async Task<List<string>> GetReferralTypesAsync(MindbodyCall call)
    {
        return await _cache.GetOrCreateAsync("studio:referraltypes", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = RefCacheTime;
            var r = await call.ReadAsync(c => c.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
            }, c.Options, c.Ct));
            return (r.ReferralTypes ?? []).ToList();
        }) ?? [];
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Capitalise(string s) =>
        s.Length == 0 ? "Shopper" : char.ToUpperInvariant(s[0]) + s[1..];

    // =====================================================================================
    // Claims: claim, then call the studio, then record the result
    // =====================================================================================

    /// <summary>
    /// Runs a studio write at most once per key. A repeat of a finished request gets the same success; a repeat
    /// of one still running waits briefly; a request whose outcome is unknown is settled by re-reading the studio.
    /// </summary>
    private async Task<T> RunClaimedAsync<T>(string key, string clientId, CancellationToken ct, Func<Task<T>> perform,
        Func<MindbodyCall, Task<T?>> reconcile) where T : class
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await _claims.TryClaimOperationAsync(key, clientId))
            {
                return await PerformClaimedAsync(key, perform, reconcile);
            }

            var row = await _claims.GetOperationAsync(key);
            if (row == null) continue;
            if (row.State == StudioOperationClaim.Done) return Read<T>(row);

            var until = DateTime.UtcNow + PendingWait;
            while (row != null && row.State == StudioOperationClaim.Pending && DateTime.UtcNow < until)
            {
                await Task.Delay(250, ct);
                row = await _claims.GetOperationAsync(key);
            }

            if (row == null) continue;
            if (row.State == StudioOperationClaim.Done) return Read<T>(row);

            var stale = DateTime.UtcNow - row.ClaimedAtUtc > StaleClaim;
            if (row.State == StudioOperationClaim.Pending && !stale)
            {
                throw new StudioException(409, "This request is already being processed; try again shortly.");
            }

            // Unknown (or abandoned): ask the studio what happened.
            using var fresh = _gateway.Begin(ct);
            var found = await reconcile(fresh);
            if (found != null)
            {
                await _claims.SetOperationStateAsync(key, StudioOperationClaim.Done, JsonSerializer.Serialize(found, Json));
                return found;
            }

            await _claims.ReleaseOperationAsync(key);
        }

        throw new StudioException(409, "This request is already being processed; try again shortly.");
    }

    private async Task<T> PerformClaimedAsync<T>(string key, Func<Task<T>> perform, Func<MindbodyCall, Task<T?>> reconcile) where T : class
    {
        try
        {
            var result = await perform();
            await _claims.SetOperationStateAsync(key, StudioOperationClaim.Done, JsonSerializer.Serialize(result, Json));
            return result;
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            // The studio refused (or never saw) the call: release the claim.
            await _claims.ReleaseOperationAsync(key);
            throw;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            // The write may have landed. Record that, then settle it before answering.
            await _claims.SetOperationStateAsync(key, StudioOperationClaim.Unknown);
            try
            {
                using var fresh = _gateway.Begin(CancellationToken.None);
                var found = await reconcile(fresh);
                if (found != null)
                {
                    await _claims.SetOperationStateAsync(key, StudioOperationClaim.Done, JsonSerializer.Serialize(found, Json));
                    return found;
                }
            }
            catch (Exception settleEx)
            {
                _logger.LogWarning(settleEx, "Could not settle an unknown studio outcome for {Key}", key);
            }

            if (ex is StudioException) throw;
            throw new StudioException(503, "The studio did not confirm the request in time; try again.", true, ex);
        }
        catch
        {
            await _claims.SetOperationStateAsync(key, StudioOperationClaim.Unknown);
            throw;
        }
    }

    private static T Read<T>(StudioOperationClaim row) where T : class =>
        JsonSerializer.Deserialize<T>(row.Result ?? "{}", Json)!;

    // =====================================================================================
    // Time and paging helpers
    // =====================================================================================

    private async Task<TimeZoneInfo> GetTimeZoneAsync(MindbodyCall call)
    {
        var id = await _cache.GetOrCreateAsync("studio:timezone", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24);
            var response = await call.ReadAsync(c => c.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = c.Authorization,
                RequestSiteIds = int.TryParse(c.SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? [n] : null,
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // The request record has no site member; the studio reads the site from this header.
                Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", c.SiteId)],
            }, c.Ct));
            return response.Sites?.FirstOrDefault()?.TimeZone
                ?? throw new StudioException(502, "The studio's time zone is unknown.");
        });

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id!);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not supported by this server.", false, ex);
        }
    }

    private static DateOnly TodayIn(TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);

    /// <summary>Midnight starting <paramref name="day"/> in the studio's zone, carrying the zone's offset for that day.</summary>
    private static DateTimeOffset SiteMidnight(DateOnly day, TimeZoneInfo tz) =>
        AsSite(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), tz);

    /// <summary>
    /// Mindbody sends date-times as the studio's local clock time with no offset, and the SDK stamps them with
    /// the host's offset. Keep the clock reading and give it the studio zone's real offset for that moment.
    /// </summary>
    internal static DateTimeOffset AsSite(DateTimeOffset raw, TimeZoneInfo tz)
    {
        var local = DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local)) local = local.AddHours(1);
        var offset = tz.IsAmbiguousTime(local)
            ? tz.GetAmbiguousTimeOffsets(local).Max()
            : tz.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static async Task<(List<T> Items, bool Partial)> PageAsync<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(offset);
            if (items == null || items.Count == 0) return (all, false);
            all.AddRange(items);
            offset += items.Count;
            if (total.HasValue ? offset >= total.Value : items.Count < PageSize) return (all, false);
        }

        return (all, true);
    }
}
