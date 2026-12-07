using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

/// <summary>Studio features: classes, session times, bookings, cancellations, trainers.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxRangeDays = 366;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioDirectory _directory;
    private readonly StudioClientService _clients;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioService> _logger;

    public StudioService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioDirectory directory, StudioClientService clients, ILogger<StudioService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _directory = directory;
        _clients = clients;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private string SiteId => _gateway.Settings.SiteId;

    // ------------------------------------------------------------------ classes

    public async Task<ListClassesResponse> ListClassesAsync(string? from, string? to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        ResolveRange(from, to, TimeZoneInfo.Utc, defaultDays: 7); // bad input is refused before Mindbody is asked anything
        var snap = await _directory.GetAsync(ct);
        var tz = snap.TimeZone;

        var (fromDate, toDate) = ResolveRange(from, to, tz, defaultDays: 7);
        var fromWall = fromDate.ToDateTime(TimeOnly.MinValue);
        var toWallExclusive = toDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var now = _clock.GetUtcNow();

        var (classes, truncated) = await ReadClassesAsync(fromDate, toDate, null, schedulingWindowOnly: true, tz, ct);

        var result = new ListClassesResponse
        {
            From = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            To = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Truncated = truncated
        };
        foreach (var c in classes.OrderBy(c => c.StartDateTime))
        {
            if (c.StartDateTime is not { } s || c.EndDateTime is not { } e)
            {
                continue;
            }
            if (s.DateTime < fromWall || s.DateTime >= toWallExclusive)
            {
                continue;
            }
            var end = StudioTime.FromWall(e, tz);
            if (!IsOffered(c) || end <= now)
            {
                continue;
            }
            result.Classes.Add(ToDto(c, tz));
        }
        return result;
    }

    /// <summary>The classes a shopper can attend: shown to clients, not cancelled, with a place left.</summary>
    private static bool IsOffered(Class c) =>
        c.Active == true && c.IsCanceled != true && c.IsAvailable != false && !IsFull(c);

    private static bool IsFull(Class c) =>
        (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) ||
        (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity);

    private static StudioClassDto ToDto(Class c, TimeZoneInfo tz)
    {
        int? spots = null;
        if (c.WebCapacity is > 0)
        {
            spots = Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0));
        }
        else if (c.MaxCapacity is > 0)
        {
            spots = Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
        }
        return new StudioClassDto
        {
            Id = c.Id ?? 0,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = StudioTime.Iso(StudioTime.FromWall(c.StartDateTime!.Value, tz)),
            EndTime = StudioTime.Iso(StudioTime.FromWall(c.EndDateTime!.Value, tz)),
            Location = c.Location == null ? null : new StudioLocationDto { Id = c.Location.Id, Name = c.Location.Name },
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsRemaining = spots
        };
    }

    private async Task<(List<Class> Classes, bool Truncated)> ReadClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, bool schedulingWindowOnly, TimeZoneInfo tz, CancellationToken ct)
    {
        var all = new List<Class>();
        int offset = 0;
        for (int page = 0; page < MaxPages; page++)
        {
            int pageOffset = offset;
            var response = await _gateway.CallAsync(t => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestStartDateTime = StudioTime.DayToWire(from.ToDateTime(TimeOnly.MinValue), tz),
                RequestEndDateTime = StudioTime.DayToWire(to.ToDateTime(TimeOnly.MinValue), tz),
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindowOnly ? true : null,
                RequestLimit = PageSize,
                RequestOffset = pageOffset
            }, cancellationToken: ct), ct);

            var items = response.Classes ?? [];
            all.AddRange(items);
            offset += items.Count;
            int total = response.PaginationResponse?.TotalResults ?? 0;
            if (items.Count == 0 || offset >= total)
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    private async Task<Class> GetClassAsync(int classId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = StudioTime.TodayAt(tz, _clock);
        var (classes, _) = await ReadClassesAsync(today.AddDays(-1), today.AddDays(MaxRangeDays), [classId],
            schedulingWindowOnly: false, tz, ct);
        return classes.FirstOrDefault(c => c.Id == classId)
               ?? throw new StudioException(404, $"There is no class {classId} in the studio's timetable.");
    }

    // ------------------------------------------------------------------ session times

    public async Task<ListSlotsResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        if (sessionTypeId is null or <= 0)
        {
            throw new StudioException(400, "sessionTypeId is required.");
        }

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new StudioException(400, "from and to are required dates (yyyy-MM-dd).");
        }
        ResolveRange(from, to, TimeZoneInfo.Utc, defaultDays: 0);
        var snap = await _directory.GetAsync(ct);
        var tz = snap.TimeZone;
        var (fromDate, toDate) = ResolveRange(from, to, tz, defaultDays: 0);

        var type = GetAppointmentType(snap, sessionTypeId.Value);
        var grid = await ReadSessionGridAsync(type.Id!.Value, ct);
        int minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var result = new ListSlotsResponse
        {
            SessionTypeId = sessionTypeId.Value,
            SessionTypeName = type.Name,
            From = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            To = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                result.Slots.Add(new StudioSlotDto
                {
                    StartTime = StudioTime.Iso(StudioTime.FromWall(wall, tz)),
                    EndTime = StudioTime.Iso(StudioTime.FromWall(wall.AddMinutes(minutes), tz))
                });
            }
        }
        return result;
    }

    private static SessionType GetAppointmentType(StudioDirectory.Snapshot snap, int sessionTypeId)
    {
        var type = snap.SessionTypes.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type == null)
        {
            throw new StudioException(404, $"There is no session type {sessionTypeId} at this studio.");
        }
        if (type.Type?.Is("Appointment") != true)
        {
            throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session type.");
        }
        return type;
    }

    /// <summary>Start times of day on which the session type can start, whether or not a trainer is free.</summary>
    private async Task<List<TimeSpan>> ReadSessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.CallAsync(t => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId]
            }, cancellationToken: ct), ct);

        var texts = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? [];
        var grid = new SortedSet<TimeSpan>();
        foreach (var text in texts)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) && span >= TimeSpan.Zero && span < TimeSpan.FromDays(1))
            {
                grid.Add(span);
            }
            else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                grid.Add(dt.TimeOfDay);
            }
            else
            {
                throw new StudioException(502, "The studio service returned session times that could not be read.");
            }
        }
        return grid.ToList();
    }

    // ------------------------------------------------------------------ book a class

    public async Task<(BookingResponse Booking, bool Created)> BookClassAsync(string userName, BookClassRequest request,
        CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        var snap = await _directory.GetAsync(ct);
        var klass = await GetClassAsync(request.ClassId, snap.TimeZone, ct);
        EnsureBookableByShopper(klass, snap.TimeZone);

        string clientId = await _clients.EnsureClientAsync(userName, request, ct);
        return await BookClassCoreAsync(userName, clientId, klass, snap.TimeZone, ct);
    }

    public async Task<(BookingResponse Booking, bool Created)> AdminBookClassAsync(AdminBookClassRequest request,
        CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        if (string.IsNullOrWhiteSpace(request.Shopper))
        {
            throw new StudioException(400, "shopper is required.");
        }

        var user = await _users.FindByNameAsync(request.Shopper.Trim()) ?? await _users.FindByEmailAsync(request.Shopper.Trim());
        if (user?.UserName == null)
        {
            throw new StudioException(404, $"There is no shopper '{request.Shopper}'.");
        }

        var snap = await _directory.GetAsync(ct);
        var klass = await GetClassAsync(request.ClassId, snap.TimeZone, ct);
        // The timetable is open to the front desk: classes hidden from shoppers can be booked, cancelled or past ones cannot.
        if (klass.IsCanceled == true)
        {
            throw new StudioException(409, "That class has been cancelled.");
        }
        if (klass.EndDateTime is { } e && StudioTime.FromWall(e, snap.TimeZone) <= _clock.GetUtcNow())
        {
            throw new StudioException(409, "That class is over.");
        }

        string? clientId = await _clients.FindClientIdAsync(user.UserName, ct);
        if (clientId == null)
        {
            if (request.HomeLocationId is null)
            {
                throw new StudioException(422,
                    "This shopper has no studio profile yet: provide their studio details (homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone, referralSource) to create it.");
            }
            clientId = await _clients.EnsureClientAsync(user.UserName, request, ct);
        }

        return await BookClassCoreAsync(user.UserName, clientId, klass, snap.TimeZone, ct);
    }

    private void EnsureBookableByShopper(Class klass, TimeZoneInfo tz)
    {
        // The same rules as the class list: a shopper can only book what the list offers.
        if (klass.Active != true || klass.IsCanceled == true)
        {
            throw new StudioException(404, $"There is no class {klass.Id} open for booking.");
        }
        if (klass.EndDateTime is { } e && StudioTime.FromWall(e, tz) <= _clock.GetUtcNow())
        {
            throw new StudioException(409, "That class is over.");
        }
        if (IsFull(klass))
        {
            throw new StudioException(409, "That class is full.");
        }
        if (klass.IsAvailable == false)
        {
            throw new StudioException(409, "That class cannot be booked right now.");
        }
    }

    private async Task<(BookingResponse, bool)> BookClassCoreAsync(string userName, string clientId, Class klass, TimeZoneInfo tz,
        CancellationToken ct)
    {
        int classId = klass.Id!.Value;
        var start = StudioTime.FromWall(klass.StartDateTime!.Value, tz);
        var end = StudioTime.FromWall(klass.EndDateTime!.Value, tz);

        var (row, owned, takeover) = await ClaimAsync(userName, StudioBookingKind.Class, classId.ToString(CultureInfo.InvariantCulture),
            clientId, classId, start, end, ct);
        if (!owned)
        {
            return (ToClassResponse(row, tz), false);
        }

        try
        {
            long? visitId = takeover ? (await FindClassVisitAsync(clientId, classId, klass.StartDateTime.Value.DateTime, tz, ct)) : null;
            if (visitId == null)
            {
                var response = await _gateway.CallAsync(t => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false, SendEmail = false }
                }, cancellationToken: ct), ct, isWrite: true);

                if (response.Visit?.WaitlistEntryId != null)
                {
                    throw new StudioException(409, "That class is full.");
                }
                visitId = response.Visit?.Id;
                visitId ??= await FindClassVisitAsync(clientId, classId, klass.StartDateTime.Value.DateTime, tz, ct);
            }
            if (visitId == null)
            {
                throw new StudioException(502, "The studio service did not confirm the booking.", unknownOutcome: true);
            }

            await ConfirmAsync(row, visitId.Value);
            _logger.LogInformation("Class {ClassId} booked for {ClientId}: booking {BookingId}", classId, clientId, visitId);
            return (ToClassResponse(row, tz), true);
        }
        catch (StudioException ex)
        {
            // Settle by re-reading before reporting anything: the studio may already hold the booking.
            long? found = null;
            try
            {
                using var cts = MindbodyGateway.BudgetFor(CancellationToken.None);
                found = await FindClassVisitAsync(clientId, classId, klass.StartDateTime!.Value.DateTime, tz, cts.Token);
            }
            catch (StudioException)
            {
            }

            if (found != null)
            {
                await ConfirmAsync(row, found.Value);
                return (ToClassResponse(row, tz), true);
            }
            await ReleaseAsync(row);
            if (ex.UnknownOutcome)
            {
                throw new StudioException(ex.StatusCode, ex.Message + " Nothing was booked, please try again.", ex);
            }
            throw;
        }
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTime classWallStart, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = StudioTime.DayToWire(classWallStart.Date, tz);
        var response = await _gateway.CallAsync(t => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientId = clientId,
            RequestStartDate = day,
            RequestEndDate = day,
            RequestLimit = 200
        }, cancellationToken: ct), ct);
        return response.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true)?.Id;
    }

    private BookingResponse ToClassResponse(StudioBooking row, TimeZoneInfo tz) => new()
    {
        BookingId = row.MindbodyBookingId ?? 0,
        Kind = StudioBookingKind.Class,
        ClassId = row.MindbodyClassId,
        StartTime = StudioTime.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz)),
        EndTime = StudioTime.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), tz))
    };

    // ------------------------------------------------------------------ book a one-to-one session

    public async Task<(BookingResponse Booking, bool Created)> BookAppointmentAsync(string userName, BookAppointmentRequest request,
        CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        var snap = await _directory.GetAsync(ct);
        var tz = snap.TimeZone;

        if (request.SessionTypeId <= 0)
        {
            throw new StudioException(400, "sessionTypeId is required.");
        }
        var type = GetAppointmentType(snap, request.SessionTypeId);
        var start = ParseInstant(request.StartTime, tz);
        if (start <= _clock.GetUtcNow())
        {
            throw new StudioException(409, "That session time has already passed.");
        }
        var startWall = StudioTime.WallOf(start, tz);

        // The time has to be one the studio offers for this session type.
        var grid = await ReadSessionGridAsync(type.Id!.Value, ct);
        if (!grid.Contains(startWall.TimeOfDay))
        {
            throw new StudioException(409, "That is not a time a session of this type can start.");
        }

        string clientId = await _clients.EnsureClientAsync(userName, request, ct);
        int locationId = request.LocationId ?? await HomeLocationAsync(userName, snap, ct);
        if (!snap.Locations.Any(l => l.Id == locationId))
        {
            throw new StudioException(400, $"locationId {locationId} is not one of the studio's locations.");
        }

        var availability = await FindAvailabilityAsync(type.Id.Value, locationId, startWall, request.StaffId, tz, ct);
        long staffId = availability.Staff!.Id!.Value;
        int minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var end = StudioTime.FromWall(startWall.AddMinutes(minutes), tz);

        string target = string.Create(CultureInfo.InvariantCulture,
            $"{type.Id}|{locationId}|{start.UtcDateTime:yyyyMMddTHHmm}");
        var (row, owned, takeover) = await ClaimAsync(userName, StudioBookingKind.Appointment, target, clientId, null, start, end, ct);
        if (!owned)
        {
            return (ToAppointmentResponse(row, tz, type.Id.Value, locationId, staffId), false);
        }

        try
        {
            Appointment? appointment = takeover
                ? await FindAppointmentAsync(clientId, type.Id.Value, startWall, null, tz, ct)
                : null;
            if (appointment == null)
            {
                var response = await _gateway.CallAsync(t => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = type.Id.Value,
                        StaffId = staffId,
                        StartDateTime = StudioTime.WallToWire(startWall),
                        SendEmail = false
                    }
                }, cancellationToken: ct), ct, isWrite: true);
                appointment = response.Appointment;
                appointment ??= await FindAppointmentAsync(clientId, type.Id.Value, startWall, null, tz, ct);
            }
            if (appointment?.Id == null)
            {
                throw new StudioException(502, "The studio service did not confirm the booking.", unknownOutcome: true);
            }

            await ConfirmAsync(row, appointment.Id.Value);
            _logger.LogInformation("Session type {SessionTypeId} booked for {ClientId}: appointment {BookingId}", type.Id, clientId,
                appointment.Id);
            return (ToAppointmentResponse(row, tz, type.Id.Value, locationId, staffId), true);
        }
        catch (StudioException ex)
        {
            Appointment? found = null;
            try
            {
                using var cts = MindbodyGateway.BudgetFor(CancellationToken.None);
                found = await FindAppointmentAsync(clientId, type.Id.Value, startWall, null, tz, cts.Token);
            }
            catch (StudioException)
            {
            }

            if (found?.Id != null)
            {
                await ConfirmAsync(row, found.Id.Value);
                return (ToAppointmentResponse(row, tz, type.Id.Value, locationId, staffId), true);
            }
            await ReleaseAsync(row);
            if (ex.UnknownOutcome)
            {
                throw new StudioException(ex.StatusCode, ex.Message + " Nothing was booked, please try again.", ex);
            }
            throw;
        }
    }

    private async Task<int> HomeLocationAsync(string userName, StudioDirectory.Snapshot snap, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is { HomeLocationId: > 0 })
        {
            return row.HomeLocationId;
        }
        return snap.Locations.Count == 1 && snap.Locations[0].Id is { } only
            ? only
            : throw new StudioException(400, "locationId is required.");
    }

    private async Task<Availability> FindAvailabilityAsync(int sessionTypeId, int locationId, DateTime startWall, long? staffId,
        TimeZoneInfo tz, CancellationToken ct)
    {
        var day = StudioTime.DayToWire(startWall.Date, tz);
        var response = await _gateway.CallAsync(t => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId],
            RequestStaffIds = staffId is null ? null : [staffId.Value],
            RequestStartDate = day,
            RequestEndDate = day,
            RequestLimit = 200
        }, cancellationToken: ct), ct);

        var match = (response.Availabilities ?? []).FirstOrDefault(a =>
            a.Staff?.Id != null
            && (staffId == null || a.Staff.Id == staffId)
            && a.Location?.Id == locationId
            && a.StartDateTime is { } s && a.EndDateTime is { } e
            && s.DateTime <= startWall
            && startWall <= (a.BookableEndDateTime ?? e).DateTime);
        return match ?? throw new StudioException(409,
            staffId == null ? "No trainer is free at that time." : "That trainer is not free at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime startWall, long? appointmentId,
        TimeZoneInfo tz, CancellationToken ct)
    {
        var day = StudioTime.DayToWire(startWall.Date, tz);
        var response = await _gateway.CallAsync(t => _gateway.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = 200
            }, cancellationToken: ct), ct);
        return response.Appointments?.FirstOrDefault(a =>
            (appointmentId != null ? a.Id == appointmentId : a.SessionTypeId == sessionTypeId && a.StartDateTime?.DateTime == startWall)
            && !IsCancelled(a));
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status?.Is("Cancelled") == true || a.Status?.Is("LateCancelled") == true;

    private BookingResponse ToAppointmentResponse(StudioBooking row, TimeZoneInfo tz, int sessionTypeId, int locationId, long staffId) => new()
    {
        BookingId = row.MindbodyBookingId ?? 0,
        Kind = StudioBookingKind.Appointment,
        SessionTypeId = sessionTypeId,
        LocationId = locationId,
        StaffId = staffId,
        StartTime = StudioTime.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz)),
        EndTime = StudioTime.Iso(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), tz))
    };

    // ------------------------------------------------------------------ cancel

    public async Task<CancelBookingResponse> CancelAsync(string userName, string kind, long bookingId, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        var snap = await _directory.GetAsync(ct);

        for (int attempt = 0; attempt < 25; attempt++)
        {
            // Only the shopper's own bookings are visible: anything else is "not found".
            var row = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (row == null)
            {
                throw new StudioException(404, "You have no such booking.");
            }

            switch (row.State)
            {
                case StudioBookingState.Cancelled:
                    return new CancelBookingResponse { BookingId = bookingId };
                case StudioBookingState.Pending:
                case StudioBookingState.Cancelling:
                    await Task.Delay(400, ct);
                    continue;
            }

            if (DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc) <= _clock.GetUtcNow())
            {
                throw new StudioException(409, "That booking has already started and can no longer be cancelled.");
            }

            // Whoever flips Confirmed -> Cancelling owns the cancellation; a resent request lands in the cases above.
            if (!await TryTransitionAsync(row, StudioBookingState.Cancelling, null))
            {
                continue;
            }

            try
            {
                if (kind == StudioBookingKind.Class)
                {
                    await CancelClassAsync(row, bookingId, snap.TimeZone, ct);
                }
                else
                {
                    await CancelAppointmentAsync(row, bookingId, snap.TimeZone, ct);
                }
                row.State = StudioBookingState.Cancelled;
                row.Version = Guid.NewGuid();
                row.UpdatedUtc = _clock.GetUtcNow().UtcDateTime;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Booking {BookingId} ({Kind}) cancelled", bookingId, kind);
                return new CancelBookingResponse { BookingId = bookingId };
            }
            catch (StudioException)
            {
                // Not cancelled (refused or unknown): the booking stands, the shopper may try again.
                row.State = StudioBookingState.Confirmed;
                row.Version = Guid.NewGuid();
                row.UpdatedUtc = _clock.GetUtcNow().UtcDateTime;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        throw new StudioException(409, "Your cancellation is being processed, please check again in a moment.");
    }

    private async Task CancelClassAsync(StudioBooking row, long bookingId, TimeZoneInfo tz, CancellationToken ct)
    {
        int classId = row.MindbodyClassId ?? throw new StudioException(404, "You have no such booking.");
        var wallStart = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz).DateTime;
        try
        {
            await _gateway.CallAsync(t => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = classId,
                    ClientId = row.MindbodyClientId,
                    VisitId = bookingId is > 0 and <= int.MaxValue ? (int)bookingId : null,
                    SendEmail = false
                }
            }, cancellationToken: ct), ct, isWrite: true);
        }
        catch (StudioException ex)
        {
            // Settle by re-reading: if the visit is gone the cancellation did happen.
            long? still;
            try
            {
                using var cts = MindbodyGateway.BudgetFor(CancellationToken.None);
                still = await FindClassVisitAsync(row.MindbodyClientId, classId, wallStart, tz, cts.Token);
            }
            catch (StudioException)
            {
                throw ex;
            }
            if (still == bookingId)
            {
                throw;
            }
        }
    }

    private async Task CancelAppointmentAsync(StudioBooking row, long bookingId, TimeZoneInfo tz, CancellationToken ct)
    {
        var wallStart = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), tz).DateTime;
        try
        {
            await _gateway.CallAsync(t => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false }
            }, cancellationToken: ct), ct, isWrite: true);
        }
        catch (StudioException ex)
        {
            Appointment? still;
            try
            {
                using var cts = MindbodyGateway.BudgetFor(CancellationToken.None);
                still = await FindAppointmentAsync(row.MindbodyClientId, 0, wallStart, bookingId, tz, cts.Token);
            }
            catch (StudioException)
            {
                throw ex;
            }
            if (still != null)
            {
                throw;
            }
        }
    }

    // ------------------------------------------------------------------ trainers

    public async Task<ListTrainersResponse> ListTrainersAsync(CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.BudgetFor(requestAborted);
        var ct = budget.Token;
        var result = new ListTrainersResponse();
        int offset = 0;
        for (int page = 0; page < MaxPages; page++)
        {
            int pageOffset = offset;
            var response = await _gateway.CallAsync(t => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestLimit = PageSize,
                RequestOffset = pageOffset
            }, cancellationToken: ct), ct);

            var items = response.StaffMembers ?? [];
            foreach (var s in items)
            {
                // Mindbody's built-in pseudo staff (negative ids) and non-teaching staff are not trainers.
                if (s.Id is < 0 || (s.AppointmentInstructor != true && s.ClassTeacher != true))
                {
                    continue;
                }
                result.Trainers.Add(new TrainerDto
                {
                    Id = s.Id,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    Name = s.Name,
                    DisplayName = s.DisplayName,
                    Email = s.Email,
                    HomePhone = s.HomePhone,
                    MobilePhone = s.MobilePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                    IsMale = s.IsMale,
                    Active = s.Active,
                    AppointmentInstructor = s.AppointmentInstructor,
                    ClassTeacher = s.ClassTeacher
                });
            }
            offset += items.Count;
            int total = response.PaginationResponse?.TotalResults ?? 0;
            if (items.Count == 0 || offset >= total)
            {
                return result;
            }
        }
        result.Truncated = true;
        return result;
    }

    // ------------------------------------------------------------------ claims

    private async Task<(StudioBooking Row, bool Owned, bool Takeover)> ClaimAsync(string userName, string kind, string target,
        string clientId, int? classId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            var existing = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.TargetKey == target, ct);
            var now = _clock.GetUtcNow().UtcDateTime;

            if (existing == null)
            {
                // The claim is its own write, made before Mindbody is called: the key rejects the second caller.
                var row = new StudioBooking
                {
                    UserName = userName,
                    Kind = kind,
                    TargetKey = target,
                    State = StudioBookingState.Pending,
                    MindbodyClassId = classId,
                    MindbodyClientId = clientId,
                    StartUtc = start.UtcDateTime,
                    EndUtc = end.UtcDateTime,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    Version = Guid.NewGuid()
                };
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (row, true, false);
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    // The key rejected the second claim (the provider may raise it as a plain duplicate-key error).
                    _db.Entry(row).State = EntityState.Detached;
                    continue;
                }
            }

            switch (existing.State)
            {
                case StudioBookingState.Confirmed:
                    return (existing, false, false);

                case StudioBookingState.Cancelled:
                    if (await TryTransitionAsync(existing, StudioBookingState.Pending, r =>
                        {
                            r.MindbodyBookingId = null;
                            r.MindbodyClientId = clientId;
                            r.MindbodyClassId = classId;
                            r.StartUtc = start.UtcDateTime;
                            r.EndUtc = end.UtcDateTime;
                        }))
                    {
                        return (existing, true, false);
                    }
                    continue;

                case StudioBookingState.Pending when now - existing.UpdatedUtc > StaleClaim:
                    // The earlier attempt died with its outcome unknown: take it over and re-read Mindbody first.
                    if (await TryTransitionAsync(existing, StudioBookingState.Pending, r => r.MindbodyClientId = clientId))
                    {
                        return (existing, true, true);
                    }
                    continue;

                default:
                    // Pending / Cancelling by someone else: wait for them to finish.
                    await Task.Delay(400, ct);
                    continue;
            }
        }
        throw new StudioException(409, "That booking is already being processed, please check again in a moment.");
    }

    /// <summary>Moves a booking to a new state; exactly one concurrent caller wins (version token).</summary>
    private async Task<bool> TryTransitionAsync(StudioBooking existing, StudioBookingState to, Action<StudioBooking>? mutate)
    {
        _db.StudioBookings.Attach(existing);
        existing.State = to;
        existing.Version = Guid.NewGuid();
        existing.UpdatedUtc = _clock.GetUtcNow().UtcDateTime;
        mutate?.Invoke(existing);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(existing).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ConfirmAsync(StudioBooking row, long mindbodyBookingId)
    {
        row.State = StudioBookingState.Confirmed;
        row.MindbodyBookingId = mindbodyBookingId;
        row.Version = Guid.NewGuid();
        row.UpdatedUtc = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Mindbody refused or nothing was booked: free the claim so the shopper can try again.</summary>
    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the booking claim");
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    // ------------------------------------------------------------------ input helpers

    private (DateOnly From, DateOnly To) ResolveRange(string? from, string? to, TimeZoneInfo tz, int defaultDays)
    {
        var today = StudioTime.TodayAt(tz, _clock);
        DateOnly f = string.IsNullOrWhiteSpace(from) ? today : ParseDate(from, "from");
        DateOnly t = string.IsNullOrWhiteSpace(to) ? f.AddDays(defaultDays) : ParseDate(to, "to");
        if (t < f)
        {
            throw new StudioException(400, "from must not be after to.");
        }
        if (t.DayNumber - f.DayNumber >= MaxRangeDays)
        {
            throw new StudioException(400, $"The range can span at most {MaxRangeDays} days.");
        }
        return (f, t);
    }

    private static DateOnly ParseDate(string value, string name)
    {
        string text = value.Trim();
        if (text.Length >= 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date))
        {
            return date;
        }
        throw new StudioException(400, $"{name} must be a date written as yyyy-MM-dd.");
    }

    private static DateTimeOffset ParseInstant(string? text, TimeZoneInfo tz)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new StudioException(400, "startTime is required.");
        }
        string value = text.Trim();
        bool hasOffset = value.EndsWith('Z') || value.EndsWith('z') ||
                         System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d{2}:?\d{2}$");
        if (!hasOffset || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            throw new StudioException(400, "startTime must be an ISO-8601 date-time with its UTC offset, e.g. 2026-12-08T09:00:00-08:00.");
        }
        return parsed;
    }
}
