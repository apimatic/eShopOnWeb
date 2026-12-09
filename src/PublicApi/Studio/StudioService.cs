using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio bookings on top of Mindbody. Every method is one caller-visible request.</summary>
public class StudioService
{
    public const int MaxClassRangeDays = 31;
    public const int MaxSlotRangeDays = 92;
    private const int BookingHorizonDays = 120;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private TimeZoneInfo _zone = TimeZoneInfo.Utc;

    /// <summary>
    /// Mindbody reads a date parameter as an instant and takes its date in the studio zone, so a date is
    /// sent as that day's midnight in the studio zone (midnight UTC would land on the previous day).
    /// </summary>
    private DateTimeOffset Midnight(DateOnly d)
    {
        var clock = DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        if (_zone.IsInvalidTime(clock)) clock = clock.AddHours(1);
        return new DateTimeOffset(clock, _zone.GetUtcOffset(clock));
    }

    // ===================================================================================
    // 1. classes
    // ===================================================================================

    public async Task<StudioClassListDto> ListClassesAsync(string? identity, DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var today = await _mb.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxClassRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

        var zone = await _mb.GetZoneAsync(ct);
        var clientId = identity is null ? null : (await _db.StudioClients.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Identity == identity && c.State == StudioClient.Ready, ct))?.MindbodyClientId;

        var offered = new List<StudioClassDto>();
        var complete = true;
        DateOnly? nextFrom = null;
        var seen = new HashSet<int>();
        var offset = 0;
        var pages = 0;
        while (true)
        {
            if (pages++ >= MindbodyGateway.MaxPages) { complete = false; break; }
            var o = offset;
            var page = await _mb.ReadAsync((token, opt, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = Midnight(start),
                RequestEndDateTime = Midnight(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = o
            }, opt, c), ct);

            foreach (var cls in page.Classes ?? [])
            {
                var dto = ToClassDto(cls, zone, requireOffered: true);
                if (dto is not null && cls.Id is int id && seen.Add(id)) offered.Add(dto);
            }

            offset += MindbodyGateway.PageSize;
            if (offset >= (page.PaginationResponse?.TotalResults ?? 0)) break;
        }

