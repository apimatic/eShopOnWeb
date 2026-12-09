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
using MindbodyPublicApi;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioBookingDto(string BookingId, string Type, int? ClassId, string? Name, int? SessionTypeId, int? LocationId,
    long? StaffId, string StartTime, string EndTime, string Status);

/// <summary>
/// Books and cancels. Every write follows: claim (insert-or-fail on a primary key) → Mindbody call → record the
/// result on the claim. A repeated request waits for the first one's result and returns the same success.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly System.Text.RegularExpressions.Regex WithOffset =
        new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+-]\d\d:\d\d)$");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly CatalogContext _db;
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly StudioReferenceData _reference;
    private readonly StudioCatalog _catalog;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioBookingService> _logger;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    public StudioBookingService(CatalogContext db, MindbodyPublicApiClient client, MindbodyGateway gateway,
        StudioReferenceData reference, StudioCatalog catalog, StudioClientService clients, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _client = client;
        _gateway = gateway;
        _reference = reference;
        _catalog = catalog;
        _clients = clients;
        _logger = logger;
    }

    // ==== classes =======================================================================================

    /// <param name="admin">A front-desk booking: any class still on the timetable, whether or not shoppers can see it.</param>
    public async Task<StudioBookingDto> BookClassAsync(string shopperUserName, int? classId, StudioClientDetails? details,
        bool admin, CancellationToken ct)
    {
        if (classId is null or <= 0) throw new StudioException(400, "classId is required.");
        var time = await _reference.GetTimeAsync(ct);

        var (classes, _, _) = await _catalog.FetchClassesAsync(time.Today, time.Today.AddDays(366), classId, null, !admin, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null || cls.EndDateTime is null)
            throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
        if (cls.IsCanceled == true)
            throw new StudioException(409, "That class has been cancelled.");
        if (StudioTime.Wall(cls.StartDateTime.Value) <= time.LocalNow)
            throw new StudioException(409, "That class has already started.");
        if (!admin && !StudioCatalog.IsAttendable(cls, time))
            throw new StudioException(409, "That class is not open for booking.");
        if (StudioCatalog.SpotsLeft(cls) is 0)
            throw new StudioException(409, "That class is full.");

        var clientId = await _clients.EnsureClientAsync(shopperUserName, details, allowCreate: !admin, ct);
        var identity = StudioClientService.IdentityKey(shopperUserName);

        var dto = new StudioBookingDto("", StudioBooking.Class, classId, cls.ClassDescription?.Name, null, cls.Location?.Id,
            cls.Staff?.Id, time.Render(cls.StartDateTime.Value), time.Render(cls.EndDateTime.Value), StudioBooking.Booked);
        var day = DateOnly.FromDateTime(StudioTime.Wall(cls.StartDateTime.Value));

        return await RunBookingAsync($"class:{identity}:{classId}", StudioBooking.Class, identity, clientId, classId.Value,
            StudioTime.Wall(cls.StartDateTime.Value),
            reconcile: async () =>
            {
                var visit = (await ReadScheduleAsync(clientId, day, ct))
                    .FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null);
                return visit is null ? null : dto with { BookingId = visit.Id!.Value.ToString(CultureInfo.InvariantCulture) };
            },
            write: async () =>
            {
                var response = await _gateway.StaffAsync("AddClientToClass", (token, c) => _client.ClassApi.AddClientToClass(
                    new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                    {
                        SiteId = _reference.SiteId,
                        Authorization = token,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value, Waitlist = false, SendEmail = false },
                    }, cancellationToken: c), ct);
                var visit = response.Visit;
                if (visit?.WaitlistEntryId is not null)
                    throw new StudioException(409, "That class is full.");
                if (visit?.Id is null)
                    throw new StudioException(502, "The studio did not confirm the booking.", true);
                return dto with { BookingId = visit.Id.Value.ToString(CultureInfo.InvariantCulture) };
            },
            ct);
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly day, CancellationToken ct)
    {
        var all = new List<VisitWithWaitlistInfo>();
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = all.Count;
            var response = await _gateway.StaffAsync("GetClientSchedule", (token, c) => _client.ClientApi.GetClientSchedule(
                new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
                {
                    SiteId = _reference.SiteId, Authorization = token, RequestClientId = clientId,
                    RequestStartDate = StudioTime.DateArg(day.AddDays(-1)), RequestEndDate = StudioTime.DateArg(day.AddDays(1)),
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.Visits ?? [];
            all.AddRange(items);
            if (items.Count == 0 || all.Count >= (response.PaginationResponse?.TotalResults ?? 0)) return all;
        }
        throw new StudioException(503, "The client's schedule could not be read completely.");
    }

    public async Task CancelClassBookingAsync(string shopperUserName, string bookingId, CancellationToken ct)
    {
        var (row, id) = await FindOwnBookingAsync(shopperUserName, StudioBooking.Class, bookingId, ct);
        if (row.Status == StudioBooking.Cancelled) return; // a repeated cancel is the same success
        if (id is > int.MaxValue) throw new StudioException(404, "No such booking.");
        var day = DateOnly.FromDateTime(row.StartUtc ?? DateTime.UtcNow);

        try
        {
            await _gateway.StaffAsync("RemoveClientFromClass", (token, c) => _client.ClassApi.RemoveClientFromClass(
                new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _reference.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = row.ClassOrSessionId, ClientId = row.MindbodyClientId, VisitId = (int)id, SendEmail = false,
                    },
                }, cancellationToken: c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode is 400 or 404 or 409)
        {
            // Did the removal land anyway (a repeat, a lost answer)? The client's schedule is the truth.
            var visits = await ReadScheduleAsync(row.MindbodyClientId, day, ct);
            if (visits.Any(v => v.Id == id && v.LateCancelled != true)) throw;
        }
        await MarkCancelledAsync(row.Key);
    }

    // ==== appointments ==================================================================================

    public async Task<StudioBookingDto> BookAppointmentAsync(string shopperUserName, int? sessionTypeId, int? locationId,
        long? staffId, string? startTime, StudioClientDetails? details, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
        if (locationId is null) throw new StudioException(400, "locationId is required.");
        if (string.IsNullOrWhiteSpace(startTime) || !WithOffset.IsMatch(startTime) ||
            !DateTimeOffset.TryParse(startTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var requested))
            throw new StudioException(400, "startTime must be an ISO-8601 date-time with its UTC offset, as returned by /api/studio/slots.");

        var time = await _reference.GetTimeAsync(ct);
        var type = await _catalog.GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        await _catalog.EnsureLocationAsync(locationId.Value, ct);

        var wall = TimeZoneInfo.ConvertTime(requested, time.Zone).DateTime;
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (wall <= time.LocalNow) throw new StudioException(409, "That time has already passed.");
        var offered = await _catalog.GetStartTimesOfDayAsync(sessionTypeId.Value, ct);
        if (!offered.Contains(wall.TimeOfDay) || time.IsGap(wall))
            throw new StudioException(409, "That is not a time a session can start.");

        // A trainer must be free at that time (and at that location, for that session type).
        var free = await FreeTrainersAsync(locationId.Value, sessionTypeId.Value, wall, StudioCatalog.SessionMinutes(type), time, ct);
        long chosen;
        if (staffId is not null)
        {
            if (!free.Contains(staffId.Value)) throw new StudioException(409, "That trainer is not free at that time.");
            chosen = staffId.Value;
        }
        else
        {
            if (free.Count == 0) throw new StudioException(409, "No trainer is free at that time.");
            chosen = free[0];
        }

        var clientId = await _clients.EnsureClientAsync(shopperUserName, details, allowCreate: true, ct);
        var identity = StudioClientService.IdentityKey(shopperUserName);

        var start = time.ToInstant(wall);
        var end = start.AddMinutes(StudioCatalog.SessionMinutes(type));
        var dto = new StudioBookingDto("", StudioBooking.Appointment, null, type.Name, sessionTypeId, locationId, chosen,
            time.RenderInstant(start), time.RenderInstant(end), StudioBooking.Booked);
        var day = DateOnly.FromDateTime(wall);

        // staff is not part of the key: the same intent never books two trainers
        var key = $"appt:{identity}:{sessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmssZ}:{locationId}";
        return await RunBookingAsync(key, StudioBooking.Appointment, identity, clientId, sessionTypeId.Value, start.UtcDateTime,
            reconcile: async () =>
            {
                var appointments = await ReadAppointmentsAsync(clientId, day, ct);
                var hit = appointments.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.Id is not null &&
                    a.StartDateTime is not null && StudioTime.Wall(a.StartDateTime.Value) == wall && !IsCancelled(a));
                return hit is null ? null : dto with { BookingId = hit.Id!.Value.ToString(CultureInfo.InvariantCulture), StaffId = hit.StaffId ?? chosen };
            },
            write: async () =>
            {
                _logger.LogInformation("Booking appointment: session type {SessionType}, location {Location}, trainer {Staff}, start {Start:O}", sessionTypeId, locationId, chosen, start);
                var response = await _gateway.StaffAsync("AddAppointment", (token, c) => _client.AppointmentApi.AddAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                    {
                        SiteId = _reference.SiteId,
                        Authorization = token,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId.Value,
                            SessionTypeId = sessionTypeId,
                            StaffId = chosen,
                            StartDateTime = start, // the true instant; see StudioWire.WithUtcZ for how it reaches the wire
                            ApplyPayment = false,
                            SendEmail = false,
                            IsWaitlist = false,
                        },
                    },
                    StudioWire.WithUtcZ("StartDateTime", start),
                    cancellationToken: c), ct);
                var id = response.Appointment?.Id;
                if (id is null) throw new StudioException(502, "The studio did not confirm the booking.", true);
                return dto with { BookingId = id.Value.ToString(CultureInfo.InvariantCulture) };
            },
            ct);
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;

    /// <summary>
    /// Trainers with an open availability window for the whole session. Unlike classes and appointments, availability
    /// windows come back as true instants (with an offset) when the request carries a UTC date-time, as the SDK's does.
    /// </summary>
    private async Task<List<long>> FreeTrainersAsync(int locationId, int sessionTypeId, DateTime wall, int minutes, StudioTime time, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wall);
        var windows = new List<Availability>();
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = windows.Count;
            var response = await _gateway.StaffAsync("GetBookableItems", (token, c) => _client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _reference.SiteId, Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId], RequestLocationIds = [locationId],
                    RequestStartDate = StudioTime.DateArg(day), RequestEndDate = StudioTime.DateArg(day), RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.Availabilities ?? [];
            windows.AddRange(items);
            if (items.Count == 0 || windows.Count >= (response.PaginationResponse?.TotalResults ?? 0))
            {
                var end = wall.AddMinutes(minutes);
                return windows
                    .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null && a.EndDateTime is not null &&
                                TimeZoneInfo.ConvertTime(a.StartDateTime.Value, time.Zone).DateTime <= wall &&
                                end <= TimeZoneInfo.ConvertTime(a.EndDateTime.Value, time.Zone).DateTime)
                    .Select(a => a.Staff!.Id!.Value).Distinct().ToList();
            }
        }
        throw new StudioException(503, "The list of free trainers could not be read completely.");
    }

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateOnly day, CancellationToken ct)
    {
        var all = new List<Appointment>();
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = all.Count;
            var response = await _gateway.StaffAsync("GetStaffAppointments", (token, c) => _client.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _reference.SiteId, Authorization = token, RequestClientId = clientId,
                    RequestStartDate = StudioTime.DateArg(day.AddDays(-1)), RequestEndDate = StudioTime.DateArg(day.AddDays(1)),
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.Appointments ?? [];
            all.AddRange(items);
            if (items.Count == 0 || all.Count >= (response.PaginationResponse?.TotalResults ?? 0)) return all;
        }
        throw new StudioException(503, "The client's appointments could not be read completely.");
    }

    public async Task CancelAppointmentBookingAsync(string shopperUserName, string bookingId, CancellationToken ct)
    {
        var (row, id) = await FindOwnBookingAsync(shopperUserName, StudioBooking.Appointment, bookingId, ct);
        if (row.Status == StudioBooking.Cancelled) return;
        var time = await _reference.GetTimeAsync(ct);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.StartUtc ?? DateTime.UtcNow, DateTimeKind.Utc), time.Zone));

        async Task<bool> IsGoneAsync()
        {
            var list = await ReadAppointmentsAsync(row.MindbodyClientId, day, ct);
            var a = list.FirstOrDefault(x => x.Id == id);
            return a is null || IsCancelled(a);
        }

        try
        {
            await _gateway.StaffAsync("UpdateAppointment", (token, c) => _client.AppointmentApi.UpdateAppointment(
                new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _reference.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = id, Execute = "cancel", SendEmail = false },
                }, cancellationToken: c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode is 400 or 404 or 409)
        {
            if (!await IsGoneAsync()) throw;
        }
        await MarkCancelledAsync(row.Key);
    }

    // ==== shared: claim store ===========================================================================

    private async Task<(StudioBooking Row, long Id)> FindOwnBookingAsync(string userName, string kind, string bookingId, CancellationToken ct)
    {
        if (!long.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            throw new StudioException(404, "No such booking.");
        var identity = StudioClientService.IdentityKey(userName);
        var row = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Kind == kind && b.BookingId == id && b.IdentityKey == identity &&
                                      (b.Status == StudioBooking.Booked || b.Status == StudioBooking.Cancelled), ct);
        // Not the caller's own, or not made here: the same answer, so booking ids cannot be probed.
        if (row is null) throw new StudioException(404, "No such booking.");
        return (row, id);
    }

    private async Task<StudioBookingDto> RunBookingAsync(string key, string kind, string identity, string clientId, int refId,
        DateTime startForRecord, Func<Task<StudioBookingDto?>> reconcile, Func<Task<StudioBookingDto>> write, CancellationToken ct)
    {
        var mustReconcileFirst = false;
        StudioBooking row;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            row = new StudioBooking
            {
                Key = key, Kind = kind, IdentityKey = identity, MindbodyClientId = clientId, Status = StudioBooking.Pending,
                ClassOrSessionId = refId, StartUtc = startForRecord, OwnerId = _owner, LeaseUntilUtc = DateTime.UtcNow + Lease,
            };
            if (await TryAddAsync(row)) break;

            var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key, ct);
            if (existing is null) continue; // released in the meantime: claim it ourselves

            if (existing.Status == StudioBooking.Booked && existing.ResultJson is not null)
            {
                _logger.LogInformation("Studio booking {Key}: repeated request answered with the recorded result", key);
                return JsonSerializer.Deserialize<StudioBookingDto>(existing.ResultJson, Json)!;
            }
            if (existing.Status == StudioBooking.Cancelled)
            {
                // The earlier booking was cancelled: this is a new intent.
                await TryDeleteAsync(existing);
                continue;
            }
            if (existing.LeaseUntilUtc <= DateTime.UtcNow)
            {
                // The first request vanished before recording its result: take over, and look before writing.
                if (await TryDeleteAsync(existing)) mustReconcileFirst = true;
                continue;
            }
            await Task.Delay(Poll, ct); // the first request is working: wait for its result
        }

        StudioBookingDto result;
        try
        {
            var found = mustReconcileFirst ? await reconcile() : null;
            if (found is not null)
            {
                result = found;
            }
            else
            {
                result = await write();
            }
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: re-read before reporting anything.
            StudioBookingDto? found = null;
            var readOk = true;
            try { found = await reconcile(); }
            catch (StudioException) { readOk = false; }

            if (found is not null)
            {
                await RecordAsync(key, found);
                return found;
            }
            if (readOk) await ReleaseAsync(key);
            // else: stays Pending; when the lease lapses the next request reconciles before writing.
            throw;
        }
        catch
        {
            await ReleaseAsync(key); // the provider refused (or we gave up): free the key for the next request
            throw;
        }

        await RecordAsync(key, result);
        return result;
    }

    private async Task<bool> TryAddAsync(StudioBooking row)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused because the key exists (SQL Server: DbUpdateException; the in-memory store throws its own type).
            _db.ChangeTracker.Clear();
            if (await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.Key == row.Key)) return false;
            throw;
        }
    }

    private async Task<bool> TryDeleteAsync(StudioBooking stale)
    {
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Remove(new StudioBooking { Key = stale.Key, Kind = stale.Kind, IdentityKey = stale.IdentityKey,
            MindbodyClientId = stale.MindbodyClientId, Status = stale.Status, OwnerId = stale.OwnerId });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task RecordAsync(string key, StudioBookingDto dto)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstAsync(b => b.Key == key, CancellationToken.None);
        row.Status = StudioBooking.Booked;
        row.BookingId = long.Parse(dto.BookingId, CultureInfo.InvariantCulture);
        row.ResultJson = JsonSerializer.Serialize(dto, Json);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key && b.OwnerId == _owner, CancellationToken.None);
        if (row is null) return;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCancelledAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, CancellationToken.None);
        if (row is null) return;
        row.Status = StudioBooking.Cancelled;
        await _db.SaveChangesAsync(CancellationToken.None);
    }
}
