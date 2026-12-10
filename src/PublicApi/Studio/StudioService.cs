using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features: classes, session times, bookings, cancellations, trainers.
/// Every public method owns one request budget; every Mindbody call goes through <see cref="MindbodyGateway"/>.
/// </summary>
public class StudioService
{
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromSeconds(60);
    private const int MAX_SLOT_DAYS = 366 * 5;
    private const int MAX_CLASS_DAYS = 366;

    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteContext _site;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioSiteContext site, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _site = site;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private string SiteId => _gateway.SiteId;

    // ---------------------------------------------------------------- 1. classes

    public async Task<IReadOnlyList<StudioClassItem>> ListClassesAsync(string? from, string? to, string? userName, CancellationToken ct)
    {
        using var budget = _gateway.NewBudget(ct);
        var zone = await _site.GetZoneAsync(budget);
        var today = StudioTime.Today(zone, _gateway.Clock);
        var start = ParseDay(from, "from") ?? today;
        var end = ParseDay(to, "to") ?? start.AddDays(from is null && to is null ? 7 : 7);
        if (to is null && from is not null)
            end = start.AddDays(7);
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MAX_CLASS_DAYS)
            throw StudioException.BadRequest($"The range may cover at most {MAX_CLASS_DAYS} days.");

        string? clientId = null;
        if (!string.IsNullOrEmpty(userName))
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row?.State == StudioClient.STATE_READY)
                clientId = row.MindbodyClientId;
        }

        var classes = await FetchClassesAsync(budget, StudioTime.RequestDate(start), StudioTime.RequestDate(end), null, clientId, hideCanceled: true);
        var now = _gateway.Clock.GetUtcNow();
        var result = new List<(DateTimeOffset Start, StudioClassItem Item)>();
        foreach (var c in classes)
        {
            if (!TryAttendable(c, zone, now, out var s, out var e))
                continue;
            result.Add((s, ToItem(c, s, e, zone)));
        }

        return result.OrderBy(r => r.Start).ThenBy(r => r.Item.ClassId).Select(r => r.Item).ToList();
    }

    private Task<IReadOnlyList<Class>> FetchClassesAsync(MindbodyGateway.Budget budget, DateTimeOffset from, DateTimeOffset to,
        int? classId, string? clientId, bool hideCanceled) =>
        StudioSiteContext.Walk<Class>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestStartDateTime = from,
                RequestEndDateTime = to,
                RequestClassIds = classId is null ? null : [classId.Value],
                RequestClientId = clientId,
                RequestHideCanceledClasses = hideCanceled ? true : null,
                RequestSchedulingWindow = hideCanceled ? true : null,
                RequestLimit = StudioSiteContext.PageSize,
                RequestOffset = offset,
            }, o, ct));
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    /// <summary>A class a shopper can attend: on the timetable, shown to clients, not cancelled, not started, open for booking and not full.</summary>
    private static bool TryAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
            return false;
        start = StudioTime.FromMindbody(c.StartDateTime.Value, zone);
        end = StudioTime.FromMindbody(c.EndDateTime.Value, zone);
        if (c.IsCanceled == true || c.Active != true || c.IsAvailable == false)
            return false;
        if (start <= now)
            return false;
        if (c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity)
            return false;
        if (c.WebCapacity is > 0 && c.WebBooked is not null && c.WebBooked >= c.WebCapacity)
            return false;
        var window = c.BookingWindow;
        if (window?.StartDateTime is not null && StudioTime.FromMindbody(window.StartDateTime.Value, zone) > now)
            return false;
        if (window?.EndDateTime is not null && StudioTime.FromMindbody(window.EndDateTime.Value, zone) < now)
            return false;
        return true;
    }

    private static StudioClassItem ToItem(Class c, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        int? spots = c.WebCapacity is > 0 && c.WebBooked is not null
            ? Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value)
            : c.MaxCapacity is not null && c.TotalBooked is not null ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null;
        return new StudioClassItem(
            c.Id!.Value,
            c.ClassDescription?.Name,
            string.IsNullOrWhiteSpace(c.ClassDescription?.Description) ? null : c.ClassDescription!.Description,
            StudioTime.Format(start, zone),
            StudioTime.Format(end, zone),
            c.Location?.Id,
            c.Location?.Name,
            c.Staff?.Name ?? c.Staff?.DisplayName,
            spots);
    }

    // ---------------------------------------------------------------- 2. session times

    public async Task<IReadOnlyList<StudioSlotItem>> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null)
            throw StudioException.BadRequest("'sessionTypeId' is required.");
        var start = ParseDay(from, "from") ?? throw StudioException.BadRequest("'from' is required (yyyy-MM-dd).");
        var end = ParseDay(to, "to") ?? throw StudioException.BadRequest("'to' is required (yyyy-MM-dd).");
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MAX_SLOT_DAYS)
            throw StudioException.BadRequest($"The range may cover at most {MAX_SLOT_DAYS} days.");

        using var budget = _gateway.NewBudget(ct);
        var zone = await _site.GetZoneAsync(budget);
        var type = await GetAppointmentTypeAsync(budget, sessionTypeId.Value);
        if (type.DefaultTimeLength is null or <= 0)
            throw StudioException.BadRequest("This session type has no fixed length, so its sessions cannot be listed.");

        var response = await _gateway.ReadAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest { SiteId = SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId.Value] }, o, c));
        // The per-session-type list is complete; the top-level list is a paged union and is not used.
        var strings = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t))
                throw StudioException.Unavailable("The studio returned session times that could not be read.");
            times.Add(t);
        }
        times.Sort();

        var now = _gateway.Clock.GetUtcNow();
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength.Value);
        var slots = new List<StudioSlotItem>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in times.Distinct())
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall))
                    continue; // does not exist on a spring-forward day
                var slotStart = StudioTime.FromWallClock(wall, zone);
                if (slotStart <= now)
                    continue;
                slots.Add(new StudioSlotItem(StudioTime.Format(slotStart, zone), StudioTime.Format(slotStart + length, zone)));
            }
        }

        return slots;
    }

    private async Task<SessionType> GetAppointmentTypeAsync(MindbodyGateway.Budget budget, int sessionTypeId)
    {
        var types = await _site.GetSessionTypesAsync(budget);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == MindbodyPublicApi.Models.Enums.Type1.Appointment);
        return type ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
    }

    // ---------------------------------------------------------------- 3. bookings

    public async Task<StudioBookingResult> BookClassAsync(string userName, int classId, StudioClientDetails? details, CancellationToken ct)
    {
        using var budget = _gateway.NewBudget(ct);
        var zone = await _site.GetZoneAsync(budget);
        var cls = await FindClassAsync(budget, zone, classId, forStaff: false);
        if (!TryAttendable(cls, zone, _gateway.Clock.GetUtcNow(), out var start, out var end))
            throw StudioException.Conflict("This class can no longer be booked.");
        var clientId = await GetOrCreateClientAsync(budget, userName, details);
        return await BookClassCoreAsync(budget, zone, userName, clientId, classId, start, end);
    }

    public async Task<StudioBookingResult> BookClassForShopperAsync(string? shopper, int classId, StudioClientDetails? details, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper))
            throw StudioException.BadRequest("'shopper' is required.");
        var user = await _users.FindByNameAsync(shopper);
        if (user?.UserName is null)
            throw StudioException.NotFound($"There is no shopper '{shopper}'.");

        using var budget = _gateway.NewBudget(ct);
        var zone = await _site.GetZoneAsync(budget);
        var cls = await FindClassAsync(budget, zone, classId, forStaff: true);
        var start = StudioTime.FromMindbody(cls.StartDateTime!.Value, zone);
        var end = StudioTime.FromMindbody((cls.EndDateTime ?? cls.StartDateTime).Value, zone);
        if (cls.IsCanceled == true)
            throw StudioException.Conflict("This class is cancelled.");
        var clientId = await GetOrCreateClientAsync(budget, user.UserName, details);
        return await BookClassCoreAsync(budget, zone, user.UserName, clientId, classId, start, end);
    }

    /// <summary>Finds a class in the timetable (a wide window: classes are only ever looked up by id).</summary>
    private async Task<Class> FindClassAsync(MindbodyGateway.Budget budget, TimeZoneInfo zone, int classId, bool forStaff)
    {
        var today = StudioTime.Today(zone, _gateway.Clock);
        var from = forStaff ? today.AddDays(-30) : today;
        var found = await FetchClassesAsync(budget, StudioTime.RequestDate(from), StudioTime.RequestDate(today.AddDays(365)), classId, null, hideCanceled: false);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null)
            throw StudioException.NotFound($"Class {classId} is not on the studio timetable.");
        return cls;
    }

    private async Task<StudioBookingResult> BookClassCoreAsync(MindbodyGateway.Budget budget, TimeZoneInfo zone, string userName,
        string clientId, int classId, DateTimeOffset start, DateTimeOffset end)
    {
        var key = $"class:{userName.ToLowerInvariant()}:{classId}";
        var classDay = DateOnly.FromDateTime(start.DateTime);
        var claim = await ClaimBookingAsync(budget, key, userName, StudioBooking.KIND_CLASS, classId, start, end,
            () => FindVisitAsync(budget, clientId, classId, classDay));
        if (!claim.Owned)
            return ClassResult(claim.Row, zone);

        var row = claim.Row;
        try
        {
            // Never book twice: the studio may already hold this booking (a lost claim row, or made elsewhere).
            var already = await FindVisitAsync(budget, clientId, classId, classDay);
            if (already is not null)
            {
                await MarkBookedAsync(row, already.Value);
                return ClassResult(row, zone);
            }

            AddClientToClassVisit? visit;
            try
            {
                var response = await _gateway.WriteAsync(budget, (auth, o, ct) => _gateway.Client.ClassApi.AddClientToClass(
                    new AddClientToClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = auth,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                    }, o, ct));
                visit = response.Visit;
            }
            catch (OutcomeUnknownException)
            {
                // The write may have landed: look before reporting anything.
                var found = await TryReconcileAsync(() => FindVisitAsync(budget, clientId, classId, classDay));
                if (found is null)
                {
                    await MarkUnknownAsync(row);
                    throw;
                }
                visit = new AddClientToClassVisit { Id = found, ClassId = classId, ClientId = clientId };
            }

            if (visit?.Id is null)
                throw StudioException.Conflict("The class is full; the booking was not made.");
            await MarkBookedAsync(row, visit.Id.Value);
            _logger.LogInformation("Class booking {BookingId} made for {User} in class {ClassId}", visit.Id, userName, classId);
            return ClassResult(row, zone);
        }
        catch (StudioException ex) when (ex is not OutcomeUnknownException)
        {
            await ReleaseClaimAsync(row);
            throw;
        }
    }

    private async Task<long?> FindVisitAsync(MindbodyGateway.Budget budget, string clientId, int classId, DateOnly day)
    {
        var visits = await GetScheduleAsync(budget, clientId, day, day);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private Task<IReadOnlyList<VisitWithWaitlistInfo>> GetScheduleAsync(MindbodyGateway.Budget budget, string clientId, DateOnly from, DateOnly to) =>
        StudioSiteContext.Walk<VisitWithWaitlistInfo>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = StudioTime.RequestDate(from),
                    RequestEndDate = StudioTime.RequestDate(to),
                    RequestLimit = StudioSiteContext.PageSize,
                    RequestOffset = offset,
                }, o, ct));
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, int sessionTypeId, DateTimeOffset? startTime,
        long? trainerId, int? locationId, StudioClientDetails? details, CancellationToken ct)
    {
        if (startTime is null)
            throw StudioException.BadRequest("'startTime' is required (ISO-8601 with its UTC offset).");

        using var budget = _gateway.NewBudget(ct);
        var zone = await _site.GetZoneAsync(budget);
        var type = await GetAppointmentTypeAsync(budget, sessionTypeId);
        if (type.ResourceRequired == true)
            throw StudioException.Conflict("This session type needs a room or resource, which can't be booked here.");
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : throw StudioException.BadRequest("This session type has no fixed length.");

        var start = startTime.Value;
        var local = TimeZoneInfo.ConvertTime(start, zone);
        var wall = local.DateTime;
        start = StudioTime.FromWallClock(wall, zone);
        if (start <= _gateway.Clock.GetUtcNow())
            throw StudioException.BadRequest("That time has already passed.");

        // The start must be one of the times the studio offers for this session type...
        var active = await _gateway.ReadAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest { SiteId = SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId] }, o, c));
        var grid = active.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var onGrid = grid.Any(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t) && t == TimeOnly.FromDateTime(wall));
        if (!onGrid)
            throw StudioException.BadRequest("That is not a time a session of this type can start at.");

        // ...and a trainer has to be free then.
        var day = DateOnly.FromDateTime(wall);
        var availabilities = await StudioSiteContext.Walk<Availability>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    Authorization = auth,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioTime.RequestDate(day),
                    RequestEndDate = StudioTime.RequestDate(day),
                    RequestStaffIds = trainerId is null ? null : [trainerId.Value],
                    RequestLocationIds = locationId is null ? null : [locationId.Value],
                    RequestLimit = StudioSiteContext.PageSize,
                    RequestOffset = offset,
                }, o, c));
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }).ConfigureAwait(false);
        var candidates = availabilities.Where(a => a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime)
            .Where(a => trainerId is null || a.Staff!.Id == trainerId)
            .Where(a => locationId is null || a.Location!.Id == locationId)
            .OrderBy(a => a.Staff!.Id)
            .ToList();
        if (candidates.Count == 0)
            throw StudioException.Conflict("No trainer is free at that time.");

        var clientId = await GetOrCreateClientAsync(budget, userName, details);
        var end = start.AddMinutes(length);
        var key = $"appt:{userName.ToLowerInvariant()}:{sessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
        var reference = "es" + Hash(key)[..20];

        var claim = await ClaimBookingAsync(budget, key, userName, StudioBooking.KIND_APPOINTMENT, sessionTypeId, start, end,
            () => FindAppointmentAsync(budget, zone, clientId, sessionTypeId, wall, reference));
        if (!claim.Owned)
            return AppointmentResult(claim.Row, zone);

        var row = claim.Row;
        try
        {
            var already = await FindAppointmentAsync(budget, zone, clientId, sessionTypeId, wall, reference);
            if (already is not null)
            {
                await MarkBookedAsync(row, already.Value);
                return AppointmentResult(row, zone);
            }

            long? bookingId;
            try
            {
                AddAppointmentResponse? response = null;
                for (var i = 0; i < candidates.Count && response is null; i++)
                {
                    var staffId = candidates[i].Staff!.Id!.Value;
                    var locId = candidates[i].Location!.Id!.Value;
                    try
                    {
                        response = await _gateway.WriteAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.AddAppointment(
                            new AddAppointmentOperationRequest
                            {
                                SiteId = SiteId,
                                Authorization = auth,
                                Body = new AddAppointmentRequest
                                {
                                    ClientId = clientId,
                                    LocationId = locId,
                                    SessionTypeId = sessionTypeId,
                                    StaffId = staffId,
                                    // Mindbody reads the sent time as studio wall-clock after converting to UTC, so the wall-clock goes out labelled UTC.
                                    StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero),
                                    ApplyPayment = false,
                                    PartnerExternalId = reference,
                                },
                            }, o, c));
                    }
                    catch (StudioException ex) when (ex is not OutcomeUnknownException && ex.StatusCode == 400 && trainerId is null && i < candidates.Count - 1 && i < 4)
                    {
                        // Mindbody refused this trainer outright (nothing was booked): the next free one may be bookable.
                        _logger.LogInformation("Trainer {Trainer} refused for session type {SessionType}: {Reason}", staffId, sessionTypeId, ex.Message);
                    }
                }

                bookingId = response?.Appointment?.Id;
            }
            catch (OutcomeUnknownException)
            {
                bookingId = await TryReconcileAsync(() => FindAppointmentAsync(budget, zone, clientId, sessionTypeId, wall, reference));
                if (bookingId is null)
                {
                    await MarkUnknownAsync(row);
                    throw;
                }
            }

            if (bookingId is null)
                throw StudioException.Unavailable("The studio did not confirm the appointment.");
            await MarkBookedAsync(row, bookingId.Value);
            _logger.LogInformation("Appointment {BookingId} booked for {User}, session type {SessionType}", bookingId, userName, sessionTypeId);
            return AppointmentResult(row, zone);
        }
        catch (StudioException ex) when (ex is not OutcomeUnknownException)
        {
            await ReleaseClaimAsync(row);
            throw;
        }
    }

    private async Task<long?> FindAppointmentAsync(MindbodyGateway.Budget budget, TimeZoneInfo zone, string clientId, int sessionTypeId, DateTime wall, string reference)
    {
        var day = DateOnly.FromDateTime(wall);
        var found = await GetClientAppointmentsAsync(budget, clientId, day, day);
        return found.FirstOrDefault(a => a.PartnerExternalId == reference || (a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == wall &&
            !IsCancelled(a)))?.Id;
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is not null && (a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled);

    private Task<IReadOnlyList<Appointment>> GetClientAppointmentsAsync(MindbodyGateway.Budget budget, string clientId, DateOnly from, DateOnly to) =>
        StudioSiteContext.Walk<Appointment>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = StudioTime.RequestDate(from),
                    RequestEndDate = StudioTime.RequestDate(to),
                    RequestLimit = StudioSiteContext.PageSize,
                    RequestOffset = offset,
                }, o, c));
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- 4. cancel

    public async Task<StudioCancelResult> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        using var budget = _gateway.NewBudget(ct);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == StudioBooking.KIND_CLASS && b.MindbodyBookingId == bookingId, ct);
        if (row?.State == StudioBooking.STATE_CANCELLED)
            return new StudioCancelResult(bookingId, "cancelled");

        var clientId = await GetExistingClientIdAsync(userName, ct) ?? throw StudioException.NotFound("There is no such booking.");
        var zone = await _site.GetZoneAsync(budget);
        var today = StudioTime.Today(zone, _gateway.Clock);
        var visits = await GetScheduleAsync(budget, clientId, today.AddDays(-1), today.AddDays(365));
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && v.LateCancelled != true);
        // Only the caller's own schedule is searched, so someone else's booking id is simply not found.
        if (visit is null)
            throw StudioException.NotFound("There is no such booking.");
        if (visit.ClassId is null || visit.ClassId > int.MaxValue)
            throw StudioException.NotFound("There is no such booking.");
        var classId = visit.ClassId.Value;

        row ??= await EnsureRowAsync($"class:{userName.ToLowerInvariant()}:{classId}", userName, StudioBooking.KIND_CLASS, classId, bookingId, visit, zone);
        await BeginCancelAsync(row, bookingId);
        try
        {
            try
            {
                await _gateway.WriteAsync(budget, (auth, o, c) => _gateway.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = auth,
                        Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = checked((int)bookingId) },
                    }, o, c));
            }
            catch (OutcomeUnknownException)
            {
                // Gone from the schedule means the cancel landed.
                var still = await TryReconcileAsync(async () =>
                    (await GetScheduleAsync(budget, clientId, today.AddDays(-1), today.AddDays(365))).Any(v => v.Id == bookingId && v.LateCancelled != true) ? 1L : (long?)null);
                if (still is not null)
                    throw;
            }
        }
        catch (StudioException ex) when (ex is not OutcomeUnknownException)
        {
            await RestoreBookedAsync(row);
            throw;
        }

        await MarkCancelledAsync(row);
        _logger.LogInformation("Class booking {BookingId} cancelled for {User}", bookingId, userName);
        return new StudioCancelResult(bookingId, "cancelled");
    }

    public async Task<StudioCancelResult> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
    {
        using var budget = _gateway.NewBudget(ct);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == StudioBooking.KIND_APPOINTMENT && b.MindbodyBookingId == bookingId, ct);
        if (row?.State == StudioBooking.STATE_CANCELLED)
            return new StudioCancelResult(bookingId, "cancelled");

        var clientId = await GetExistingClientIdAsync(userName, ct) ?? throw StudioException.NotFound("There is no such booking.");
        var zone = await _site.GetZoneAsync(budget);
        var today = StudioTime.Today(zone, _gateway.Clock);
        var appointments = await GetClientAppointmentsAsync(budget, clientId, today.AddDays(-1), today.AddDays(365));
        var appt = appointments.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId && !IsCancelled(a));
        if (appt is null)
            throw StudioException.NotFound("There is no such booking.");

        row ??= await EnsureAppointmentRowAsync(userName, appt, zone);
        await BeginCancelAsync(row, bookingId);
        try
        {
            try
            {
                await _gateway.WriteAsync(budget, (auth, o, c) => _gateway.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = auth,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, o, c));
            }
            catch (OutcomeUnknownException)
            {
                var stillThere = await TryReconcileAsync(async () =>
                    (await GetClientAppointmentsAsync(budget, clientId, today.AddDays(-1), today.AddDays(365))).Any(a => a.Id == bookingId && !IsCancelled(a)) ? 1L : (long?)null);
                if (stillThere is not null)
                    throw;
            }
        }
        catch (StudioException ex) when (ex is not OutcomeUnknownException)
        {
            await RestoreBookedAsync(row);
            throw;
        }

        await MarkCancelledAsync(row);
        _logger.LogInformation("Appointment {BookingId} cancelled for {User}", bookingId, userName);
        return new StudioCancelResult(bookingId, "cancelled");
    }

    // ---------------------------------------------------------------- 5. trainers

    public async Task<IReadOnlyList<StudioTrainer>> ListTrainersAsync(CancellationToken ct)
    {
        using var budget = _gateway.NewBudget(ct);
        var staff = await StudioSiteContext.Walk<Staff>(async offset =>
        {
            var r = await _gateway.ReadAsync(budget, (auth, o, c) => _gateway.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest { Authorization = auth, RequestLimit = StudioSiteContext.PageSize, RequestOffset = offset }, o, c));
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        return staff.Select(s => new StudioTrainer(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
            s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.Active, s.AppointmentInstructor, s.ClassTeacher)).ToList();
    }

    // ---------------------------------------------------------------- client provisioning

    private async Task<string?> GetExistingClientIdAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        return row?.State == StudioClient.STATE_READY ? row.MindbodyClientId : null;
    }

    /// <summary>
    /// The shopper's studio client, created once. The studio client id is chosen before the create call and
    /// stored as the claim (primary key = user name), so concurrent and retried first bookings make one client.
    /// </summary>
    private async Task<string> GetOrCreateClientAsync(MindbodyGateway.Budget budget, string userName, StudioClientDetails? details)
    {
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, budget.Caller);
        if (existing?.State == StudioClient.STATE_READY)
            return existing.MindbodyClientId;

        var newId = ClientIdFor(userName);
        if (existing is null && await ClientExistsAsync(budget, newId))
        {
            // The studio already holds this shopper's client (the id is derived from the identity), e.g. the link was lost: restore it.
            var restored = new StudioClient { UserName = userName, MindbodyClientId = newId, State = StudioClient.STATE_READY };
            if (await TryInsertAsync(restored))
                return newId;
            var winner = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, budget.Caller);
            if (winner.State == StudioClient.STATE_READY)
                return winner.MindbodyClientId;
            existing = winner;
        }

        var email = (await _users.FindByNameAsync(userName))?.Email;
        var prepared = await PrepareClientAsync(budget, userName, email, details);

        if (existing is null)
        {
            var claim = new StudioClient { UserName = userName, MindbodyClientId = newId, State = StudioClient.STATE_CREATING };
            if (!await TryInsertAsync(claim))
            {
                existing = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, budget.Caller);
                if (existing.State == StudioClient.STATE_READY)
                    return existing.MindbodyClientId;
            }
            else
            {
                existing = null;
            }
        }

        if (existing is not null)
        {
            // Another request (or an earlier one that never finished) holds the claim.
            if (DateTime.UtcNow - existing.UpdatedUtc < ClaimStaleAfter)
            {
                var until = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < until && !budget.Token.IsCancellationRequested)
                {
                    try { await Task.Delay(300, budget.Token); } catch (OperationCanceledException) { break; }
                    var current = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, budget.Token);
                    if (current?.State == StudioClient.STATE_READY)
                        return current.MindbodyClientId;
                    if (current is null)
                        break;
                }
                throw StudioException.Conflict("Your studio account is being set up. Please try again in a moment.");
            }
        }

        var created = await ClientExistsAsync(budget, newId);
        if (!created)
        {
            try
            {
                var response = await _gateway.WriteAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.AddClient(
                    new AddClientOperationRequest { SiteId = SiteId, Authorization = auth, Body = prepared }, o, ct));
                if (response.Client?.Id is null)
                    throw StudioException.Unavailable("The studio did not confirm the new client.");
                newId = response.Client.Id;
            }
            catch (OutcomeUnknownException)
            {
                if (!await TryExistsAsync(budget, newId))
                    throw; // claim stays; the next request looks again
            }
            catch (StudioException)
            {
                await _db.StudioClients.Where(c => c.UserName == userName && c.State == StudioClient.STATE_CREATING).ExecuteDeleteSafeAsync(_db);
                throw;
            }
        }

        var row = await _db.StudioClients.FirstAsync(c => c.UserName == userName, budget.Caller);
        row.MindbodyClientId = newId;
        row.State = StudioClient.STATE_READY;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(budget.Caller);
        _logger.LogInformation("Studio client {ClientId} created for {User}", newId, userName);
        return newId;
    }

    private async Task<bool> ClientExistsAsync(MindbodyGateway.Budget budget, string clientId)
    {
        var r = await _gateway.ReadAsync(budget, (auth, o, ct) => _gateway.Client.ClientApi.GetClients(
            new GetClientsOperationRequest { SiteId = SiteId, Authorization = auth, RequestClientIDs = [clientId] }, o, ct));
        return r.Clients?.Any(c => c.Id == clientId) == true;
    }

    private async Task<bool> TryExistsAsync(MindbodyGateway.Budget budget, string clientId)
    {
        try { return await ClientExistsAsync(budget, clientId); }
        catch (StudioException) { return false; }
    }

    private static string ClientIdFor(string userName) => "es" + Hash("client:" + userName.ToLowerInvariant())[..14];

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Checks every detail the studio asks of a new client; nothing is claimed or sent when one is missing.</summary>
    private async Task<AddClientRequest> PrepareClientAsync(MindbodyGateway.Budget budget, string userName, string? email, StudioClientDetails? d)
    {
        if (d is null)
            throw StudioException.BadRequest("Your first booking needs your details: client.homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy.");

        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest($"Your first booking needs: {string.Join(", ", missing)}.");

        var zone = await _site.GetZoneAsync(budget);
        var today = StudioTime.Today(zone, _gateway.Clock);
        if (d.BirthDate!.Value >= today || d.BirthDate.Value.Year < 1900)
            throw StudioException.BadRequest("birthDate is not a valid date of birth.");
        if (d.MobilePhone!.Count(char.IsDigit) < 7)
            throw StudioException.BadRequest("mobilePhone is not a valid phone number.");

        var locations = await _site.GetLocationsAsync(budget);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var sources = await _site.GetReferralTypesAsync(budget);
        var referred = sources.FirstOrDefault(s => string.Equals(s, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw StudioException.BadRequest($"referredBy must be one of: {string.Join(", ", sources)}.");

        // Anything else the studio insists on that this app cannot collect is a refusal with the reason, not a failed call later.
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var cannot = (await _site.GetRequiredClientFieldsAsync(budget)).Where(f => !provided.Contains(f)).ToList();
        if (cannot.Count > 0)
            throw StudioException.BadRequest($"The studio requires {string.Join(", ", cannot)} for new clients, which can't be collected here yet.");
        var indexes = await _site.GetRequiredIndexNamesAsync(budget);
        if (indexes.Count > 0)
            throw StudioException.BadRequest($"The studio requires {string.Join(", ", indexes)} for new clients, which can't be collected here yet.");

        var local = (email ?? userName).Split('@')[0];
        return new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "eShop customer" : d.LastName.Trim(),
            Email = email ?? (userName.Contains('@') ? userName : null),
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(d.BirthDate.Value.Year, d.BirthDate.Value.Month, d.BirthDate.Value.Day, 12, 0, 0, TimeSpan.Zero),
            MobilePhone = d.MobilePhone.Trim(),
            ReferredBy = referred,
            HomeLocation = new Location { Id = d.HomeLocationId },
            NewId = ClientIdFor(userName),
        };
    }

    // ---------------------------------------------------------------- booking rows (claims)

    private sealed record Claim(StudioBooking Row, bool Owned);

    /// <summary>
    /// Claims the booking before Mindbody is called. The primary key refuses the second caller; the loser
    /// gets the earlier booking back (a retried request sees the same answer) or a "try again" while the
    /// first is still in flight.
    /// </summary>
    private async Task<Claim> ClaimBookingAsync(MindbodyGateway.Budget budget, string key, string userName, string kind, int targetId, DateTimeOffset start, DateTimeOffset end,
        Func<Task<long?>> reconcile)
    {
        var fresh = new StudioBooking
        {
            Key = key, UserName = userName, Kind = kind, TargetId = targetId,
            StartUtc = start.UtcDateTime, EndUtc = end.UtcDateTime, State = StudioBooking.STATE_CLAIMED,
        };
        if (await TryInsertAsync(fresh))
            return new Claim(fresh, true);

        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key);
        if (row is null)
        {
            // The other request was refused and released its claim between our insert and our read: claim afresh.
            _db.ChangeTracker.Clear();
            return await ClaimBookingAsync(budget, key, userName, kind, targetId, start, end, reconcile);
        }
        var stale = DateTime.UtcNow - row.UpdatedUtc >= ClaimStaleAfter;
        switch (row.State)
        {
            case StudioBooking.STATE_BOOKED:
                return new Claim(row, false);
            case StudioBooking.STATE_CLAIMED when !stale:
                // The same booking is in flight in another request: wait for its outcome and give the same answer.
                var settled = await WaitForBookedAsync(budget, key);
                if (settled is not null)
                    return new Claim(settled, false);
                if (!await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.Key == key, budget.Token))
                    return await ClaimBookingAsync(budget, key, userName, kind, targetId, start, end, reconcile); // released after a refusal: take it
                throw StudioException.Conflict("This booking is already being processed. Please try again in a moment.");
            case StudioBooking.STATE_CANCELLING:
                throw StudioException.Conflict("This booking is being cancelled. Please try again in a moment.");
            case StudioBooking.STATE_CLAIMED:
            case StudioBooking.STATE_UNKNOWN:
                var found = await TryReconcileAsync(reconcile);
                if (found is not null)
                {
                    await MarkBookedAsync(row, found.Value);
                    return new Claim(row, false);
                }
                break;
        }

        // Cancelled earlier, or never reached the studio: this caller takes the claim over.
        row.State = StudioBooking.STATE_CLAIMED;
        row.MindbodyBookingId = null;
        row.StartUtc = start.UtcDateTime;
        row.EndUtc = end.UtcDateTime;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("This booking is already being processed. Please try again in a moment.");
        }

        return new Claim(row, true);
    }

    private async Task<StudioBooking?> WaitForBookedAsync(MindbodyGateway.Budget budget, string key)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until && !budget.Token.IsCancellationRequested)
        {
            try { await Task.Delay(300, budget.Token); } catch (OperationCanceledException) { break; }
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key, budget.Token);
            if (row is null || row.State != StudioBooking.STATE_CLAIMED)
                return row?.State == StudioBooking.STATE_BOOKED ? row : null;
        }
        return null;
    }

    private async Task<long?> TryReconcileAsync(Func<Task<long?>> look)
    {
        try
        {
            return await look();
        }
        catch (StudioException)
        {
            return null; // still unknown
        }
    }

    private async Task<bool> TryInsertAsync<T>(T entity) where T : class
    {
        try
        {
            _db.Add(entity);
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The primary key refused a second claim (the in-memory store reports it as an ArgumentException).
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task MarkBookedAsync(StudioBooking row, long bookingId)
    {
        row.State = StudioBooking.STATE_BOOKED;
        row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    private async Task MarkUnknownAsync(StudioBooking row)
    {
        row.State = StudioBooking.STATE_UNKNOWN;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release booking claim {Key}", row.Key);
        }
    }

    private async Task BeginCancelAsync(StudioBooking row, long bookingId)
    {
        if (row.State == StudioBooking.STATE_CANCELLING && DateTime.UtcNow - row.UpdatedUtc < ClaimStaleAfter)
            throw StudioException.Conflict("This booking is already being cancelled. Please try again in a moment.");
        row.State = StudioBooking.STATE_CANCELLING;
        row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("This booking is already being cancelled. Please try again in a moment.");
        }
    }

    private async Task RestoreBookedAsync(StudioBooking row)
    {
        row.State = StudioBooking.STATE_BOOKED;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    private async Task MarkCancelledAsync(StudioBooking row)
    {
        row.State = StudioBooking.STATE_CANCELLED;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    /// <summary>A booking made outside this app still needs a row to carry the cancel claim.</summary>
    private async Task<StudioBooking> EnsureRowAsync(string key, string userName, string kind, int targetId, long bookingId, VisitWithWaitlistInfo visit, TimeZoneInfo zone)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key);
        if (row is not null)
        {
            row.MindbodyBookingId = bookingId;
            return row;
        }
        var created = new StudioBooking
        {
            Key = key, UserName = userName, Kind = kind, TargetId = targetId, MindbodyBookingId = bookingId, State = StudioBooking.STATE_BOOKED,
            StartUtc = visit.StartDateTime is null ? null : StudioTime.FromMindbody(visit.StartDateTime.Value, zone).UtcDateTime,
        };
        if (await TryInsertAsync(created))
            return created;
        return await _db.StudioBookings.FirstAsync(b => b.Key == key);
    }

    private async Task<StudioBooking> EnsureAppointmentRowAsync(string userName, Appointment appt, TimeZoneInfo zone)
    {
        var start = appt.StartDateTime is null ? (DateTimeOffset?)null : StudioTime.FromMindbody(appt.StartDateTime.Value, zone);
        var key = $"appt:{userName.ToLowerInvariant()}:{appt.SessionTypeId}:{start?.UtcDateTime:yyyyMMddHHmm}";
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key);
        if (row is not null)
        {
            row.MindbodyBookingId = appt.Id;
            return row;
        }
        var created = new StudioBooking
        {
            Key = key, UserName = userName, Kind = StudioBooking.KIND_APPOINTMENT, TargetId = appt.SessionTypeId ?? 0,
            MindbodyBookingId = appt.Id, State = StudioBooking.STATE_BOOKED, StartUtc = start?.UtcDateTime,
        };
        if (await TryInsertAsync(created))
            return created;
        return await _db.StudioBookings.FirstAsync(b => b.Key == key);
    }

    private StudioBookingResult ClassResult(StudioBooking row, TimeZoneInfo zone) => ResultFor(row, zone);
    private StudioBookingResult AppointmentResult(StudioBooking row, TimeZoneInfo zone) => ResultFor(row, zone);

    private static StudioBookingResult ResultFor(StudioBooking row, TimeZoneInfo zone) => new(
        row.Kind,
        row.MindbodyBookingId ?? 0,
        row.TargetId,
        row.StartUtc is null ? null : StudioTime.Format(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc.Value, DateTimeKind.Utc)), zone),
        row.EndUtc is null ? null : StudioTime.Format(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc.Value, DateTimeKind.Utc)), zone),
        "booked");

    private static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day;
        // Tolerate a full ISO-8601 date-time: the calendar date as written is what counts.
        if (value.Length >= 10 && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            return day;
        throw StudioException.BadRequest($"'{name}' must be a date (yyyy-MM-dd).");
    }
}

internal static class StudioDbExtensions
{
    /// <summary>Deletes the matching rows without relying on set-based deletes, which the in-memory store lacks.</summary>
    public static async Task ExecuteDeleteSafeAsync(this IQueryable<StudioClient> query, CatalogContext db)
    {
        var rows = await query.ToListAsync();
        if (rows.Count == 0)
            return;
        db.StudioClients.RemoveRange(rows);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
        }
    }
}