        offered.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        if (!complete && offered.Count > 0)
            nextFrom = DateOnly.FromDateTime(offered[^1].StartTime.DateTime);
        return new StudioClassListDto(offered, complete, nextFrom);
    }

    /// <summary>Null when the class is not one a shopper can attend.</summary>
    private static StudioClassDto? ToClassDto(MindbodyPublicApi.Models.Class cls, TimeZoneInfo zone, bool requireOffered)
    {
        if (cls.Id is null) return null;
        var start = MindbodyGateway.ToSiteTime(cls.StartDateTime, zone);
        var end = MindbodyGateway.ToSiteTime(cls.EndDateTime, zone);
        if (start is null || end is null) return null;
        if (requireOffered)
        {
            if (cls.Active != true || cls.IsCanceled == true || cls.IsAvailable == false) return null;
            if (end <= DateTimeOffset.UtcNow) return null;
        }

        var left = cls.MaxCapacity is int cap ? Math.Max(0, cap - (cls.TotalBooked ?? 0)) : (int?)null;
        return new StudioClassDto(cls.Id.Value, cls.ClassDescription?.Name, cls.ClassDescription?.Description,
            start.Value, end.Value, cls.Location?.Id, cls.Location?.Name,
            cls.Staff?.DisplayName ?? cls.Staff?.Name, left);
    }

    // ===================================================================================
    // 2. session times
    // ===================================================================================

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);
        var grid = await GetGridAsync(sessionTypeId, ct);
        var zone = await _mb.GetZoneAsync(ct);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                var start = MindbodyGateway.ToSiteTime(new DateTimeOffset(wall, TimeSpan.Zero), zone)!.Value;
                if (start <= DateTimeOffset.UtcNow) continue;
                slots.Add(new StudioSlotDto(sessionTypeId, start, start.AddMinutes(length)));
            }
        }
        return slots;
    }

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == Type1.Appointment);
        if (type is null) throw new StudioException(404, "There is no such session type.");
        return type;
    }

    private static int SessionLength(SessionType type)
    {
        if (type.DefaultTimeLength is int m and > 0) return m;
        throw new StudioException(422, "This session type has no fixed length, so its times cannot be listed.");
    }

    /// <summary>The start times (time of day) of a session type, from the business hours increments.</summary>
    private async Task<IReadOnlyList<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _mb.ReadAsync((token, o, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId]
            }, o, c), ct);

        var group = response.SessionTypeActiveSessionTimes?.FirstOrDefault(g => g.SessionTypeId == sessionTypeId);
        var times = new SortedSet<TimeSpan>();
        foreach (var text in group?.ActiveSessionTimes ?? [])
        {
            if (TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                times.Add(t);
        }
        return times.ToList();
    }

    // ===================================================================================
    // 3. book
    // ===================================================================================

    public async Task<StudioBookingDto> BookClassAsync(string identity, int classId, NewClientDetails? details, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var known = await FindClientAsync(identity, ct);
        if (known is not null)
        {
            var replay = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.ClientKey == known && b.Kind == StudioBooking.Class && b.TargetId == classId.ToString() && b.State == StudioBooking.Confirmed, ct);
            if (replay is not null) return Replay(replay);
        }

        var zone = await _mb.GetZoneAsync(ct);
        var cls = await FindClassAsync(classId, known, ct);
        if (cls is null || ToClassDto(cls, zone, requireOffered: true) is null)
            throw new StudioException(cls is null ? 404 : 409, cls is null ? "There is no such class." : "This class is not open for booking.");
        if (cls.MaxCapacity is int cap && (cls.TotalBooked ?? 0) >= cap)
            throw new StudioException(409, "This class is full.");

        var clientId = await EnsureClientAsync(identity, details, ct);
        return await BookClassForClientAsync(clientId, cls, zone, ct);
    }

    public async Task<StudioBookingDto> AdminBookClassAsync(string shopper, int classId, NewClientDetails? details, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var known = await FindClientAsync(shopper, ct);
        if (known is not null)
        {
            var replay = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.ClientKey == known && b.Kind == StudioBooking.Class && b.TargetId == classId.ToString() && b.State == StudioBooking.Confirmed, ct);
            if (replay is not null) return Replay(replay);
        }

        if (known is null && details is null)
            throw new StudioException(422, "This shopper is not a studio client yet; supply the new-client details.");
        if (await _users.FindByNameAsync(shopper) is null)
            throw new StudioException(404, "There is no such shopper.");

        var zone = await _mb.GetZoneAsync(ct);
        // any class in the timetable: hidden and other-location classes included; cancelled or ended ones are not
        var cls = await FindClassAsync(classId, null, ct, timetable: true);
        if (cls is null) throw new StudioException(404, "There is no such class in the timetable.");
        var dto = ToClassDto(cls, zone, requireOffered: false);
        if (dto is null) throw new StudioException(404, "There is no such class in the timetable.");
        if (cls.IsCanceled == true) throw new StudioException(409, "This class is cancelled.");
        if (dto.EndTime <= DateTimeOffset.UtcNow) throw new StudioException(409, "This class has already ended.");
        if (cls.MaxCapacity is int cap && (cls.TotalBooked ?? 0) >= cap)
            throw new StudioException(409, "This class is full.");

        var clientId = await EnsureClientAsync(shopper, details, ct);
        return await BookClassForClientAsync(clientId, cls, zone, ct);
    }

    private async Task<StudioBookingDto> BookClassForClientAsync(string clientId, MindbodyPublicApi.Models.Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = MindbodyGateway.ToSiteTime(cls.StartDateTime, zone)!.Value;
        var end = MindbodyGateway.ToSiteTime(cls.EndDateTime, zone)!.Value;
        var dtoFor = (string bookingId) => new StudioBookingDto(bookingId, StudioBooking.Class, classId, null, start, end, cls.Location?.Id);

        var claim = new StudioBooking { ClientKey = clientId, Kind = StudioBooking.Class, TargetId = classId.ToString() };
        var existing = await TryClaimAsync(claim, ct);
        if (existing is not null)
        {
            if (existing.State == StudioBooking.Confirmed) return Replay(existing);
            // an earlier attempt did not finish: settle it from Mindbody before anything is sent again
            var settled = await FindVisitAsync(clientId, classId, start, ct);
            if (settled is not null)
                return await ConfirmAsync(existing.ClientKey, existing.Kind, existing.TargetId, dtoFor(settled.Value.ToString()), ct);
            if (existing.State == StudioBooking.Pending && DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
                throw new StudioException(409, "This booking is already being processed.");
            await ReleaseBookingAsync(existing, ct);
            existing = await TryClaimAsync(new StudioBooking { ClientKey = clientId, Kind = StudioBooking.Class, TargetId = classId.ToString() }, ct);
            if (existing is not null) throw new StudioException(409, "This booking is already being processed.");
        }

        AddClientToClassResponse response;
        try
        {
            response = await _mb.WriteAsync((token, o, c) => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId }
            }, o, c), ct);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await TrySettleAsync(() => FindVisitAsync(clientId, classId, start, ct));
            if (found is not null)
                return await ConfirmAsync(clientId, StudioBooking.Class, classId.ToString(), dtoFor(found.Value.ToString()), ct);
            await MarkUnknownAsync(clientId, StudioBooking.Class, classId.ToString(), ct);
            _logger.LogError(ex, "Class booking outcome unknown for client {ClientId}, class {ClassId}", clientId, classId);
            throw new StudioException(503, "The studio did not confirm the booking; repeat the request to settle it.", ex);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(claim, ct);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkUnknownAsync(clientId, StudioBooking.Class, classId.ToString(), CancellationToken.None);
            throw;
        }

        var visitId = response.Visit?.Id;
        if (visitId is null)
        {
            await MarkUnknownAsync(clientId, StudioBooking.Class, classId.ToString(), ct);
            throw new StudioException(503, "The studio did not confirm the booking; repeat the request to settle it.");
        }
        if (response.Visit?.WaitlistEntryId is not null)
        {
            // we never ask for the waitlist, but never report a waitlist entry as a place
            await ReleaseBookingAsync(claim, ct);
            throw new StudioException(409, "This class is full.");
        }

        return await ConfirmAsync(clientId, StudioBooking.Class, classId.ToString(), dtoFor(visitId.Value.ToString()), ct);
    }

    public async Task<StudioBookingDto> BookAppointmentAsync(string identity, int sessionTypeId, DateTimeOffset startTime, NewClientDetails? details, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var zone = await _mb.GetZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(startTime, zone).DateTime;
        var start = MindbodyGateway.ToSiteTime(new DateTimeOffset(wall, TimeSpan.Zero), zone)!.Value;
        var target = $"{sessionTypeId}:{start.ToUniversalTime():yyyyMMddTHHmmssZ}";

        var known = await FindClientAsync(identity, ct);
        if (known is not null)
        {
            var replay = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.ClientKey == known && b.Kind == StudioBooking.Appointment && b.TargetId == target && b.State == StudioBooking.Confirmed, ct);
            if (replay is not null) return Replay(replay);
        }

        if (start <= DateTimeOffset.UtcNow) throw new StudioException(400, "The start time is in the past.");
        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);
        var grid = await GetGridAsync(sessionTypeId, ct);
        if (!grid.Contains(wall.TimeOfDay))
            throw new StudioException(409, "A session of this type cannot start at that time.");

        // the grid says when a session may start; a trainer who is free then is a separate fact
        var day = DateOnly.FromDateTime(wall);
        Availability? slot = null;
        var offset = 0;
        for (var pages = 0; slot is null; pages++)
        {
            if (pages >= MindbodyGateway.MaxPages)
                throw new StudioException(503, "The studio availability is too long to read completely.");
            var o = offset;
            var page = await _mb.ReadAsync((token, opt, c) => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = Midnight(day),
                RequestEndDate = Midnight(day),
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = o
            }, opt, c), ct);
            slot = (page.Availabilities ?? []).FirstOrDefault(a => a.Staff?.Id is not null && a.Location?.Id is not null &&
                a.StartDateTime is not null && Fits(a, wall, length));
            offset += MindbodyGateway.PageSize;
            if (slot is null && offset >= (page.PaginationResponse?.TotalResults ?? 0)) break;
        }
        if (slot is null) throw new StudioException(409, "No trainer is free at that time.");

        var clientId = await EnsureClientAsync(identity, details, ct);
        var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId}|{target}")))[..24].ToLowerInvariant();
        var end = start.AddMinutes(length);
        var dtoFor = (string bookingId) => new StudioBookingDto(bookingId, StudioBooking.Appointment, null, sessionTypeId, start, end, slot.Location!.Id);

        var claim = new StudioBooking { ClientKey = clientId, Kind = StudioBooking.Appointment, TargetId = target };
        var existing = await TryClaimAsync(claim, ct);
        if (existing is not null)
        {
            if (existing.State == StudioBooking.Confirmed) return Replay(existing);
            var settled = await FindAppointmentAsync(clientId, reference, sessionTypeId, wall, ct);
            if (settled is not null)
                return await ConfirmAsync(clientId, StudioBooking.Appointment, target, dtoFor(settled.Value.ToString()), ct);
            if (existing.State == StudioBooking.Pending && DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
                throw new StudioException(409, "This booking is already being processed.");
            await ReleaseBookingAsync(existing, ct);
            existing = await TryClaimAsync(new StudioBooking { ClientKey = clientId, Kind = StudioBooking.Appointment, TargetId = target }, ct);
            if (existing is not null) throw new StudioException(409, "This booking is already being processed.");
        }

        AddAppointmentResponse response;
        try
        {
            response = await _mb.WriteAsync((token, o, c) => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = slot.Location!.Id!.Value,
                    SessionTypeId = sessionTypeId,
                    StaffId = slot.Staff!.Id,
                    // Mindbody reads this as a site-local clock time
                    StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                    ApplyPayment = false,
                    PartnerExternalId = reference
                }
            }, o, c), ct);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await TrySettleAsync(() => FindAppointmentAsync(clientId, reference, sessionTypeId, wall, ct));
            if (found is not null)
                return await ConfirmAsync(clientId, StudioBooking.Appointment, target, dtoFor(found.Value.ToString()), ct);
            await MarkUnknownAsync(clientId, StudioBooking.Appointment, target, ct);
            _logger.LogError(ex, "Appointment booking outcome unknown for client {ClientId}", clientId);
            throw new StudioException(503, "The studio did not confirm the booking; repeat the request to settle it.", ex);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(claim, ct);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkUnknownAsync(clientId, StudioBooking.Appointment, target, CancellationToken.None);
            throw;
        }

        var id = response.Appointment?.Id;
        if (id is null)
        {
            await MarkUnknownAsync(clientId, StudioBooking.Appointment, target, ct);
            throw new StudioException(503, "The studio did not confirm the booking; repeat the request to settle it.");
        }
        return await ConfirmAsync(clientId, StudioBooking.Appointment, target, dtoFor(id.Value.ToString()), ct);
    }

    /// <summary>The availability window (site-local clock times) holds a session starting at <paramref name="wall"/>.</summary>
    private static bool Fits(Availability a, DateTime wall, int length)
    {
        var from = a.StartDateTime!.Value.DateTime;
        var end = a.EndDateTime?.DateTime;
        var lastStart = a.BookableEndDateTime?.DateTime ?? (end?.AddMinutes(-length));
        return from <= wall && lastStart is not null && wall <= lastStart && (end is null || wall.AddMinutes(length) <= end);
    }

    // ---- lookups used to validate and to settle

    private async Task<MindbodyPublicApi.Models.Class?> FindClassAsync(int classId, string? clientId, CancellationToken ct, bool timetable = false)
    {
        var today = await _mb.TodayAsync(ct);
        var response = await _mb.ReadAsync((token, o, c) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = Midnight(today),
            RequestEndDateTime = Midnight(today.AddDays(BookingHorizonDays)),
            RequestSchedulingWindow = timetable ? null : true,
            RequestHideCanceledClasses = timetable ? null : true,
            RequestClientId = clientId
        }, o, c), ct);
        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<long?> FindVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var response = await _mb.ReadAsync((token, o, c) => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClientId = clientId,
            RequestStartDate = Midnight(day),
            RequestEndDate = Midnight(day),
            RequestLimit = MindbodyGateway.PageSize
        }, o, c), ct);
        return response.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private async Task<long?> FindAppointmentAsync(string clientId, string reference, int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var response = await _mb.ReadAsync((token, o, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClientId = clientId,
            RequestStartDate = Midnight(day),
            RequestEndDate = Midnight(day),
            RequestLimit = MindbodyGateway.PageSize
        }, o, c), ct);
        return response.Appointments?.FirstOrDefault(a => !IsCancelled(a.Status) &&
            (a.PartnerExternalId == reference || (a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == wall)))?.Id;
    }

    private static bool IsCancelled(MindbodyPublicApi.Models.Enums.Status? status) =>
        status is not null && (status == MindbodyPublicApi.Models.Enums.Status.Cancelled || status == MindbodyPublicApi.Models.Enums.Status.LateCancelled);

    /// <summary>Runs a settling re-read; a failure of the re-read itself leaves the outcome unknown.</summary>
    private async Task<long?> TrySettleAsync(Func<Task<long?>> reread)
    {
        try
        {
            return await reread();
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return null;
        }
    }

    // ===================================================================================
    // 4. cancel
    // ===================================================================================

    public async Task<StudioCancelDto> CancelClassBookingAsync(string identity, string bookingId, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var clientId = await FindClientAsync(identity, ct) ?? throw new StudioException(404, "There is no such booking.");
        if (!long.TryParse(bookingId, out var visitId) || visitId <= 0) throw new StudioException(404, "There is no such booking.");

        var prior = await FindCancellationAsync(StudioBooking.Class, bookingId, clientId, ct);
        if (prior?.State == StudioCancellation.Done) return new StudioCancelDto(bookingId, "Cancelled");

        var zone = await _mb.GetZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        Visit? visit = null;
        var offset = 0;
        for (var pages = 0; visit is null; pages++)
        {
            if (pages >= MindbodyGateway.MaxPages) throw new StudioException(503, "The booking list is too long to read completely.");
            var o = offset;
            var page = await _mb.ReadAsync((token, opt, c) => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = Midnight(today.AddDays(-1)),
                RequestEndDate = Midnight(today.AddDays(BookingHorizonDays)),
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = o
            }, opt, c), ct);
            visit = page.Visits?.FirstOrDefault(v => v.Id == visitId && v.ClassId is not null);
            offset += MindbodyGateway.PageSize;
            if (visit is null && offset >= (page.PaginationResponse?.TotalResults ?? 0)) break;
        }
        // not the caller's own booking (or no such booking): the same answer, so ids cannot be probed
        if (visit is null)
        {
            if (prior is not null)
                return await CompleteCancellationAsync(prior, StudioBooking.Class, null, ct);
            throw new StudioException(404, "There is no such booking.");
        }
        if (visit.LateCancelled == true) return new StudioCancelDto(bookingId, "Cancelled");
        var start = MindbodyGateway.ToSiteTime(visit.StartDateTime, zone);
        if (start is not null && start <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "This class has already started, so the booking can no longer be cancelled.");

        var classId = visit.ClassId!.Value;
        if (prior is not null && !(prior.State == StudioCancellation.Pending && DateTime.UtcNow - prior.CreatedUtc < StaleClaim))
        {
            await ReleaseCancellationAsync(prior, ct);
            prior = null;
        }
        var claim = new StudioCancellation { Kind = StudioBooking.Class, BookingId = bookingId, ClientKey = clientId };
        if (prior is not null || await TryClaimAsync(claim, ct) is not null)
            throw new StudioException(409, "This cancellation is already being processed.");

        try
        {
            await _mb.WriteAsync((token, o, c) => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId }
            }, o, c), ct);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            bool? stillBooked = null;
            try { stillBooked = await FindVisitAsync(clientId, classId, start ?? DateTimeOffset.UtcNow, ct) == visitId; }
            catch (Exception e) when (e is StudioException or OperationCanceledException) { }
            if (stillBooked == false)
                return await CompleteCancellationAsync(claim, StudioBooking.Class, classId.ToString(), ct);
            _logger.LogError(ex, "Class cancellation outcome unknown for visit {VisitId}", visitId);
            throw new StudioException(503, "The studio did not confirm the cancellation; repeat the request to settle it.", ex);
        }
        catch (StudioException)
        {
            await ReleaseCancellationAsync(claim, ct);
            throw;
        }

        return await CompleteCancellationAsync(claim, StudioBooking.Class, classId.ToString(), ct);
    }

    public async Task<StudioCancelDto> CancelAppointmentBookingAsync(string identity, string bookingId, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var clientId = await FindClientAsync(identity, ct) ?? throw new StudioException(404, "There is no such booking.");
        if (!int.TryParse(bookingId, out var appointmentId) || appointmentId <= 0) throw new StudioException(404, "There is no such booking.");

        var prior = await FindCancellationAsync(StudioBooking.Appointment, bookingId, clientId, ct);
        if (prior?.State == StudioCancellation.Done) return new StudioCancelDto(bookingId, "Cancelled");

        var zone = await _mb.GetZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        var page = await _mb.ReadAsync((token, opt, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClientId = clientId,
            RequestAppointmentIds = [appointmentId],
            RequestStartDate = Midnight(today.AddDays(-1)),
            RequestEndDate = Midnight(today.AddDays(BookingHorizonDays))
        }, opt, c), ct);
        var appointment = page.Appointments?.FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId);
        if (appointment is null)
        {
            // gone from the list after we asked for its cancellation: that earlier request did take effect
            if (prior is not null)
                return await CompleteCancellationAsync(prior, StudioBooking.Appointment, null, ct);
            throw new StudioException(404, "There is no such booking.");
        }
        if (IsCancelled(appointment.Status)) return new StudioCancelDto(bookingId, "Cancelled");
        var start = MindbodyGateway.ToSiteTime(appointment.StartDateTime, zone);
        if (start is not null && start <= DateTimeOffset.UtcNow)
            throw new StudioException(409, "This session has already started, so the booking can no longer be cancelled.");

        if (prior is not null && !(prior.State == StudioCancellation.Pending && DateTime.UtcNow - prior.CreatedUtc < StaleClaim))
        {
            await ReleaseCancellationAsync(prior, ct);
            prior = null;
        }
        var claim = new StudioCancellation { Kind = StudioBooking.Appointment, BookingId = bookingId, ClientKey = clientId };
        if (prior is not null || await TryClaimAsync(claim, ct) is not null)
            throw new StudioException(409, "This cancellation is already being processed.");

        try
        {
            await _mb.WriteAsync((token, o, c) => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" }
            }, o, c), ct);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            bool? cancelled = null;
            try
            {
                var again = await _mb.ReadAsync((token, opt, c) => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestAppointmentIds = [appointmentId],
                    RequestStartDate = Midnight(today.AddDays(-1)),
                    RequestEndDate = Midnight(today.AddDays(BookingHorizonDays))
                }, opt, c), ct);
                // Mindbody stops listing a cancelled appointment, so "no longer listed" is the usual proof
                var now = again.Appointments?.FirstOrDefault(a => a.Id == appointmentId);
                cancelled = now is null || IsCancelled(now.Status);
            }
            catch (Exception e) when (e is StudioException or OperationCanceledException) { }
            if (cancelled == true) return await CompleteCancellationAsync(claim, StudioBooking.Appointment, null, ct);
            _logger.LogError(ex, "Appointment cancellation outcome unknown for appointment {AppointmentId}", appointmentId);
            throw new StudioException(503, "The studio did not confirm the cancellation; repeat the request to settle it.", ex);
        }
        catch (StudioException)
        {
            await ReleaseCancellationAsync(claim, ct);
            throw;
        }

        return await CompleteCancellationAsync(claim, StudioBooking.Appointment, null, ct);
    }

    // ===================================================================================
    // 5. trainers
    // ===================================================================================

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Bounded(requestAborted);
        var ct = budget.Token;
        _zone = await _mb.GetZoneAsync(ct);

        var trainers = new List<StudioTrainerDto>();
        var total = 0;
        var complete = true;
        var offset = 0;
        for (var pages = 0; ; pages++)
        {
            if (pages >= MindbodyGateway.MaxPages) { complete = false; break; }
            var o = offset;
            var page = await _mb.ReadAsync((token, opt, c) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = o
            }, opt, c), ct);
            total = page.PaginationResponse?.TotalResults ?? total;
            foreach (var s in page.StaffMembers ?? [])
            {
                if (s.ClassTeacher != true && s.AppointmentInstructor != true) continue;
                trainers.Add(new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl,
                    s.ClassTeacher, s.AppointmentInstructor, s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
                    s.Address, s.City, s.State, s.PostalCode, s.Country));
            }
            offset += MindbodyGateway.PageSize;
            if (offset >= total) break;
        }
        return new StudioTrainerListDto(trainers, complete, total);
    }

    // ===================================================================================
    // the studio client
    // ===================================================================================

    private async Task<string?> FindClientAsync(string identity, CancellationToken ct) =>
        (await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Identity == identity && c.State == StudioClient.Ready, ct))?.MindbodyClientId;

    private static readonly HashSet<string> SuppliedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation"
    };

    /// <summary>The studio client of this identity; created once, at the first booking.</summary>
    private async Task<string> EnsureClientAsync(string identity, NewClientDetails? d, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Identity == identity, ct);
            if (row?.State == StudioClient.Ready && row.MindbodyClientId is not null) return row.MindbodyClientId;

            var user = await _users.FindByNameAsync(identity);
            var email = user?.Email ?? (identity.Contains('@') ? identity : null);

            if (row is not null)
            {
                // an earlier creation did not finish
                if (DateTime.UtcNow - row.CreatedUtc < StaleClaim)
                    throw new StudioException(409, "Your studio account is being set up; try again in a moment.");
                var adopted = email is null ? null : await TrySettleClientAsync(email, d, ct);
                if (adopted is not null)
                {
                    await SaveClientAsync(identity, adopted, row.HomeLocationId, ct);
                    return adopted;
                }
                _db.ChangeTracker.Clear();
                _db.StudioClients.Remove(new StudioClient { Identity = identity });
                try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
                _db.ChangeTracker.Clear();
            }

            return await CreateClientAsync(identity, email, d, ct);
        }
        throw new StudioException(409, "Your studio account is being set up; try again in a moment.");
    }

    private async Task<string> CreateClientAsync(string identity, string? email, NewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d?.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d?.LastName));
        Need("homeLocationId", d?.HomeLocationId is not null);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d?.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d?.City));
        Need("state", !string.IsNullOrWhiteSpace(d?.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d?.PostalCode));
        Need("birthDate", d?.BirthDate is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d?.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d?.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details: " + string.Join(", ", missing) + ".");
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "Your account has no email address, which the studio needs.");

        var birth = d!.BirthDate!.Value;
        if (birth > DateOnly.FromDateTime(DateTime.UtcNow)) throw new StudioException(400, "birthDate is in the future.");

        var locations = await _mb.GetLocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null) throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        var required = await _mb.GetRequiredClientFieldsAsync(ct);
        var unsupported = required.Where(r => !SuppliedFields.Contains(r)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unsupported) + ", which this app cannot collect.");

        // claim: the identity is the key, so a second concurrent first booking cannot create a second client
        var claim = new StudioClient { Identity = identity, HomeLocationId = location.Id!.Value, State = StudioClient.Creating };
        if (await TryClaimAsync(claim, ct) is not null)
            throw new StudioException(409, "Your studio account is being set up; try again in a moment.");

        AddClientResponse response;
        try
        {
            response = await _mb.WriteAsync((token, o, c) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!.Trim(),
                    LastName = d.LastName!.Trim(),
                    Email = email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = referral,
                    HomeLocation = new MindbodyPublicApi.Models.Location { Id = location.Id }
                }
            }, o, c), ct);
        }
        catch (StudioUnknownOutcomeException ex)
        {
            var found = await TrySettleClientAsync(email, d, ct);
            if (found is not null)
            {
                await SaveClientAsync(identity, found, location.Id.Value, ct);
                return found;
            }
            _logger.LogError(ex, "Client creation outcome unknown");
            throw new StudioException(503, "The studio did not confirm your account; repeat the request to settle it.", ex);
        }
        catch (StudioException ex)
        {
            // a refusal because the studio already holds this person (same email and name), e.g. our own
            // record was lost: adopt that client instead of failing
            var existing = ex.StatusCode is 409 or 422 ? await TrySettleClientAsync(email, d, ct) : null;
            if (existing is not null)
            {
                await SaveClientAsync(identity, existing, location.Id.Value, ct);
                return existing;
            }
            _db.ChangeTracker.Clear();
            _db.StudioClients.Remove(new StudioClient { Identity = identity });
            try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
            _db.ChangeTracker.Clear();
            throw;
        }

        var id = response.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio did not confirm your account; repeat the request to settle it.");
        await SaveClientAsync(identity, id, location.Id.Value, ct);
        return id;
    }

    /// <summary>Looks for the client Mindbody may already have created for this email.</summary>
    private async Task<string?> TrySettleClientAsync(string email, NewClientDetails? d, CancellationToken ct)
    {
        try
        {
            var response = await _mb.ReadAsync((token, o, c) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = MindbodyGateway.PageSize
            }, o, c), ct);
            return response.Clients?.FirstOrDefault(c =>
                string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
                (d?.FirstName is null || string.Equals(c.FirstName, d.FirstName.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                (d?.LastName is null || string.Equals(c.LastName, d.LastName.Trim(), StringComparison.OrdinalIgnoreCase)))?.Id;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task SaveClientAsync(string identity, string mindbodyId, int homeLocationId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Identity == identity, CancellationToken.None);
        if (row is null)
            _db.StudioClients.Add(new StudioClient { Identity = identity, MindbodyClientId = mindbodyId, HomeLocationId = homeLocationId, State = StudioClient.Ready });
        else
        {
            row.MindbodyClientId = mindbodyId;
            row.State = StudioClient.Ready;
        }
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    // ===================================================================================
    // claims
    // ===================================================================================

    /// <summary>Inserts the claim. Returns null when it was taken, or the row that already holds the key.</summary>
    private async Task<T?> TryClaimAsync<T>(T claim, CancellationToken ct) where T : class
    {
        _db.ChangeTracker.Clear();
        _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            var keyValues = claim switch
            {
                StudioBooking b => new object[] { b.ClientKey, b.Kind, b.TargetId },
                StudioCancellation x => new object[] { x.Kind, x.BookingId },
                StudioClient c => new object[] { c.Identity },
                _ => throw new InvalidOperationException()
            };
            var existing = await _db.Set<T>().FindAsync(keyValues, ct);
            if (existing is null) throw;
            _db.Entry(existing).State = EntityState.Detached;
            return existing;
        }
    }

    private async Task ConfirmCoreAsync(string clientKey, string kind, string target, string bookingId, string json, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FindAsync(new object[] { clientKey, kind, target }, CancellationToken.None);
        if (row is null)
            _db.StudioBookings.Add(new StudioBooking { ClientKey = clientKey, Kind = kind, TargetId = target, State = StudioBooking.Confirmed, BookingId = bookingId, DetailJson = json });
        else
        {
            row.State = StudioBooking.Confirmed;
            row.BookingId = bookingId;
            row.DetailJson = json;
        }
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    private async Task<StudioBookingDto> ConfirmAsync(string clientKey, string kind, string target, StudioBookingDto dto, CancellationToken ct)
    {
        await ConfirmCoreAsync(clientKey, kind, target, dto.BookingId, JsonSerializer.Serialize(dto), ct);
        return dto;
    }

    private static StudioBookingDto Replay(StudioBooking row) =>
        JsonSerializer.Deserialize<StudioBookingDto>(row.DetailJson!) ?? throw new StudioException(503, "The booking record is unreadable.");

    private async Task MarkUnknownAsync(string clientKey, string kind, string target, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FindAsync(new object[] { clientKey, kind, target }, CancellationToken.None);
        if (row is not null && row.State != StudioBooking.Confirmed)
        {
            row.State = StudioBooking.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        _db.ChangeTracker.Clear();
    }

    private async Task ReleaseBookingAsync(StudioBooking claim, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Remove(new StudioBooking { ClientKey = claim.ClientKey, Kind = claim.Kind, TargetId = claim.TargetId });
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
        _db.ChangeTracker.Clear();
    }

    private async Task<StudioCancellation?> FindCancellationAsync(string kind, string bookingId, string clientId, CancellationToken ct)
    {
        var row = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId, ct);
        // someone else's cancellation says nothing about this caller's booking
        if (row is not null && row.ClientKey != clientId) throw new StudioException(404, "There is no such booking.");
        return row;
    }

    private async Task ReleaseCancellationAsync(StudioCancellation claim, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.StudioCancellations.Remove(new StudioCancellation { Kind = claim.Kind, BookingId = claim.BookingId });
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
        _db.ChangeTracker.Clear();
    }

    private async Task<StudioCancelDto> CompleteCancellationAsync(StudioCancellation claim, string kind, string? classTarget, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioCancellations.FindAsync(new object[] { claim.Kind, claim.BookingId }, CancellationToken.None);
        if (row is not null) row.State = StudioCancellation.Done;
        // the place is free again: booking the same class or session later is allowed
        var bookings = _db.StudioBookings.Where(b => b.ClientKey == claim.ClientKey && b.Kind == kind &&
            (classTarget != null ? b.TargetId == classTarget : b.BookingId == claim.BookingId));
        _db.StudioBookings.RemoveRange(await bookings.ToListAsync(CancellationToken.None));
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
        return new StudioCancelDto(claim.BookingId, "Cancelled");
    }
}
