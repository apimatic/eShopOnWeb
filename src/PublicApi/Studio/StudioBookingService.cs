using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioBookingResult(StudioBookingDto Booking, bool Created);

/// <summary>
/// Books and cancels places in classes and one-to-one sessions. Every write follows the same order: claim in
/// the store, call Mindbody, record the result; a claim for a refused write is released, and a write whose
/// outcome is unknown is settled by reading Mindbody back.
/// </summary>
public class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioCatalogService _catalog;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        SiteClock clock, StudioCatalogService catalog, StudioClientService clients, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _clock = clock;
        _catalog = catalog;
        _clients = clients;
        _logger = logger;
    }

    // ---------------------------------------------------------------- classes

    public async Task<StudioBookingResult> BookClassAsync(string userName, StudioClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null or <= 0)
            throw StudioException.BadRequest("classId is required.");
        return await BookClassCoreAsync(userName, request.ClassId.Value, request, asStaff: false, ct);
    }

    public async Task<StudioBookingResult> AdminBookClassAsync(StudioAdminClassBookingRequest request, CancellationToken ct)
    {
        if (request.ClassId is null or <= 0)
            throw StudioException.BadRequest("classId is required.");
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw StudioException.BadRequest("shopper is required.");

        var shopper = await _users.FindByNameAsync(request.Shopper.Trim()) ?? await _users.FindByEmailAsync(request.Shopper.Trim())
            ?? throw StudioException.NotFound($"Shopper '{request.Shopper}' does not exist.");
        return await BookClassCoreAsync(shopper.UserName!, request.ClassId.Value, request, asStaff: true, ct);
    }

    private async Task<StudioBookingResult> BookClassCoreAsync(string userName, int classId, StudioClientDetails details, bool asStaff, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var cls = await FindClassAsync(classId, zone, publicOnly: !asStaff, ct)
            ?? throw StudioException.NotFound($"Class {classId} is not in the timetable.");
        var dto = StudioCatalogService.ToDto(cls, zone);
        var key = $"{StudioBooking.ClassKind}:{StudioClientService.KeyOf(userName)}:{classId}";

        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, ct);
        if (existing is { State: StudioBooking.BookedState, MindbodyBookingId: not null })
            return new StudioBookingResult(ClassBookingDto(existing, dto), false);

        if (cls.IsCanceled == true)
            throw StudioException.Conflict("This class has been cancelled.");
        if (!asStaff && !StudioCatalogService.IsAttendable(cls))
            throw StudioException.Conflict("This class cannot be booked online.");
        if (dto.StartTime <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict("This class has already started.");
        if (cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity)
            throw StudioException.Conflict("This class is full.");

        string clientId;
        if (asStaff)
        {
            clientId = await _clients.FindActiveAsync(userName, ct) ?? await _clients.EnsureClientAsync(userName, details, ct);
        }
        else
        {
            clientId = await _clients.EnsureClientAsync(userName, details, ct);
        }

        var row = await ClaimAsync(existing, key, userName, StudioBooking.ClassKind, ct, b =>
        {
            b.ClassId = classId;
            b.LocationId = cls.Location?.Id;
            b.StartLocal = SiteClock.Wall(cls.StartDateTime!.Value);
        });
        if (row.State == StudioBooking.BookedState && row.MindbodyBookingId is not null)
            return new StudioBookingResult(ClassBookingDto(row, dto), false);

        // A Pending claim that is not ours may have been made before and left unsettled: ask Mindbody first.
        if (row.State == StudioBooking.PendingState && !_claimedNow.Contains(row.BookingKey))
        {
            var visit = await FindVisitAsync(clientId, classId, row.StartLocal!.Value, zone, ct);
            if (visit is not null)
                return new StudioBookingResult(await RecordClassBookedAsync(row, visit.Id, dto, ct), false);
            if (DateTime.UtcNow - row.CreatedUtc < StudioClientService.Lease)
                throw StudioException.Conflict("This booking is already being processed, try again shortly.");
            await RefreshClaimAsync(row, ct);
        }

        try
        {
            var response = await _gateway.WriteAsync((token, opts, c) => _gateway.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        BookAsDropIn = true,
                        SendEmail = false,
                    },
                }, opts, c), ct);

            var id = response.Visit?.Id;
            if (id is null)
                throw new StudioException(502, "The studio did not confirm the booking.");
            return new StudioBookingResult(await RecordClassBookedAsync(row, id, dto, ct), true);
        }
        catch (StudioException ex) when (ex.IsTransportFailure)
        {
            var visit = await TryAsync(() => FindVisitAsync(clientId, classId, row.StartLocal!.Value, zone, ct));
            if (visit is not null)
                return new StudioBookingResult(await RecordClassBookedAsync(row, visit.Id, dto, ct), true);
            await MarkUnknownAsync(row, ct);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            await ReleaseClaimAsync(row, existing is not null, ct);
            throw;
        }
    }

    private async Task<Class?> FindClassAsync(int classId, TimeZoneInfo zone, bool publicOnly, CancellationToken ct)
    {
        var today = SiteClock.Today(zone);
        var found = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClassIds = new List<int> { classId },
                    RequestStartDateTime = SiteClock.DateParam(today, zone),
                    RequestEndDateTime = SiteClock.DateParam(today.AddDays(StudioCatalogService.MaxSpanDays), zone),
                    RequestHideCanceledClasses = false,
                    RequestSchedulingWindow = publicOnly ? true : null,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.Classes,
            r => r.PaginationResponse?.TotalResults);
        var match = found.FirstOrDefault(c => c.Id == classId && c.StartDateTime is not null && c.EndDateTime is not null);
        return match;
    }

    private async Task<StudioBookingDto> RecordClassBookedAsync(StudioBooking row, long? mindbodyId, StudioClassDto dto, CancellationToken ct)
    {
        row.State = StudioBooking.BookedState;
        row.MindbodyBookingId = mindbodyId;
        row.ConcurrencyToken = Guid.NewGuid();
        await _db.SaveChangesAsync(ct);
        return ClassBookingDto(row, dto);
    }

    private static StudioBookingDto ClassBookingDto(StudioBooking row, StudioClassDto cls) => new(
        row.MindbodyBookingId ?? 0, StudioBooking.ClassKind, "Booked", cls.Id, null, null, cls.LocationId, cls.StartTime, cls.EndTime);

    private async Task<Visit?> FindVisitAsync(string clientId, int classId, DateTime startLocal, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startLocal);
        var visits = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClientApi.GetClientVisits(
                new GetClientVisitsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = SiteClock.DateParam(day, zone),
                    RequestEndDate = SiteClock.DateParam(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.Visits,
            r => r.PaginationResponse?.TotalResults);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && !IsCancelledAction(v.Action?.ToString()));
    }

    private static bool IsCancelledAction(string? action) =>
        action is not null && action.Contains("Cancel", StringComparison.OrdinalIgnoreCase);

    public async Task<StudioBookingDto> CancelClassAsync(string userName, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnBookingAsync(userName, StudioBooking.ClassKind, bookingId, ct);
        if (row.State == StudioBooking.CancelledState)
            return CancelledDto(row);

        var zone = await _clock.ZoneAsync(ct);
        if (row.StartLocal is not null && SiteClock.ToSite(row.StartLocal.Value, zone) <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict("This class has already started, so it can no longer be cancelled.");

        var clientId = await _clients.FindActiveAsync(userName, ct)
            ?? throw StudioException.NotFound("Booking not found.");

        try
        {
            await _gateway.WriteAsync((token, opts, c) => _gateway.Client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = row.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = (int)bookingId,
                        SendEmail = false,
                    },
                }, opts, c), ct);
        }
        catch (StudioException ex) when (ex.IsTransportFailure || ex.StatusCode is >= 400 and < 500)
        {
            // Did it go through anyway (or was it already cancelled)? Read the visit back.
            var settled = await ReadBackAsync(() => FindVisitAsync(clientId, row.ClassId!.Value, row.StartLocal ?? DateTime.UtcNow, zone, ct));
            if (settled == ReadBack.Gone)
                return await MarkCancelledAsync(row, ct);
            throw;
        }

        return await MarkCancelledAsync(row, ct);
    }

    private enum ReadBack { Gone, Present, Unknown }

    private async Task<ReadBack> ReadBackAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read() is null ? ReadBack.Gone : ReadBack.Present;
        }
        catch (StudioException)
        {
            return ReadBack.Unknown;
        }
    }

    // ----------------------------------------------------------- appointments

    public async Task<StudioBookingResult> BookAppointmentAsync(string userName, StudioAppointmentBookingRequest request, CancellationToken ct)
    {
        var missing = new List<string>();
        if (request.SessionTypeId is null or <= 0) missing.Add("sessionTypeId");
        if (request.StaffId is null) missing.Add("staffId");
        if (request.LocationId is null) missing.Add("locationId");
        if (request.StartTime is null) missing.Add("startTime");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Missing: " + string.Join(", ", missing) + ".");

        var zone = await _clock.ZoneAsync(ct);
        var startWall = TimeZoneInfo.ConvertTime(request.StartTime!.Value, zone).DateTime;
        var start = SiteClock.ToSite(startWall, zone);
        if (start <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict("That time has already passed.");

        var typeId = request.SessionTypeId!.Value;
        var staffId = request.StaffId!.Value;
        var locationId = request.LocationId!.Value;

        var key = $"{StudioBooking.AppointmentKind}:{StudioClientService.KeyOf(userName)}:{typeId}:{staffId}:{locationId}:{startWall.Ticks}";
        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, ct);
        if (existing is { State: StudioBooking.BookedState, MindbodyBookingId: not null })
            return new StudioBookingResult(AppointmentDto(existing, start, null), false);

        // The session type must be one the studio offers, and the time one a trainer can take.
        var types = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, opts, c), ct),
            r => r.SessionTypes,
            r => r.PaginationResponse?.TotalResults);
        var type = types.FirstOrDefault(t => t.Id == typeId)
            ?? throw StudioException.NotFound($"Session type {typeId} does not exist.");

        var slot = await FindAvailabilityAsync(typeId, staffId, locationId, startWall, zone, ct)
            ?? throw StudioException.Conflict("No trainer is available at that time.");
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        DateTimeOffset? end = minutes is > 0 ? SiteClock.ToSite(startWall.AddMinutes(minutes.Value), zone) : null;

        var clientId = await _clients.EnsureClientAsync(userName, request, ct);

        var row = await ClaimAsync(existing, key, userName, StudioBooking.AppointmentKind, ct, b =>
        {
            b.SessionTypeId = typeId;
            b.StaffId = staffId;
            b.LocationId = locationId;
            b.StartLocal = startWall;
        });
        if (row.State == StudioBooking.BookedState && row.MindbodyBookingId is not null)
            return new StudioBookingResult(AppointmentDto(row, start, end), false);

        if (row.State == StudioBooking.PendingState && !_claimedNow.Contains(row.BookingKey))
        {
            var found = await FindAppointmentAsync(clientId, typeId, staffId, startWall, zone, ct);
            if (found is not null)
                return new StudioBookingResult(await RecordAppointmentBookedAsync(row, found.Id, start, end, ct), false);
            if (DateTime.UtcNow - row.CreatedUtc < StudioClientService.Lease)
                throw StudioException.Conflict("This booking is already being processed, try again shortly.");
            await RefreshClaimAsync(row, ct);
        }

        try
        {
            var response = await _gateway.WriteAsync((token, opts, c) => _gateway.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = typeId,
                        StaffId = staffId,
                        // Mindbody reads the instant as UTC and stores that clock reading as the site's own time, so the
                        // site wall-clock time is sent with a zero offset.
                        StartDateTime = new DateTimeOffset(startWall, TimeSpan.Zero),
                        SendEmail = false,
                    },
                }, opts, c), ct);

            var id = response.Appointment?.Id;
            if (id is null)
                throw new StudioException(502, "The studio did not confirm the booking.");
            return new StudioBookingResult(await RecordAppointmentBookedAsync(row, id, start, end, ct), true);
        }
        catch (StudioException ex) when (ex.IsTransportFailure)
        {
            var found = await TryAsync(() => FindAppointmentAsync(clientId, typeId, staffId, startWall, zone, ct));
            if (found is not null)
                return new StudioBookingResult(await RecordAppointmentBookedAsync(row, found.Id, start, end, ct), true);
            await MarkUnknownAsync(row, ct);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            await ReleaseClaimAsync(row, existing is not null, ct);
            throw;
        }
    }

    private async Task<Availability?> FindAvailabilityAsync(int typeId, long staffId, int locationId, DateTime startWall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var items = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = new List<int> { typeId },
                    RequestStaffIds = new List<long> { staffId },
                    RequestLocationIds = new List<int> { locationId },
                    RequestStartDate = SiteClock.DateParam(day, zone),
                    RequestEndDate = SiteClock.DateParam(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.Availabilities,
            r => r.PaginationResponse?.TotalResults);

        return items.FirstOrDefault(a =>
            a.StartDateTime is not null
            && a.Staff?.Id == staffId
            && a.Location?.Id == locationId
            && a.StartDateTime.Value.DateTime <= startWall
            && startWall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime
            );
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int typeId, long staffId, DateTime startWall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var list = await _catalog.PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStaffIds = new List<long> { staffId },
                    RequestStartDate = SiteClock.DateParam(day, zone),
                    RequestEndDate = SiteClock.DateParam(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.Appointments,
            r => r.PaginationResponse?.TotalResults);
        return list.FirstOrDefault(a => a.SessionTypeId == typeId && a.StartDateTime?.DateTime == startWall && !IsCancelledStatus(a.Status?.ToString()));
    }

    private static bool IsCancelledStatus(string? status) =>
        status is not null && status.Contains("Cancel", StringComparison.OrdinalIgnoreCase);

    private async Task<StudioBookingDto> RecordAppointmentBookedAsync(StudioBooking row, long? id, DateTimeOffset start, DateTimeOffset? end, CancellationToken ct)
    {
        row.State = StudioBooking.BookedState;
        row.MindbodyBookingId = id;
        row.ConcurrencyToken = Guid.NewGuid();
        await _db.SaveChangesAsync(ct);
        return AppointmentDto(row, start, end);
    }

    private static StudioBookingDto AppointmentDto(StudioBooking row, DateTimeOffset start, DateTimeOffset? end) => new(
        row.MindbodyBookingId ?? 0, StudioBooking.AppointmentKind, "Booked", null, row.SessionTypeId, row.StaffId, row.LocationId, start, end);

    public async Task<StudioBookingDto> CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnBookingAsync(userName, StudioBooking.AppointmentKind, bookingId, ct);
        if (row.State == StudioBooking.CancelledState)
            return CancelledDto(row);

        var zone = await _clock.ZoneAsync(ct);
        if (row.StartLocal is not null && SiteClock.ToSite(row.StartLocal.Value, zone) <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict("This session has already started, so it can no longer be cancelled.");

        try
        {
            await _gateway.WriteAsync((token, opts, c) => _gateway.Client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, opts, c), ct);
        }
        catch (StudioException ex) when (ex.IsTransportFailure || ex.StatusCode is >= 400 and < 500)
        {
            var settled = await ReadBackAsync(async () =>
            {
                var r = await _gateway.ReadAsync((token, opts, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
                    new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = token,
                        RequestAppointmentIds = new List<int> { (int)bookingId },
                        RequestStartDate = SiteClock.DateParam(DateOnly.FromDateTime(row.StartLocal ?? DateTime.UtcNow), zone),
                        RequestEndDate = SiteClock.DateParam(DateOnly.FromDateTime(row.StartLocal ?? DateTime.UtcNow), zone),
                    }, opts, c), ct);
                return r.Appointments?.FirstOrDefault(a => a.Id == bookingId && !IsCancelledStatus(a.Status?.ToString()));
            });
            if (settled == ReadBack.Gone)
                return await MarkCancelledAsync(row, ct);
            throw;
        }

        return await MarkCancelledAsync(row, ct);
    }

    // ----------------------------------------------------------------- ledger

    private readonly HashSet<string> _claimedNow = new();

    private async Task<StudioBooking> FindOwnBookingAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var userKey = StudioClientService.KeyOf(userName);
        return await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.UserKey == userKey && b.Kind == kind && b.MindbodyBookingId == bookingId, ct)
            ?? throw StudioException.NotFound("Booking not found.");
    }

    /// <summary>
    /// Takes the claim on a booking key before Mindbody is called. A second concurrent claim is refused by the
    /// store (primary key, or the concurrency token when re-claiming a cancelled booking) and gets the winner's row.
    /// </summary>
    private async Task<StudioBooking> ClaimAsync(StudioBooking? existing, string key, string userName, string kind,
        CancellationToken ct, Action<StudioBooking> fill)
    {
        StudioBooking row;
        if (existing is null)
        {
            row = new StudioBooking { BookingKey = key, UserKey = StudioClientService.KeyOf(userName), Kind = kind, State = StudioBooking.PendingState };
            fill(row);
            _db.StudioBookings.Add(row);
        }
        else if (existing.State == StudioBooking.CancelledState)
        {
            row = existing;
            row.State = StudioBooking.PendingState;
            row.MindbodyBookingId = null;
            row.CreatedUtc = DateTime.UtcNow;
            row.ConcurrencyToken = Guid.NewGuid();
            fill(row);
        }
        else
        {
            return existing;
        }

        try
        {
            await _db.SaveChangesAsync(ct);
            _claimedNow.Add(key);
            return row;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            var winner = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == key, ct)
                ?? throw StudioException.Conflict("This booking is already being processed, try again shortly.");
            if (winner.State == StudioBooking.BookedState)
                return winner;
            throw StudioException.Conflict("This booking is already being processed, try again shortly.");
        }
    }

    private async Task RefreshClaimAsync(StudioBooking row, CancellationToken ct)
    {
        row.CreatedUtc = DateTime.UtcNow;
        row.ConcurrencyToken = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
            _claimedNow.Add(row.BookingKey);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("This booking is already being processed, try again shortly.");
        }
    }

    private async Task ReleaseClaimAsync(StudioBooking row, bool hadHistory, CancellationToken ct)
    {
        if (hadHistory)
        {
            row.State = StudioBooking.CancelledState;
            row.MindbodyBookingId = null;
            row.ConcurrencyToken = Guid.NewGuid();
        }
        else
        {
            _db.StudioBookings.Remove(row);
        }

        await SaveQuietlyAsync(ct);
    }

    private async Task MarkUnknownAsync(StudioBooking row, CancellationToken ct)
    {
        // Stays Pending, but old enough that the next request for the same booking settles it by reading Mindbody.
        row.CreatedUtc = DateTime.UtcNow - StudioClientService.Lease - StudioClientService.Lease;
        row.ConcurrencyToken = Guid.NewGuid();
        await SaveQuietlyAsync(ct);
        _claimedNow.Remove(row.BookingKey);
    }

    private async Task<StudioBookingDto> MarkCancelledAsync(StudioBooking row, CancellationToken ct)
    {
        row.State = StudioBooking.CancelledState;
        row.ConcurrencyToken = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request cancelled it at the same moment: the outcome is the same.
            _db.ChangeTracker.Clear();
        }

        return CancelledDto(row);
    }

    private static StudioBookingDto CancelledDto(StudioBooking row) => new(
        row.MindbodyBookingId ?? 0, row.Kind, "Cancelled", row.ClassId, row.SessionTypeId, row.StaffId, row.LocationId, null, null);

    private async Task SaveQuietlyAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbUpdateConcurrencyException)
        {
            _logger.LogWarning(ex, "Could not update a studio booking claim.");
            _db.ChangeTracker.Clear();
        }
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (StudioException)
        {
            return null;
        }
    }
}
