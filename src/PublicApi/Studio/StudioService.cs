using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sdk = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: classes, session times, bookings, cancellations, trainers.</summary>
public class StudioService
{
    /// <summary>Total time one request may spend on the studio; the mobile app gives up around 30 s.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>A claim older than this was abandoned by a request that died.</summary>
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReferenceCache = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);
    private const int MaxClassRangeDays = 92;
    private const int MaxSlotRangeDays = 731;
    private const int BookingLookAheadDays = 180;

    private readonly StudioGateway _studio;
    private readonly CatalogContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;
    private readonly string _siteId;
    private readonly TimeProvider _time;

    public StudioService(StudioGateway studio, CatalogContext db, IMemoryCache cache,
        IOptions<MindbodySettings> settings, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _studio = studio;
        _db = db;
        _cache = cache;
        _logger = logger;
        _siteId = settings.Value.SiteId!;
        _time = time ?? TimeProvider.System;
    }

    // =============================================================== classes

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, string? userName, CancellationToken ct)
        => Bounded(async c =>
        {
            var zone = await GetZoneAsync(c);
            var today = Today(zone);
            var start = from ?? today;
            var end = to ?? start.AddDays(7);
            if (end < start)
                throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
                throw StudioException.BadRequest($"The range may not exceed {MaxClassRangeDays} days.");

            var list = await _studio.GetClassesAsync(start.AddDays(-1), end.AddDays(2), null, c);
            var now = _time.GetUtcNow();

            var classes = list.Items
                .Select(x => (Class: x, Start: AtSite(x.StartDateTime, zone), End: AtSite(x.EndDateTime, zone)))
                .Where(x => x.Start is not null && x.End is not null)
                .Where(x => DateOnly.FromDateTime(x.Start!.Value.DateTime) >= start &&
                            DateOnly.FromDateTime(x.Start!.Value.DateTime) <= end)
                .Where(x => IsOffered(x.Class, x.Start!.Value, now))
                .OrderBy(x => x.Start)
                .Select(x => new StudioClassDto
                {
                    Id = x.Class.Id!.Value,
                    Name = x.Class.ClassDescription?.Name,
                    Description = x.Class.ClassDescription?.Description,
                    StartTime = x.Start!.Value,
                    EndTime = x.End!.Value,
                    LocationId = x.Class.Location?.Id,
                    LocationName = x.Class.Location?.Name,
                    Instructor = x.Class.Staff?.DisplayName ?? x.Class.Staff?.Name,
                })
                .ToList();

            return new StudioClassListResponse { From = start, To = end, Classes = classes, Truncated = list.Truncated };
        }, ct);

    /// <summary>
    /// A class a shopper can attend: on the schedule, not cancelled, not in the past, with a place left.
    /// (IsAvailable is not used: it says whether the client holds a payment option, and the studio books
    /// shoppers without one as unpaid reservations.)
    /// </summary>
    private static bool IsOffered(Sdk.Class c, DateTimeOffset start, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active == false) return false;
        if (c.IsCanceled == true) return false;
        if (start <= now) return false;
        if (c.WebCapacity is <= 0) return false;
        if (c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity) return false;
        if (c.WebCapacity is not null && c.WebBooked is not null && c.WebBooked >= c.WebCapacity) return false;
        return true;
    }

    // =============================================================== session times

    public Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
        => Bounded(async c =>
        {
            if (to < from)
                throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber > MaxSlotRangeDays)
                throw StudioException.BadRequest($"The range may not exceed {MaxSlotRangeDays} days.");

            var type = await GetAppointmentTypeAsync(sessionTypeId, c);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0)
                throw StudioException.BadRequest("That session type has no length configured, so it has no session times.");

            var zone = await GetZoneAsync(c);
            var times = await GetStartTimesAsync(sessionTypeId, c);

            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var time in times)
                {
                    var clock = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                    if (zone.IsInvalidTime(clock)) continue;
                    var start = new DateTimeOffset(clock, zone.GetUtcOffset(clock));
                    slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length.Value) });
                }
            }

            return new StudioSlotListResponse { SessionTypeId = sessionTypeId, From = from, To = to, Slots = slots };
        }, ct);

    /// <summary>The times of day a session of this type can start, whether or not a trainer is free.</summary>
    private async Task<IReadOnlyList<TimeSpan>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _studio.GetActiveSessionTimesAsync(sessionTypeId, ct);
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes
                  ?? new List<string>();

        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var span) &&
                span >= TimeSpan.Zero && span < TimeSpan.FromDays(1))
                times.Add(span);
            else if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.None, out var dt))
                times.Add(dt.TimeOfDay);
        }
        return times.ToList();
    }

    // =============================================================== book

    public Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string userName, StudioClassBookingRequest request,
        CancellationToken ct)
        => Bounded(async c =>
        {
            var clientId = await EnsureClientAsync(userName, request, c);
            return await BookClassForClientAsync(userName, clientId, request.ClassId, c);
        }, ct);

    public Task<(StudioBookingDto Booking, bool Created)> BookClassForShopperAsync(string userName, int classId, CancellationToken ct)
        => Bounded(async c =>
        {
            var clientId = await FindReadyClientAsync(userName, c)
                ?? throw StudioException.Conflict(
                    "That shopper is not a studio client yet; they have to make their first booking themselves.");
            return await BookClassForClientAsync(userName, clientId, classId, c);
        }, ct);

    private async Task<(StudioBookingDto, bool)> BookClassForClientAsync(string userName, string clientId, int classId, CancellationToken ct)
    {
        var key = $"class:{userName.ToLowerInvariant()}:{classId}";

        for (var attempt = 0; ; attempt++)
        {
            var existing = await ClaimAsync(key, ct);
            if (existing is null) break; // we hold the claim

            if (existing.State == StudioClaim.DONE && existing.Result is not null)
            {
                var stored = JsonSerializer.Deserialize<StudioBookingDto>(existing.Result)!;
                if (await ClassVisitExistsAsync(clientId, stored.BookingId, stored.StartTime, ct))
                    return (stored, false);
                await ReleaseAsync(key); // the booking is gone (cancelled at the studio): book again
            }
            else if (!IsStale(existing))
            {
                // Another request is making this same booking: wait for it and answer with its result.
                var settled = await WaitForClaimAsync(key, ct);
                if (settled is { State: StudioClaim.DONE, Result: not null })
                    return (JsonSerializer.Deserialize<StudioBookingDto>(settled.Result)!, false);
                if (settled is not null && !IsStale(settled))
                    throw StudioException.Conflict("This booking is already being processed; please try again in a moment.");
                continue;
            }
            else
            {
                await ReleaseAsync(key);
            }

            if (attempt >= 2)
                throw StudioException.Conflict("This booking is already being processed; please try again in a moment.");
        }

        try
        {
            var zone = await GetZoneAsync(ct);
            var today = Today(zone);
            var list = await _studio.GetClassesAsync(today.AddDays(-1), today.AddDays(BookingLookAheadDays), new[] { classId }, ct);
            var cls = list.Items.FirstOrDefault(x => x.Id == classId);
            var start = AtSite(cls?.StartDateTime, zone);
            var end = AtSite(cls?.EndDateTime, zone);
            if (cls is null || start is null || end is null)
            {
                if (list.Truncated)
                    throw new StudioException(503, "The studio schedule could not be read completely; please try again.");
                throw StudioException.NotFound("There is no such class on the schedule.");
            }
            if (cls.IsCanceled == true || cls.Active == false)
                throw StudioException.Conflict("That class is not open for booking.");
            if (start.Value <= _time.GetUtcNow())
                throw StudioException.Conflict("That class has already started.");
            if (!IsOffered(cls, start.Value, _time.GetUtcNow()))
                throw StudioException.Conflict("That class is full or closed to online booking.");

            // A retry of a booking that already happened is a success, not a second booking.
            var already = await FindClassVisitAsync(clientId, classId, start.Value, ct);
            Sdk.Visit? visit = already;
            var created = false;
            if (visit is null)
            {
                try
                {
                    var response = await _studio.AddClientToClassAsync(clientId, classId, ct);
                    visit = response.Visit is null || response.Visit.WaitlistEntryId is not null
                        ? throw new StudioException(409, "The class is full; you were not given a place.")
                        : new Sdk.Visit { Id = response.Visit.Id };
                    created = true;
                }
                catch (StudioUnknownOutcomeException)
                {
                    // The studio may have booked the place: settle it by reading the client's visits.
                    visit = await SettleAsync(c => FindClassVisitAsync(clientId, classId, start.Value, c))
                        ?? throw new StudioUnknownOutcomeException(new InvalidOperationException("class booking not found"));
                    created = true;
                }
            }

            if (visit.Id is null)
                throw new StudioException(503, "The studio did not return a booking.");

            var dto = new StudioBookingDto
            {
                BookingId = visit.Id.Value, Kind = "class", UserName = userName, ClassId = classId,
                StartTime = start.Value, EndTime = end.Value,
            };
            await CompleteAsync(key, JsonSerializer.Serialize(dto));
            return (dto, created);
        }
        catch
        {
            await ReleaseIfPendingAsync(key);
            throw;
        }
    }

    public Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string userName,
        StudioAppointmentBookingRequest request, CancellationToken ct)
        => Bounded(async c =>
        {
            var type = await GetAppointmentTypeAsync(request.SessionTypeId, c);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0)
                throw StudioException.BadRequest("That session type has no length configured.");
            if (request.StartTime == default)
                throw StudioException.BadRequest("startTime is required.");

            var clientId = await EnsureClientAsync(userName, request, c);

            var zone = await GetZoneAsync(c);
            var localStart = TimeZoneInfo.ConvertTime(request.StartTime, zone);
            var day = DateOnly.FromDateTime(localStart.DateTime);
            var clock = localStart.DateTime;

            // The start must be one of the studio's start times for this session type ...
            var times = await GetStartTimesAsync(request.SessionTypeId, c);
            if (!times.Contains(new TimeSpan(clock.Hour, clock.Minute, clock.Second)))
                throw StudioException.BadRequest("That is not a start time for this session type.");

            // ... and a trainer must be free then.
            var avail = await _studio.GetBookableItemsAsync(request.SessionTypeId, day, c);
            // Availability comes back as true instants (the request names the day as one): read them on the studio clock.
            var slot = avail.Items.FirstOrDefault(a =>
                a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null &&
                SiteClock(a.StartDateTime, zone) <= clock &&
                clock <= SiteClock(a.BookableEndDateTime ?? a.EndDateTime, zone));
            if (slot is null)
            {
                if (avail.Truncated)
                    throw new StudioException(503, "The studio availability could not be read completely; please try again.");
                throw StudioException.Conflict("No trainer is free at that time.");
            }

            var startUtc = localStart.ToUniversalTime();
            var key = $"appt:{userName.ToLowerInvariant()}:{request.SessionTypeId}:{startUtc:yyyyMMddHHmm}";

            for (var attempt = 0; ; attempt++)
            {
                var existing = await ClaimAsync(key, c);
                if (existing is null) break;
                if (existing.State == StudioClaim.DONE && existing.Result is not null)
                {
                    var stored = JsonSerializer.Deserialize<StudioBookingDto>(existing.Result)!;
                    var appt = (await _studio.GetAppointmentsAsync(clientId, new[] { (int)stored.BookingId }, day.AddDays(-1), day.AddDays(1), c))
                        .Items.FirstOrDefault(a => a.Id == stored.BookingId);
                    if (appt is not null && !IsCancelled(appt.Status))
                        return (stored, false);
                    await ReleaseAsync(key);
                }
                else if (!IsStale(existing))
                {
                    var settled = await WaitForClaimAsync(key, c);
                    if (settled is { State: StudioClaim.DONE, Result: not null })
                        return (JsonSerializer.Deserialize<StudioBookingDto>(settled.Result)!, false);
                    if (settled is not null && !IsStale(settled))
                        throw StudioException.Conflict("This booking is already being processed; please try again in a moment.");
                    continue;
                }
                else
                    await ReleaseAsync(key);

                if (attempt >= 2)
                    throw StudioException.Conflict("This booking is already being processed; please try again in a moment.");
            }

            try
            {
                Sdk.Appointment? booked = await FindAppointmentAsync(clientId, request.SessionTypeId, clock, day, c);
                var created = false;
                if (booked is null)
                {
                    try
                    {
                        var response = await _studio.AddAppointmentAsync(new Sdk.AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = slot.Location!.Id!.Value,
                            SessionTypeId = request.SessionTypeId,
                            StaffId = slot.Staff!.Id!.Value,
                            StartDateTime = new DateTimeOffset(clock, TimeSpan.Zero),
                            SendEmail = false,
                        }, c);
                        booked = response.Appointment ?? throw new StudioException(503, "The studio did not return a booking.");
                        created = true;
                    }
                    catch (StudioUnknownOutcomeException)
                    {
                        booked = await SettleAsync(cc => FindAppointmentAsync(clientId, request.SessionTypeId, clock, day, cc))
                            ?? throw new StudioUnknownOutcomeException(new InvalidOperationException("appointment not found"));
                        created = true;
                    }
                }

                if (booked.Id is null)
                    throw new StudioException(503, "The studio did not return a booking.");

                var dto = new StudioBookingDto
                {
                    BookingId = booked.Id.Value, Kind = "appointment", UserName = userName,
                    SessionTypeId = request.SessionTypeId,
                    StartTime = localStart, EndTime = localStart.AddMinutes(length.Value),
                };
                await CompleteAsync(key, JsonSerializer.Serialize(dto));
                return (dto, created);
            }
            catch
            {
                await ReleaseIfPendingAsync(key);
                throw;
            }
        }, ct);

    // =============================================================== cancel

    public Task<StudioCancellationDto> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct)
        => Bounded(async c =>
        {
            var clientId = await FindReadyClientAsync(userName, c)
                ?? throw StudioException.NotFound("No such booking.");
            var key = $"cancel-class:{bookingId}";
            if (await CancellationAlreadyDoneAsync(key, userName, c))
                return new StudioCancellationDto { BookingId = bookingId };

            var zone = await GetZoneAsync(c);
            var today = Today(zone);
            var visits = await _studio.GetClientVisitsAsync(clientId, today.AddDays(-7), today.AddDays(BookingLookAheadDays), c);
            var visit = visits.Items.FirstOrDefault(v => v.Id == bookingId && !IsCancelled(v));
            if (visit is null || visit.ClassId is null)
            {
                if (visits.Truncated)
                    throw new StudioException(503, "The studio bookings could not be read completely; please try again.");
                throw StudioException.NotFound("No such booking.");
            }

            await ClaimCancellationAsync(key, userName, c);
            try
            {
                try
                {
                    await _studio.RemoveClientFromClassAsync(clientId, visit.ClassId.Value, bookingId, c);
                }
                catch (StudioUnknownOutcomeException)
                {
                    var still = await SettleAsync(async cc =>
                        (await _studio.GetClientVisitsAsync(clientId, today.AddDays(-7), today.AddDays(BookingLookAheadDays), cc))
                        .Items.FirstOrDefault(v => v.Id == bookingId && !IsCancelled(v)));
                    if (still is not null)
                        throw;
                }

                await CompleteAsync(key, userName);
                await ReleaseAsync($"class:{userName.ToLowerInvariant()}:{visit.ClassId}");
                return new StudioCancellationDto { BookingId = bookingId };
            }
            catch
            {
                await ReleaseIfPendingAsync(key);
                throw;
            }
        }, ct);

    public Task<StudioCancellationDto> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct)
        => Bounded(async c =>
        {
            var clientId = await FindReadyClientAsync(userName, c)
                ?? throw StudioException.NotFound("No such booking.");
            var key = $"cancel-appt:{bookingId}";
            if (await CancellationAlreadyDoneAsync(key, userName, c))
                return new StudioCancellationDto { BookingId = bookingId };

            var zone = await GetZoneAsync(c);
            var today = Today(zone);
            var from = today.AddDays(-7);
            var to = today.AddDays(BookingLookAheadDays);
            var found = await _studio.GetAppointmentsAsync(clientId, new[] { (int)bookingId }, from, to, c);
            var appt = found.Items.FirstOrDefault(a => a.Id == bookingId && string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
            if (appt is null || IsCancelled(appt.Status))
            {
                if (found.Truncated)
                    throw new StudioException(503, "The studio bookings could not be read completely; please try again.");
                throw StudioException.NotFound("No such booking.");
            }

            await ClaimCancellationAsync(key, userName, c);
            try
            {
                try
                {
                    await _studio.CancelAppointmentAsync(bookingId, c);
                }
                catch (StudioUnknownOutcomeException)
                {
                    var after = await SettleAsync(async cc =>
                        (await _studio.GetAppointmentsAsync(clientId, new[] { (int)bookingId }, from, to, cc))
                        .Items.FirstOrDefault(a => a.Id == bookingId && !IsCancelled(a.Status)));
                    if (after is not null)
                        throw;
                }

                await CompleteAsync(key, userName);
                if (appt.SessionTypeId is not null && appt.StartDateTime is not null)
                {
                    var start = AtSite(appt.StartDateTime, zone)!.Value.ToUniversalTime();
                    await ReleaseAsync($"appt:{userName.ToLowerInvariant()}:{appt.SessionTypeId}:{start:yyyyMMddHHmm}");
                }
                return new StudioCancellationDto { BookingId = bookingId };
            }
            catch
            {
                await ReleaseIfPendingAsync(key);
                throw;
            }
        }, ct);

    // =============================================================== trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
        => Bounded(async c =>
        {
            var staff = await _studio.GetStaffAsync(c);
            var trainers = staff.Items.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();

            // A token that may not view staff details gets only names and ids, without an error.
            if (staff.Items.Count > 0 && staff.Items.All(s => s.Active is null))
                throw new StudioException(503, "The studio account used by this app may not view trainer details.");

            return new StudioTrainerListResponse
            {
                Truncated = staff.Truncated,
                Trainers = trainers.Select(s => new StudioTrainerDto
                {
                    Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName ?? s.Name,
                    Bio = s.Bio, ImageUrl = s.ImageUrl, Email = s.Email, HomePhone = s.HomePhone,
                    MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone, Address = s.Address, City = s.City,
                    State = s.State, PostalCode = s.PostalCode, Country = s.Country, Active = s.Active,
                    ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
                }).ToList(),
            };
        }, ct);

    // =============================================================== studio clients

    private async Task<string?> FindReadyClientAsync(string userName, CancellationToken ct)
    {
        var name = userName.ToLowerInvariant();
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == name, ct);
        if (row is { State: StudioClient.READY })
            return row.ClientId;
        if (row is not null)
            return null; // being created by a first booking

        // No local record: the studio may still know this identity (its client id is derived from it).
        var known = await _studio.GetClientByIdAsync(NewClientId(name), ct);
        if (known?.Id is null)
            return null;
        try
        {
            _db.StudioClients.Add(new StudioClient
            {
                UserName = name, ClientId = known.Id, State = StudioClient.READY, CreatedUtc = _time.GetUtcNow().UtcDateTime,
            });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear(); // recorded by another request meanwhile
        }
        return known.Id;
    }

    /// <summary>
    /// The shopper's studio client, created once from their eShop identity. The first call needs the details
    /// the studio asks of every new client; later calls ignore them.
    /// </summary>
    private async Task<string> EnsureClientAsync(string userName, StudioClientDetails details, CancellationToken ct)
    {
        var name = userName.ToLowerInvariant();
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == name, ct);
        if (row is { State: StudioClient.READY })
            return row.ClientId;

        var newId = NewClientId(name);
        var input = await ValidateDetailsAsync(name, details, ct);

        if (row is null)
        {
            try
            {
                _db.StudioClients.Add(new StudioClient
                {
                    UserName = name, ClientId = newId, State = StudioClient.PENDING, CreatedUtc = _time.GetUtcNow().UtcDateTime,
                });
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                // Another request holds the claim for this shopper.
                _db.ChangeTracker.Clear();
                row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == name, ct);
                if (row is { State: StudioClient.READY })
                    return row.ClientId;
                if (row is not null && _time.GetUtcNow().UtcDateTime - row.CreatedUtc < ClaimLifetime)
                {
                    // Another request is creating this account: wait for it.
                    row = await WaitForClientAsync(name, ct);
                    if (row is { State: StudioClient.READY })
                        return row.ClientId;
                    throw StudioException.Conflict("Your studio account is being created; please try again in a moment.");
                }
            }
        }
        else if (_time.GetUtcNow().UtcDateTime - row.CreatedUtc < ClaimLifetime)
        {
            row = await WaitForClientAsync(name, ct);
            if (row is { State: StudioClient.READY })
                return row.ClientId;
            throw StudioException.Conflict("Your studio account is being created; please try again in a moment.");
        }

        try
        {
            var clientId = await CreateOrAdoptClientAsync(name, newId, input, ct);

            var tracked = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == name, ct);
            if (tracked is null)
                _db.StudioClients.Add(tracked = new StudioClient { UserName = name, CreatedUtc = _time.GetUtcNow().UtcDateTime });
            tracked.ClientId = clientId;
            tracked.State = StudioClient.READY;
            await _db.SaveChangesAsync(ct);
            return clientId;
        }
        catch
        {
            // Release the claim so a retry can try again.
            _db.ChangeTracker.Clear();
            var pending = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == name && x.State == StudioClient.PENDING, CancellationToken.None);
            if (pending is not null)
            {
                _db.StudioClients.Remove(pending);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    private async Task<string> CreateOrAdoptClientAsync(string userName, string newId, ClientInput? input, CancellationToken ct)
    {
        // The client may already exist: created by an earlier request whose answer was lost.
        var existing = await _studio.GetClientByIdAsync(newId, ct);
        if (existing?.Id is not null)
            return existing.Id;

        if (input is null)
            throw StudioException.BadRequest("Your first booking needs your details to create your studio account.");

        if (input.Email is not null)
        {
            var duplicate = await _studio.FindDuplicateAsync(input.FirstName, input.LastName, input.Email, ct);
            if (duplicate?.Id is not null)
                return duplicate.Id;
        }

        try
        {
            var response = await _studio.AddClientAsync(new Sdk.AddClientRequest
            {
                FirstName = input.FirstName,
                LastName = input.LastName,
                Email = input.Email,
                AddressLine1 = input.Street,
                City = input.City,
                State = input.State,
                PostalCode = input.PostalCode,
                BirthDate = new DateTimeOffset(input.BirthDate.Year, input.BirthDate.Month, input.BirthDate.Day, 0, 0, 0, TimeSpan.Zero),
                MobilePhone = input.Mobile,
                ReferredBy = input.ReferredBy,
                HomeLocation = new Sdk.Location { Id = input.HomeLocationId },
                NewId = newId,
                SendAccountEmails = false,
                SendScheduleEmails = false,
                SendPromotionalEmails = false,
            }, ct);
            return response.Client?.Id ?? throw new StudioException(503, "The studio did not return your account.");
        }
        catch (StudioUnknownOutcomeException)
        {
            var found = await SettleAsync(c => _studio.GetClientByIdAsync(newId, c));
            return found?.Id ?? throw new StudioUnknownOutcomeException(new InvalidOperationException("client not found"));
        }
    }

    private sealed record ClientInput(string FirstName, string LastName, string? Email, string Street, string City, string State,
        string PostalCode, DateOnly BirthDate, string Mobile, string ReferredBy, int HomeLocationId);

    private async Task<ClientInput?> ValidateDetailsAsync(string userName, StudioClientDetails d, CancellationToken ct)
    {
        var street = FirstText(d.StreetAddress, d.AddressLine1);
        var referred = FirstText(d.ReferredBy, d.HowHeard);
        var dob = d.DateOfBirth ?? d.BirthDate;
        var home = d.HomeLocationId ?? d.LocationId;

        var missing = new List<string>();
        if (home is null) missing.Add("homeLocationId");
        if (street is null) missing.Add("streetAddress");
        if (FirstText(d.City) is null) missing.Add("city");
        if (FirstText(d.State) is null) missing.Add("state");
        if (FirstText(d.PostalCode) is null) missing.Add("postalCode");
        if (dob is null) missing.Add("dateOfBirth");
        if (FirstText(d.MobilePhone) is null) missing.Add("mobilePhone");
        if (referred is null) missing.Add("referredBy");

        if (missing.Count == 8 && await NoDetailsNeededAsync(userName, ct))
            return null;
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking needs: " + string.Join(", ", missing) + ".");

        if (dob!.Value > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw StudioException.BadRequest("dateOfBirth cannot be in the future.");

        var locations = await Cached("locations", () => _studio.GetLocationsAsync(ct));
        if (locations.All(l => l.Id != home))
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.");

        var referrals = await Cached("referrals", () => _studio.GetReferralTypesAsync(ct));
        var referral = referrals.FirstOrDefault(r => string.Equals(r, referred, StringComparison.OrdinalIgnoreCase))
            ?? throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        // First and last name are not part of the eShop identity: take them from the shopper, else from the user name.
        var local = userName.Split('@')[0];
        var first = FirstText(d.FirstName) ?? (local.Length > 0 ? local : "Shopper");
        var last = FirstText(d.LastName) ?? "Shopper";

        return new ClientInput(first, last, userName.Contains('@') ? userName : null, street!, FirstText(d.City)!,
            FirstText(d.State)!, FirstText(d.PostalCode)!, dob.Value, FirstText(d.MobilePhone)!, referral, home!.Value);
    }

    /// <summary>With no details at all, an existing studio client for this identity may still be adopted.</summary>
    private async Task<bool> NoDetailsNeededAsync(string userName, CancellationToken ct)
        => await _studio.GetClientByIdAsync(NewClientId(userName), ct) is not null;

    private static string? FirstText(params string?[] values)
        => values.Select(v => v?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    /// <summary>A studio client id derived from the identity: the same identity always maps to the same id.</summary>
    private static string NewClientId(string userName)
        => "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userName.ToLowerInvariant())))[..16].ToLowerInvariant();

    // =============================================================== claims

    /// <summary>Takes the claim; returns null when we hold it, or the claim another request already holds.</summary>
    private async Task<StudioClaim?> ClaimAsync(string key, CancellationToken ct)
    {
        try
        {
            _db.StudioClaims.Add(new StudioClaim { Key = key, State = StudioClaim.PENDING, CreatedUtc = _time.GetUtcNow().UtcDateTime });
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            return await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct)
                   ?? new StudioClaim { Key = key, State = StudioClaim.PENDING, CreatedUtc = _time.GetUtcNow().UtcDateTime };
        }
    }

    /// <summary>Waits for the request holding a claim to finish; returns the claim as last seen (null when it was released).</summary>
    private async Task<StudioClaim?> WaitForClaimAsync(string key, CancellationToken ct)
    {
        StudioClaim? claim;
        do
        {
            await Task.Delay(PollInterval, ct);
            claim = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        }
        while (claim is { State: StudioClaim.PENDING } && !IsStale(claim));
        return claim;
    }

    private async Task<StudioClient?> WaitForClientAsync(string userName, CancellationToken ct)
    {
        StudioClient? row;
        do
        {
            await Task.Delay(PollInterval, ct);
            row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == userName, ct);
        }
        while (row is { State: StudioClient.PENDING } && _time.GetUtcNow().UtcDateTime - row.CreatedUtc < ClaimLifetime);
        return row;
    }

    /// <summary>The store refused a second claim on the same key (SQL Server raises DbUpdateException, the in-memory store ArgumentException).</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private bool IsStale(StudioClaim claim) => _time.GetUtcNow().UtcDateTime - claim.CreatedUtc >= ClaimLifetime;

    private async Task CompleteAsync(string key, string result)
    {
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
        if (claim is null)
            _db.StudioClaims.Add(claim = new StudioClaim { Key = key, CreatedUtc = _time.GetUtcNow().UtcDateTime });
        claim.State = StudioClaim.DONE;
        claim.Result = result;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
        if (claim is not null)
        {
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task ReleaseIfPendingAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key && x.State == StudioClaim.PENDING, CancellationToken.None);
        if (claim is not null)
        {
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>True when this shopper's cancellation already went through (a retry of a request that succeeded).</summary>
    private async Task<bool> CancellationAlreadyDoneAsync(string key, string userName, CancellationToken ct)
    {
        var claim = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        if (claim is null) return false;
        if (claim.State == StudioClaim.DONE)
        {
            if (string.Equals(claim.Result, userName, StringComparison.OrdinalIgnoreCase)) return true;
            throw StudioException.NotFound("No such booking.");
        }
        return false;
    }

    private async Task ClaimCancellationAsync(string key, string userName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await ClaimAsync(key, ct);
            if (existing is null) return;
            if (existing.State == StudioClaim.DONE)
            {
                if (string.Equals(existing.Result, userName, StringComparison.OrdinalIgnoreCase)) return;
                throw StudioException.NotFound("No such booking.");
            }
            if (!IsStale(existing))
                throw StudioException.Conflict("This cancellation is already being processed; please try again in a moment.");
            await ReleaseAsync(key);
        }
        throw StudioException.Conflict("This cancellation is already being processed; please try again in a moment.");
    }

    // =============================================================== studio reads used to settle writes

    private async Task<bool> ClassVisitExistsAsync(string clientId, long visitId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.UtcDateTime);
        var visits = await _studio.GetClientVisitsAsync(clientId, day.AddDays(-2), day.AddDays(2), ct);
        return visits.Items.Any(v => v.Id == visitId && !IsCancelled(v));
    }

    private async Task<Sdk.Visit?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var visits = await _studio.GetClientVisitsAsync(clientId, day.AddDays(-2), day.AddDays(2), ct);
        return visits.Items.FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v));
    }

    /// <summary>
    /// The client's live appointment of this type at this studio-clock time. The studio does not keep a partner
    /// reference on an appointment, so this match (client, session type, start) is how a booking is found again.
    /// </summary>
    private async Task<Sdk.Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime clock, DateOnly day, CancellationToken ct)
    {
        var list = await _studio.GetAppointmentsAsync(clientId, null, day.AddDays(-1), day.AddDays(1), ct);
        return list.Items.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime is not null &&
            a.StartDateTime.Value.DateTime == clock && !IsCancelled(a.Status));
    }

    private static bool IsCancelled(Sdk.Visit v)
        => v.LateCancelled == true || IsCancelled(v.AppointmentStatus?.ToString());

    private static bool IsCancelled(object? status)
    {
        var text = status?.ToString();
        return text is "Cancelled" or "LateCancelled";
    }

    /// <summary>A re-read to settle an unknown outcome gets its own short budget: the request's may be spent.</summary>
    private static async Task<T?> SettleAsync<T>(Func<CancellationToken, Task<T?>> read)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            return await read(cts.Token);
        }
        catch (StudioException)
        {
            throw new StudioUnknownOutcomeException(new InvalidOperationException("the outcome could not be settled"));
        }
        catch (OperationCanceledException)
        {
            throw new StudioUnknownOutcomeException(new InvalidOperationException("the outcome could not be settled"));
        }
    }

    // =============================================================== reference data and time

    private async Task<T> Cached<T>(string name, Func<Task<T>> load)
        => (await _cache.GetOrCreateAsync($"studio:{_siteId}:{name}", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ReferenceCache;
            return load();
        }))!;

    private async Task<Sdk.SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await Cached("sessiontypes", () => _studio.GetSessionTypesAsync(ct));
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type?.ToString() != "Appointment")
            throw StudioException.BadRequest("sessionTypeId is not a one-to-one session type of this studio.");
        return type;
    }

    private Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => _studio.GetZoneAsync(ct);

    private DateOnly Today(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    private static DateTime SiteClock(DateTimeOffset? instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant!.Value, zone).DateTime;

    /// <summary>
    /// Class and availability times come from the studio as local clock readings without an offset, which the SDK
    /// labels UTC. Read the clock and attach the studio's real offset for that moment.
    /// </summary>
    private static DateTimeOffset? AtSite(DateTimeOffset? sdkValue, TimeZoneInfo zone)
    {
        if (sdkValue is null) return null;
        var clock = DateTime.SpecifyKind(sdkValue.Value.DateTime, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(clock) ? zone.GetUtcOffset(clock.AddHours(1)) : zone.GetUtcOffset(clock);
        return new DateTimeOffset(clock, offset);
    }

    /// <summary>Everything a request does against the studio shares one budget.</summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time; please try again.");
        }
    }
}
