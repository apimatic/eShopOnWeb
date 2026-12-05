using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings: reads the studio's timetable and bookable times, books and cancels for a shopper, and
/// lists trainers for front-desk staff. Every write follows claim -> SDK call -> record the result on the
/// claim, so a retried request never reaches Mindbody twice and always gets the first request's answer.
/// </summary>
public class StudioService
{
    private const int PAGE_SIZE = 100;
    private const int MAX_PAGES = 20;
    private const int DEFAULT_DAYS_AHEAD = 7;
    private const int MAX_RANGE_DAYS = 62;
    private const int BOOKING_HORIZON_DAYS = 366;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _gw;
    private readonly IServiceScopeFactory _scopes;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, IServiceScopeFactory scopes, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gateway;
        _scopes = scopes;
        _users = users;
        _logger = logger;
    }

    /// <summary>Runs one API request's work under the total time budget.</summary>
    public Task<T> Budgeted<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted) =>
        _gw.WithBudget(work, requestAborted);

    // ============================================================ 1. classes

    public async Task<ListStudioClassesResponse> ListClassesAsync(string? from, string? to, string? userName, Guid correlationId, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var (fromDate, toDate) = ResolveRange(from, to, zone, defaultDays: DEFAULT_DAYS_AHEAD, requireBoth: false);
        var clientId = userName is null ? null : (await ReadClient(userName))?.MindbodyClientId;

        var (all, truncated) = await ReadClasses(null, fromDate, toDate, clientId, ct);
        var response = new ListStudioClassesResponse(correlationId) { From = fromDate, To = toDate, Truncated = truncated };
        var now = DateTimeOffset.UtcNow;
        foreach (var c in all.OrderBy(c => c.StartDateTime))
        {
            if (!IsAttendable(c, clientId != null, zone, now, out var start, out var end)) continue;
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < fromDate || day > toDate) continue;
            response.Classes.Add(ToDto(c, start, end));
        }
        return response;
    }

    private async Task<(List<MindbodyPublicApi.Models.Class> items, bool truncated)> ReadClasses(
        int? classId, DateOnly from, DateOnly to, string? clientId, CancellationToken ct)
    {
        return await ReadPages(async offset =>
        {
            var r = await _gw.Call((token, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                // The provider compares the DATE only, and the end date defaults to today: always send both.
                RequestStartDateTime = MindbodyGateway.DateParam(from),
                RequestEndDateTime = MindbodyGateway.DateParam(to),
                RequestClassIds = classId is null ? null : new[] { classId.Value },
                RequestHideCanceledClasses = classId is null ? true : null,
                RequestSchedulingWindow = classId is null ? true : null,
                RequestClientId = clientId,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return ((IReadOnlyList<MindbodyPublicApi.Models.Class>?)r.Classes ?? Array.Empty<MindbodyPublicApi.Models.Class>(), r.PaginationResponse?.TotalResults);
        });
    }

    /// <summary>The classes a shopper can attend: on the schedule, active, not cancelled, not over, with room.</summary>
    private static bool IsAttendable(MindbodyPublicApi.Models.Class c, bool forKnownClient, TimeZoneInfo zone, DateTimeOffset now,
        out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.StartDateTime is null || c.EndDateTime is null || c.Id is null) return false;
        start = MindbodyGateway.FromSiteLocal(c.StartDateTime.Value, zone);
        end = MindbodyGateway.FromSiteLocal(c.EndDateTime.Value, zone);
        if (c.IsCanceled == true || c.Active == false) return false;
        if (end <= now) return false;
        var scheduleType = c.ClassDescription?.Program?.ScheduleType?.ToString();
        if (!string.IsNullOrEmpty(scheduleType) && !scheduleType.Equals("Class", StringComparison.OrdinalIgnoreCase)) return false;
        if (forKnownClient && c.IsAvailable == false) return false;
        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max) return false;
        if (c.IsAvailable == false && !forKnownClient && c.MaxCapacity is null) return false;
        return true;
    }

    private static StudioClassDto ToDto(MindbodyPublicApi.Models.Class c, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        // Trainer display name only: contact details are for front-desk staff.
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        StartTime = start,
        EndTime = end,
        SpotsLeft = c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null,
    };

    // ============================================================ 2. session times

    public async Task<ListStudioSlotsResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, Guid correlationId, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        var zone = await _gw.GetZoneAsync(ct);
        var (fromDate, toDate) = ResolveRange(from, to, zone, defaultDays: 0, requireBoth: true, maxDays: null);
        var type = await FindAppointmentType(sessionTypeId.Value, ct);
        var starts = await ReadStartTimes(sessionTypeId.Value, ct);
        var minutes = SessionMinutes(type);

        var response = new ListStudioSlotsResponse(correlationId) { SessionTypeId = sessionTypeId.Value, SessionTypeName = type.Name };
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var t in starts)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                var start = MindbodyGateway.FromSiteLocal(wall, zone);
                response.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = MindbodyGateway.FromSiteLocal(wall.AddMinutes(minutes), zone) });
            }
        }
        return response;
    }

    private static int SessionMinutes(SessionType type) =>
        type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : type.StaffTimeLength is > 0 ? type.StaffTimeLength.Value : 60;

    private async Task<SessionType> FindAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var (types, _) = await ReadPages(async offset =>
        {
            var r = await _gw.Call((token, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes ?? Array.Empty<SessionType>(), r.PaginationResponse?.TotalResults);
        });
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null) throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        if (!string.Equals(type.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase))
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session.");
        return type;
    }

    /// <summary>Times of day a session of this type can start, whether or not a trainer is free.</summary>
    private async Task<List<TimeSpan>> ReadStartTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await Run(() => _gw.Call((token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
            // Only the ids: sending start/end time would narrow the list, and a schedule type would merge grids.
            RequestSessionTypeIds = new[] { sessionTypeId },
        }, cancellationToken: c), ct));
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? Array.Empty<string>();
        var result = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) ||
                (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && (t = d.TimeOfDay) == t))
                result.Add(t);
            else
            {
                _logger.LogError("Unreadable session start time {Value} for session type {Type}.", s, sessionTypeId);
                throw new StudioException(502, "The studio returned a session time we could not read.");
            }
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ============================================================ 3. book

    public async Task<StudioBookingResponse> BookClassAsync(string userName, BookClassRequest req, Guid correlationId, CancellationToken ct)
    {
        if (req.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _gw.GetZoneAsync(ct);
        var client = await EnsureClient(userName, req, ct);
        return await BookClassFor(userName, client, req.ClassId, adminOverride: false, zone, correlationId, ct);
    }

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest req, Guid correlationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw StudioException.BadRequest("shopper is required.");
        if (req.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var shopper = req.Shopper.Trim();
        var row = await ReadClient(shopper);
        if (row is not { Status: StudioClient.READY } || string.IsNullOrEmpty(row.MindbodyClientId))
            throw StudioException.Conflict($"'{shopper}' is not a studio client yet: a shopper becomes one with their first booking.");
        var zone = await _gw.GetZoneAsync(ct);
        return await BookClassFor(row.UserName, row.MindbodyClientId, req.ClassId, adminOverride: true, zone, correlationId, ct);
    }

    private async Task<StudioBookingResponse> BookClassFor(string userName, string clientId, int classId, bool adminOverride,
        TimeZoneInfo zone, Guid correlationId, CancellationToken ct)
    {
        var key = $"class:{userName.ToLowerInvariant()}:{classId}";
        var claim = await Claim(key, StudioBooking.CLASS, userName, clientId, ct);
        if (claim.Replay is not null) return Reply(claim.Replay, correlationId);

        try
        {
            var today = MindbodyGateway.Today(zone);
            var (found, _) = await ReadClasses(classId, today, today.AddDays(BOOKING_HORIZON_DAYS), adminOverride ? null : clientId, ct);
            var cls = found.FirstOrDefault(c => c.Id == classId);
            if (cls?.StartDateTime is null || cls.EndDateTime is null)
                throw StudioException.NotFound($"Class {classId} is not in the studio timetable.");
            var start = MindbodyGateway.FromSiteLocal(cls.StartDateTime.Value, zone);
            var end = MindbodyGateway.FromSiteLocal(cls.EndDateTime.Value, zone);
            if (adminOverride)
            {
                // Front desk may place a shopper in any class in the timetable; only a cancelled class is refused.
                if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
            }
            else if (!IsAttendable(cls, true, zone, DateTimeOffset.UtcNow, out _, out _))
            {
                throw StudioException.Conflict(cls.MaxCapacity is int m && cls.TotalBooked is int b && b >= m
                    ? "That class is full."
                    : "That class cannot be booked.");
            }

            long? visitId = null;
            try
            {
                var added = await _gw.Call((token, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        // One day of a course, not the whole course.
                        BookAsDropIn = true,
                    },
                }, cancellationToken: c), ct);
                visitId = added.Visit?.WaitlistEntryId is null ? added.Visit?.Id : null;
                if (visitId is null)
                    throw StudioException.Conflict("The class is full; the booking was not made.");
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                // Refused, or an unknown outcome: the booking may exist. Settle by reading the client's schedule.
                var visit = await SettleVisit(clientId, v => v.ClassId == classId, start, ex);
                if (visit is null) throw ReleaseAndTranslate(key, claim, ex);
                visitId = visit.Id;
            }

            var dto = new StudioBookingDto
            {
                BookingId = visitId!.Value.ToString(CultureInfo.InvariantCulture),
                Kind = StudioBooking.CLASS,
                ClassId = classId,
                Name = cls.ClassDescription?.Name,
                LocationId = cls.Location?.Id,
                StartTime = start,
                EndTime = end,
                Status = "Booked",
            };
            await Complete(key, claim, dto, start);
            _logger.LogInformation("Class {ClassId} booked for a shopper (visit {Visit}, correlation {Correlation}).", classId, visitId, correlationId);
            return new StudioBookingResponse(correlationId) { Booking = dto };
        }
        catch
        {
            // Nothing was booked (or the outcome was settled above): let the next identical request take the claim.
            await Release(key, claim);
            throw;
        }
    }

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, BookAppointmentRequest req, Guid correlationId, CancellationToken ct)
    {
        if (req.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (req.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 date-time with offset).");
        var zone = await _gw.GetZoneAsync(ct);
        var client = await EnsureClient(userName, req, ct);

        var wall = MindbodyGateway.ToSiteWallClock(req.StartTime.Value, zone);
        wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, 0);
        var start = MindbodyGateway.FromSiteLocal(wall, zone);
        var key = $"appt:{userName.ToLowerInvariant()}:{req.SessionTypeId}:{wall:yyyyMMddTHHmm}";
        var claim = await Claim(key, StudioBooking.APPOINTMENT, userName, client, ct);
        if (claim.Replay is not null) return Reply(claim.Replay, correlationId);

        try
        {
            if (start <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("That time has already passed.");
            var type = await FindAppointmentType(req.SessionTypeId, ct);
            if (type.ResourceRequired == true)
                throw StudioException.Conflict("That session type needs a room or resource, which cannot be booked here.");
            var minutes = SessionMinutes(type);

            // The start must be one of the session type's start times...
            var grid = await ReadStartTimes(req.SessionTypeId, ct);
            if (!grid.Contains(wall.TimeOfDay))
                throw StudioException.BadRequest("That is not a time a session of this type can start.");

            // ...and inside the window of a trainer who is free.
            var day = DateOnly.FromDateTime(wall);
            var (bookable, _) = await ReadPages(async offset =>
            {
                var r = await _gw.Call((token, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    RequestSessionTypeIds = new[] { req.SessionTypeId },
                    RequestStartDate = MindbodyGateway.DateParam(day),
                    RequestEndDate = MindbodyGateway.DateParam(day),
                    RequestLocationIds = req.LocationId is null ? null : new[] { req.LocationId.Value },
                    RequestStaffIds = req.StaffId is null ? null : new[] { req.StaffId.Value },
                    RequestLimit = PAGE_SIZE,
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
                return ((IReadOnlyList<Availability>?)r.Availabilities ?? Array.Empty<Availability>(), r.PaginationResponse?.TotalResults);
            });
            // BookableEndDateTime is the LAST start time inside the window; the session must also fit.
            var slot = bookable.FirstOrDefault(a =>
                a.StartDateTime is not null && a.StartDateTime.Value.DateTime <= wall &&
                wall <= (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime &&
                (a.EndDateTime is null || wall.AddMinutes(minutes) <= a.EndDateTime.Value.DateTime) &&
                a.Staff?.Id is not null && a.Location?.Id is not null);
            if (slot is null) throw StudioException.Conflict("No trainer is free at that time.");
            var end = MindbodyGateway.FromSiteLocal(wall.AddMinutes(minutes), zone);

            long? appointmentId = null;
            try
            {
                var added = await _gw.Call((token, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _gw.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = client,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = req.SessionTypeId,
                        StaffId = slot.Staff!.Id,
                        StartDateTime = start,
                        EndDateTime = end,
                        // Payment is not taken here.
                        ApplyPayment = false,
                    },
                }, cancellationToken: c), ct);
                appointmentId = added.Appointment?.Id;
                if (appointmentId is null) throw new StudioException(502, "The studio did not confirm the appointment.");
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                // Schedule reads give appointment times as UTC wall-clock with no offset (verified in the sandbox);
                // accept the site-local reading too so a provider change cannot hide a booking that exists.
                var visit = await SettleVisit(client,
                    v => v.AppointmentId is not null && (v.StartDateTime?.DateTime == start.UtcDateTime || v.StartDateTime?.DateTime == wall), start, ex);
                if (visit?.AppointmentId is null) throw ReleaseAndTranslate(key, claim, ex);
                appointmentId = visit.AppointmentId;
            }

            var dto = new StudioBookingDto
            {
                BookingId = appointmentId!.Value.ToString(CultureInfo.InvariantCulture),
                Kind = StudioBooking.APPOINTMENT,
                SessionTypeId = req.SessionTypeId,
                Name = type.Name,
                LocationId = slot.Location!.Id,
                StartTime = start,
                EndTime = end,
                Status = "Booked",
            };
            await Complete(key, claim, dto, start);
            _logger.LogInformation("Appointment {Appointment} booked (session type {Type}, correlation {Correlation}).", appointmentId, req.SessionTypeId, correlationId);
            return new StudioBookingResponse(correlationId) { Booking = dto };
        }
        catch
        {
            // Nothing was booked (or the outcome was settled above): let the next identical request take the claim.
            await Release(key, claim);
            throw;
        }
    }

    // ============================================================ 4. cancel

    public Task<CancelStudioBookingResponse> CancelClassAsync(string userName, string bookingId, Guid correlationId, CancellationToken ct) =>
        Cancel(userName, StudioBooking.CLASS, bookingId, correlationId, ct);

    public Task<CancelStudioBookingResponse> CancelAppointmentAsync(string userName, string bookingId, Guid correlationId, CancellationToken ct) =>
        Cancel(userName, StudioBooking.APPOINTMENT, bookingId, correlationId, ct);

    private async Task<CancelStudioBookingResponse> Cancel(string userName, string kind, string bookingId, Guid correlationId, CancellationToken ct)
    {
        if (!long.TryParse(bookingId, NumberStyles.None, CultureInfo.InvariantCulture, out var providerId))
            throw StudioException.NotFound("No such booking.");
        var zone = await _gw.GetZoneAsync(ct);
        var client = await ReadClient(userName);
        // A booking that is not the caller's is answered exactly like one that does not exist.
        if (client is not { Status: StudioClient.READY } || string.IsNullOrEmpty(client.MindbodyClientId))
            throw StudioException.NotFound("No such booking.");

        var row = await WithDb(db => db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Kind == kind && b.ProviderBookingId == bookingId));
        if (row is not null && !string.Equals(row.UserName, userName, StringComparison.OrdinalIgnoreCase))
            throw StudioException.NotFound("No such booking.");

        if (row is null)
        {
            // Made outside this application (or the record was lost): it must be on the caller's own schedule.
            var visit = await FindOnSchedule(client.MindbodyClientId, v => kind == StudioBooking.CLASS ? v.Id == providerId : v.AppointmentId == providerId, ct);
            if (visit is null) throw StudioException.NotFound("No such booking.");
            row = new StudioBooking
            {
                BookingKey = $"adopted:{kind}:{providerId}",
                Kind = kind,
                UserName = client.UserName,
                MindbodyClientId = client.MindbodyClientId,
                ClassId = visit.ClassId,
                ProviderBookingId = bookingId,
                StartUtc = visit.StartDateTime is null ? null : MindbodyGateway.FromSiteLocal(visit.StartDateTime.Value, zone).UtcDateTime,
                Status = StudioBooking.BOOKED,
            };
            if (!await TryInsert(row))
                row = await ReadBooking(row.BookingKey) ?? row;
        }

        var key = row.BookingKey;
        // Claim the cancellation: Booked -> Cancelling is a conditional update, the second caller is refused.
        while (true)
        {
            var current = await ReadBooking(key) ?? throw StudioException.NotFound("No such booking.");
            if (current.Status == StudioBooking.CANCELLED) return Cancelled(bookingId, correlationId);
            if (current.Status == StudioBooking.BOOKED)
            {
                if (current.StartUtc is DateTime su && su <= DateTime.UtcNow)
                    throw StudioException.Conflict("That booking has already started and can no longer be cancelled.");
                if (await Transition(key, StudioBooking.BOOKED, StudioBooking.CANCELLING, null)) break;
                continue;
            }
            // Cancelling (another caller is at it) or Claimed: wait for it to settle.
            if (IsStale(current) && await Transition(key, current.Status, StudioBooking.CANCELLING, null)) break;
            await Wait(ct, "That booking is being cancelled.");
        }

        try
        {
            try
            {
                if (kind == StudioBooking.CLASS)
                {
                    await _gw.Call((token, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClientId = row.MindbodyClientId,
                            ClassId = row.ClassId ?? 0,
                            VisitId = (int)providerId,
                        },
                    }, cancellationToken: c), ct);
                }
                else
                {
                    await _gw.Call((token, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        Authorization = token,
                        SiteId = _gw.SiteId,
                        Body = new UpdateAppointmentRequest { AppointmentId = providerId, Execute = "cancel" },
                    }, cancellationToken: c), ct);
                }
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                // Refused ("already cancelled") or unknown outcome: it is cancelled if it is off the schedule.
                var still = await SettleVisit(row.MindbodyClientId,
                    v => kind == StudioBooking.CLASS ? v.Id == providerId : v.AppointmentId == providerId, null, ex, windowDays: 400);
                if (still is not null) throw _gw.Translate(ex);
            }
        }
        catch
        {
            await Transition(key, StudioBooking.CANCELLING, StudioBooking.BOOKED, null);
            throw;
        }
        await Transition(key, StudioBooking.CANCELLING, StudioBooking.CANCELLED, null);
        _logger.LogInformation("{Kind} booking {Booking} cancelled (correlation {Correlation}).", kind, bookingId, correlationId);
        return Cancelled(bookingId, correlationId);
    }

    private static CancelStudioBookingResponse Cancelled(string id, Guid correlationId) =>
        new(correlationId) { BookingId = id, Status = "Cancelled" };

    // ============================================================ 5. trainers

    public async Task<ListStudioTrainersResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var (staff, truncated) = await ReadPages(async offset =>
        {
            var r = await _gw.Call((token, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return ((IReadOnlyList<Staff>?)r.StaffMembers ?? Array.Empty<Staff>(), r.PaginationResponse?.TotalResults);
        });

        var response = new ListStudioTrainersResponse(correlationId) { Truncated = truncated };
        foreach (var s in staff.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true))
        {
            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id,
                Name = s.DisplayName ?? s.Name ?? $"{s.FirstName} {s.LastName}".Trim(),
                FirstName = s.FirstName,
                LastName = s.LastName,
                Email = s.Email,
                MobilePhone = s.MobilePhone,
                HomePhone = s.HomePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                TeachesClasses = s.ClassTeacher,
                TakesAppointments = s.AppointmentInstructor,
            });
        }
        return response;
    }

    // ============================================================ studio client (created once per eShop identity)

    private async Task<string> EnsureClient(string userName, NewStudioClientDetails d, CancellationToken ct)
    {
        while (true)
        {
            var row = await ReadClient(userName);
            if (row is { Status: StudioClient.READY } && !string.IsNullOrEmpty(row.MindbodyClientId)) return row.MindbodyClientId;
            if (row is not null)
            {
                // Another request is creating this client: wait for it, then carry on with ours.
                if (!(IsStale(row.UpdatedUtc) && await TakeOverClient(row)))
                {
                    await Wait(ct, "Your studio account is being created.");
                    continue;
                }
            }

            var fields = await ValidateNewClient(d, ct);
            if (row is null && !await TryInsertClient(new StudioClient { UserName = userName })) continue;
            string? mindbodyId = null;
            try
            {
                mindbodyId = await CreateStudioClient(userName, d, fields, ct);
            }
            catch
            {
                await WithDb(async db => await db.StudioClients.Where(c => c.UserName == userName && c.Status == StudioClient.PENDING).ExecuteDeleteSafe(db));
                throw;
            }
            await WithDb(async db =>
            {
                var c = await db.StudioClients.FirstAsync(x => x.UserName == userName);
                c.MindbodyClientId = mindbodyId;
                c.Status = StudioClient.READY;
                c.Version = Guid.NewGuid().ToString("N");
                c.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync();
                return 0;
            });
            return mindbodyId;
        }
    }

    private sealed record NewClientFields(DateTime BirthDate, int HomeLocationId);

    /// <summary>Checks the first-booking details before anything is written: nothing is claimed for a bad request.</summary>
    private async Task<NewClientFields> ValidateNewClient(NewStudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.DateOfBirth)) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs your details to create your studio account. Missing: " + string.Join(", ", missing) + ".");

        if (!TryParseDate(d.DateOfBirth!, out var dob) || dob.Date >= DateTime.UtcNow.Date || dob.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth must be a date in the past (yyyy-MM-dd).");

        var locations = (await ReadPages(async offset =>
        {
            var r = await _gw.Call((token, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return ((IReadOnlyList<MindbodyPublicApi.Models.Location>?)r.Locations ?? Array.Empty<MindbodyPublicApi.Models.Location>(), r.PaginationResponse?.TotalResults);
        })).items;
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await Run(() => _gw.Call((token, c) => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
        }, cancellationToken: c), ct));
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referralSource must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        // Whatever else the studio requires of every new client must be something we collect.
        var required = await Run(() => _gw.Call((token, c) => _gw.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            Authorization = token,
            SiteId = _gw.SiteId,
        }, cancellationToken: c), ct));
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var cannot = (required.RequiredClientFields ?? Array.Empty<string>()).Where(f => !supplied.Contains(f)).ToList();
        if (cannot.Count > 0)
        {
            _logger.LogError("The studio requires client fields this application does not collect: {Fields}", string.Join(",", cannot));
            throw new StudioException(409, "The studio asks new clients for details we cannot collect yet: " + string.Join(", ", cannot) + ".");
        }

        return new NewClientFields(dob, d.HomeLocationId!.Value);
    }

    private async Task<string> CreateStudioClient(string userName, NewStudioClientDetails d, NewClientFields f, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        var local = (email ?? userName).Split('@')[0];
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName!.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName!.Trim();
        var referral = d.ReferralSource!.Trim();
        try
        {
            var added = await _gw.Call((token, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(f.BirthDate.Date, TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = referral,
                    HomeLocation = new MindbodyPublicApi.Models.Location { Id = f.HomeLocationId },
                    SendScheduleEmails = false,
                    SendAccountEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: c), ct);
            if (string.IsNullOrEmpty(added.Client?.Id)) throw new StudioException(502, "The studio did not return the new client.");
            return added.Client.Id;
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            // The client may exist already (same person) or the answer was lost: look it up before failing.
            var existing = await FindDuplicate(first, last, email);
            if (existing is not null) return existing;
            throw _gw.Translate(ex);
        }
    }

    private async Task<string?> FindDuplicate(string first, string last, string? email)
    {
        if (string.IsNullOrEmpty(email)) return null;
        try
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var r = await _gw.Call((token, c) => _gw.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = email,
            }, cancellationToken: c), settle.Token);
            return r.ClientDuplicates?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look up an existing studio client.");
            return null;
        }
    }

    // ============================================================ claims on bookings

    private sealed record ClaimResult(StudioBooking? Replay, string? RestoreStatus);

    private async Task<ClaimResult> Claim(string key, string kind, string userName, string clientId, CancellationToken ct)
    {
        while (true)
        {
            var fresh = new StudioBooking { BookingKey = key, Kind = kind, UserName = userName, MindbodyClientId = clientId };
            if (await TryInsert(fresh)) return new ClaimResult(null, null);

            var row = await ReadBooking(key);
            if (row is null) continue; // released between our insert and read: try again
            switch (row.Status)
            {
                case StudioBooking.BOOKED:
                    return new ClaimResult(row, null); // the same request again: answer with the first one's result
                case StudioBooking.CANCELLED:
                    if (await Transition(key, StudioBooking.CANCELLED, StudioBooking.CLAIMED, b => { b.ProviderBookingId = null; b.ResultJson = null; b.MindbodyClientId = clientId; }))
                        return new ClaimResult(null, StudioBooking.CANCELLED);
                    break;
                default:
                    if (IsStale(row) && await Transition(key, row.Status, StudioBooking.CLAIMED, null))
                        return new ClaimResult(null, row.Status == StudioBooking.CLAIMED ? null : StudioBooking.BOOKED);
                    await Wait(ct, "That booking is already being made.");
                    break;
            }
        }
    }

    private async Task Complete(string key, ClaimResult claim, StudioBookingDto dto, DateTimeOffset start)
    {
        var json = JsonSerializer.Serialize(dto, Json);
        await WithDb(async db =>
        {
            var b = await db.StudioBookings.FirstOrDefaultAsync(x => x.BookingKey == key);
            if (b is null) return 0;
            b.Status = StudioBooking.BOOKED;
            b.ProviderBookingId = dto.BookingId;
            b.ClassId = dto.ClassId;
            b.StartUtc = start.UtcDateTime;
            b.ResultJson = json;
            b.Version = Guid.NewGuid().ToString("N");
            b.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return 0;
        });
    }

    private async Task Release(string key, ClaimResult claim)
    {
        try
        {
            await WithDb(async db =>
            {
                var b = await db.StudioBookings.FirstOrDefaultAsync(x => x.BookingKey == key && x.Status == StudioBooking.CLAIMED);
                if (b is null) return 0;
                if (claim.RestoreStatus is null) db.StudioBookings.Remove(b);
                else { b.Status = claim.RestoreStatus; b.Version = Guid.NewGuid().ToString("N"); b.UpdatedUtc = DateTime.UtcNow; }
                await db.SaveChangesAsync();
                return 0;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release booking claim {Key}.", key);
        }
    }

    private StudioException ReleaseAndTranslate(string key, ClaimResult claim, Exception ex)
    {
        // Release happens in the caller's StudioException catch.
        return _gw.Translate(ex);
    }

    private StudioBookingResponse Reply(StudioBooking row, Guid correlationId)
    {
        var dto = row.ResultJson is null ? null : JsonSerializer.Deserialize<StudioBookingDto>(row.ResultJson, Json);
        return new StudioBookingResponse(correlationId) { Booking = dto };
    }

    // ============================================================ provider re-reads (settling unknown outcomes)

    /// <summary>
    /// After a refused or lost write: is the booking on the client's schedule? Returns it when it is, null
    /// when it is not, and throws the translated failure when the schedule cannot be read either.
    /// </summary>
    private async Task<VisitWithWaitlistInfo?> SettleVisit(string clientId, Func<VisitWithWaitlistInfo, bool> match, DateTimeOffset? around,
        Exception original, int windowDays = 2)
    {
        if (original is OperationCanceledException or SdkConnectionException || MindbodyGateway.IsUnknownOutcome(original) || original is ApiException)
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try
            {
                return await FindOnSchedule(clientId, match, settle.Token, around, windowDays);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not settle an unknown outcome.");
                throw new StudioException(503, "We could not confirm whether the request went through. Please try again in a moment.", ex);
            }
        }
        return null;
    }

    private Task<VisitWithWaitlistInfo?> FindOnSchedule(string clientId, Func<VisitWithWaitlistInfo, bool> match, CancellationToken ct) =>
        FindOnSchedule(clientId, match, ct, null, 400);

    private async Task<VisitWithWaitlistInfo?> FindOnSchedule(string clientId, Func<VisitWithWaitlistInfo, bool> match, CancellationToken ct,
        DateTimeOffset? around, int windowDays)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var centre = around is null ? MindbodyGateway.Today(zone) : DateOnly.FromDateTime(around.Value.DateTime);
        var from = around is null ? MindbodyGateway.Today(zone).AddDays(-30) : centre.AddDays(-1);
        var to = around is null ? MindbodyGateway.Today(zone).AddDays(windowDays) : centre.AddDays(1);
        var (visits, _) = await ReadPages(async offset =>
        {
            var r = await _gw.Call((token, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                Authorization = token,
                SiteId = _gw.SiteId,
                // Only this id (never also the unique id), and an explicit window: the default is a single day.
                RequestClientId = clientId,
                RequestStartDate = MindbodyGateway.DateParam(from),
                RequestEndDate = MindbodyGateway.DateParam(to),
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits ?? Array.Empty<VisitWithWaitlistInfo>(), r.PaginationResponse?.TotalResults);
        });
        return visits.FirstOrDefault(v =>
            match(v) && !(v.AppointmentStatus?.ToString() ?? string.Empty).Contains("Cancel", StringComparison.OrdinalIgnoreCase) && v.LateCancelled != true);
    }

    // ============================================================ small helpers

    private (DateOnly from, DateOnly to) ResolveRange(string? from, string? to, TimeZoneInfo zone, int defaultDays, bool requireBoth, int? maxDays = MAX_RANGE_DAYS)
    {
        var today = MindbodyGateway.Today(zone);
        DateOnly f, t;
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to))
        {
            if (requireBoth) throw StudioException.BadRequest("from and to dates are required.");
            return (today, today.AddDays(defaultDays));
        }
        if (requireBoth && (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)))
            throw StudioException.BadRequest("from and to dates are required.");
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!TryParseDate(from, out var fd)) throw StudioException.BadRequest("from must be a date (yyyy-MM-dd).");
            f = DateOnly.FromDateTime(fd);
        }
        else f = today;
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseDate(to, out var td)) throw StudioException.BadRequest("to must be a date (yyyy-MM-dd).");
            t = DateOnly.FromDateTime(td);
        }
        else t = f.AddDays(defaultDays);
        if (t < f) throw StudioException.BadRequest("to must not be before from.");
        if (maxDays is int max && t.DayNumber - f.DayNumber > max)
            throw StudioException.BadRequest($"The date range may not be longer than {max} days.");
        if (maxDays is null && t.DayNumber - f.DayNumber > 3660)
            throw StudioException.BadRequest("The date range may not be longer than ten years.");
        return (f, t);
    }

    private static bool TryParseDate(string value, out DateTime date)
    {
        value = value.Trim();
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            date = d.ToDateTime(TimeOnly.MinValue);
            return true;
        }
        // A full ISO date-time is accepted too: only the calendar date as written is used.
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            date = dto.DateTime.Date;
            return true;
        }
        date = default;
        return false;
    }

    private async Task<(List<T> items, bool truncated)> ReadPages<T>(Func<int, Task<(IReadOnlyList<T> items, int? total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MAX_PAGES; page++)
        {
            (IReadOnlyList<T> items, int? total) result;
            try { result = await fetch(page * PAGE_SIZE); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw _gw.Translate(ex); }
            all.AddRange(result.items);
            if (result.items.Count == 0 || result.items.Count < PAGE_SIZE && result.total is null) return (all, false);
            if (result.total is int total && all.Count >= total) return (all, false);
            if (result.items.Count < PAGE_SIZE) return (all, false);
        }
        return (all, true);
    }

    private async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw _gw.Translate(ex); }
    }

    private static bool IsStale(StudioBooking b) => IsStale(b.UpdatedUtc);
    private static bool IsStale(DateTime updatedUtc) => DateTime.UtcNow - updatedUtc > MindbodyGateway.Budget * 2;

    private async Task Wait(CancellationToken ct, string inProgress)
    {
        try { await Task.Delay(PollInterval, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (ct.IsCancellationRequested)
            throw StudioException.Conflict(inProgress + " Try again in a moment.");
    }

    // ============================================================ persistence (each step in its own scope: no stale tracking)

    private async Task<T> WithDb<T>(Func<CatalogContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    private Task<StudioClient?> ReadClient(string userName) =>
        WithDb(db => db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName));

    private Task<StudioBooking?> ReadBooking(string key) =>
        WithDb(db => db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingKey == key));

    private async Task<bool> TryInsert(StudioBooking row)
    {
        try
        {
            await WithDb(async db => { db.StudioBookings.Add(row); return await db.SaveChangesAsync(); });
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<bool> TryInsertClient(StudioClient row)
    {
        try
        {
            await WithDb(async db => { db.StudioClients.Add(row); return await db.SaveChangesAsync(); });
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<bool> TakeOverClient(StudioClient row)
    {
        try
        {
            return await WithDb(async db =>
            {
                var c = await db.StudioClients.FirstOrDefaultAsync(x => x.UserName == row.UserName && x.Version == row.Version);
                if (c is null) return false;
                c.Version = Guid.NewGuid().ToString("N");
                c.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync();
                return true;
            });
        }
        catch (DbUpdateConcurrencyException) { return false; }
    }

    /// <summary>A conditional status change: succeeds for exactly one of any number of concurrent callers.</summary>
    private async Task<bool> Transition(string key, string from, string to, Action<StudioBooking>? mutate)
    {
        try
        {
            return await WithDb(async db =>
            {
                var b = await db.StudioBookings.FirstOrDefaultAsync(x => x.BookingKey == key);
                if (b is null || b.Status != from) return false;
                b.Status = to;
                b.Version = Guid.NewGuid().ToString("N");
                b.UpdatedUtc = DateTime.UtcNow;
                mutate?.Invoke(b);
                await db.SaveChangesAsync();
                return true;
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

internal static class StudioQueryExtensions
{
    public static async Task<int> ExecuteDeleteSafe(this IQueryable<StudioClient> query, CatalogContext db)
    {
        var rows = await query.ToListAsync();
        db.StudioClients.RemoveRange(rows);
        return await db.SaveChangesAsync();
    }
}
