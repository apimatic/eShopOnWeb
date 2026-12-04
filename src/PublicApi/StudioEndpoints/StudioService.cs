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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using R = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A write's outcome: the HTTP status and body to answer (and to replay to a repeated request).</summary>
public record WriteOutcome(string BookingId, int Status, object Body);

public class StudioService
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _mb;
    private readonly StudioStore _store;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioStore store, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _store = store;
        _users = users;
        _logger = logger;
    }

    /// <summary>One total budget for the whole request; every SDK call in it shares the token.</summary>
    public async Task<T> BudgetedAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time.");
        }
    }

    // ===================================================================== F1 classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var fromDay = from ?? today;
        var toDay = to ?? (from.HasValue ? fromDay.AddDays(7) : today.AddDays(7));
        if (toDay < fromDay) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var windowStart = StudioTime.FromSiteLocal(fromDay.ToDateTime(TimeOnly.MinValue), zone);
        var windowEnd = StudioTime.FromSiteLocal(toDay.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var now = DateTimeOffset.UtcNow;

        var page = await _mb.WalkAsync<Class>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.ClassApi.GetClasses(new R.ClassApi.GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = StudioTime.Wire(fromDay.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = StudioTime.Wire(toDay.AddDays(1).ToDateTime(TimeOnly.MinValue)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var dtos = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var c in page.Items)
        {
            var dto = ToAttendableDto(c, zone, now);
            if (dto == null) continue;
            var start = StartOf(c, zone)!.Value;
            if (start < windowStart || start >= windowEnd) continue;
            dtos.Add((start, dto));
        }

        return new StudioClassListResponse(fromDay.ToString("yyyy-MM-dd"), toDay.ToString("yyyy-MM-dd"),
            dtos.OrderBy(d => d.Start).Select(d => d.Dto).ToList(), page.Partial, page.NextOffset, page.Total);
    }

    private static DateTimeOffset? StartOf(Class c, TimeZoneInfo zone) =>
        c.StartDateTime.HasValue ? StudioTime.FromSiteLocal(c.StartDateTime.Value.DateTime, zone) : null;

    private static DateTimeOffset? EndOf(Class c, TimeZoneInfo zone) =>
        c.EndDateTime.HasValue ? StudioTime.FromSiteLocal(c.EndDateTime.Value.DateTime, zone) : null;

    /// <summary>The class as a shopper sees it, or null when a shopper cannot attend it.</summary>
    private static StudioClassDto? ToAttendableDto(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id == null || c.IsCanceled == true || c.Active == false || c.IsAvailable != true) return null;
        var start = StartOf(c, zone);
        var end = EndOf(c, zone);
        if (start == null || end == null || start.Value <= now) return null;
        int? left = c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null;
        if (left == 0) return null;
        return new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, StudioTime.Iso(start.Value), StudioTime.Iso(end.Value),
            c.Location?.Id, c.Location?.Name, c.Staff?.Id, c.Staff?.DisplayName ?? c.Staff?.Name, left);
    }

    // ===================================================================== F2 session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > 366) throw StudioException.BadRequest("The range may span at most 366 days.");

        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var length = type.DefaultTimeLength ?? throw new StudioException(502, "The studio has not set a length for this session type.");
        var zone = await _mb.GetSiteZoneAsync(ct);

        var response = await _mb.Read(() => _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new R.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: ct), ct));

        var times = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? (IReadOnlyList<string>)Array.Empty<string>();
        var timesOfDay = times.Select(ParseTimeOfDay).Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in timesOfDay)
            {
                var local = day.ToDateTime(tod);
                if (zone.IsInvalidTime(local)) continue;   // the clock skips this time on a daylight-saving day
                var start = StudioTime.FromSiteLocal(local, zone);
                slots.Add(new StudioSlotDto(StudioTime.Iso(start), StudioTime.Iso(start.AddMinutes(length))));
            }
        }
        return new StudioSlotListResponse(sessionTypeId, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots);
    }

    private static TimeOnly? ParseTimeOfDay(string raw)
    {
        if (TimeOnly.TryParse(raw, out var t)) return t;
        if (DateTime.TryParse(raw, out var dt)) return TimeOnly.FromDateTime(dt);
        return null;
    }

    private async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.GetBookableSessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == sessionTypeId)
               ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session type of the studio.");
    }

    // ===================================================================== F5 trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var page = await _mb.WalkAsync<Staff>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.StaffApi.GetStaff(new R.StaffApi.GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestIncludeInactive = includeInactive ? true : null,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);

        var trainers = page.Items
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone, s.MobilePhone,
                s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioTrainerListResponse(trainers, page.Partial, page.NextOffset, page.Total);
    }

    // ===================================================================== F3a / F6 book a class

    public async Task<(int Status, string Json)> BookClassAsync(string userName, ClassBookingRequest request, bool byStaff, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        var zone = await _mb.GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(request.ClassId, zone, shopperView: !byStaff, ct);
        var clientId = await EnsureClientAsync(userName, request, allowCreate: !byStaff, ct);

        var start = StartOf(cls, zone)!.Value;
        var end = EndOf(cls, zone)!.Value;
        var prefix = $"class:{userName}:{request.ClassId}:";
        var key = prefix + await _store.NextGenerationAsync(prefix);

        WriteOutcome Outcome(long visitId) => new(visitId.ToString(CultureInfo.InvariantCulture), 201,
            new StudioBookingDto(visitId.ToString(CultureInfo.InvariantCulture), "class", request.ClassId, null, StudioTime.Iso(start), StudioTime.Iso(end)));

        return await RunClaimedAsync(key, StudioClaimKinds.ClassBooking, userName,
            async c =>
            {
                var r = await _mb.StaffAsync(token => _mb.Client.ClassApi.AddClientToClass(new R.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = request.ClassId },
                }, MindbodyGateway.WriteOptions, c), c);
                var visit = r.Visit ?? throw new StudioException(502, "The studio system did not return the booking.");
                if (visit.Id == null) throw new StudioException(502, "The studio system did not return the booking.");
                return Outcome(visit.Id.Value);
            },
            async c =>
            {
                var visit = await FindVisitAsync(clientId, start, request.ClassId, null, zone, c);
                return visit?.Id == null ? null : Outcome(visit.Id.Value);
            }, ct);
    }

    /// <summary>Loads the class from the timetable. A shopper may only book classes they can attend.</summary>
    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, bool shopperView, CancellationToken ct)
    {
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime.Date;
        var page = await _mb.WalkAsync<Class>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.ClassApi.GetClasses(new R.ClassApi.GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClassIds = new[] { classId },
                RequestStartDateTime = StudioTime.Wire(today),
                RequestEndDateTime = StudioTime.Wire(today.AddDays(366)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Classes, r.PaginationResponse);
        }, ct, maxPages: 2);

        var now = DateTimeOffset.UtcNow;
        var cls = page.Items.Where(c => c.Id == classId && c.IsCanceled != true && c.Active != false && c.StartDateTime != null && c.EndDateTime != null)
            .OrderBy(c => c.StartDateTime).FirstOrDefault(c => StartOf(c, zone)!.Value > now);
        if (cls == null) throw StudioException.NotFound($"Class {classId} is not open for booking.");
        if (cls.IsAvailable != true || (cls.MaxCapacity.HasValue && cls.TotalBooked >= cls.MaxCapacity))
            throw StudioException.Conflict($"Class {classId} is full or closed for booking.");
        return cls;
    }

    private async Task<VisitWithWaitlistInfo?> FindVisitAsync(string clientId, DateTimeOffset around, int? classId, long? visitId, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = around.ToOffset(zone.GetUtcOffset(around)).DateTime.Date;
        var page = await _mb.WalkAsync<VisitWithWaitlistInfo>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.GetClientSchedule(new R.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.Wire(day),
                RequestEndDate = StudioTime.Wire(day.AddDays(1)),
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Visits, r.PaginationResponse);
        }, ct, maxPages: 5);

        return page.Items.FirstOrDefault(v => v.LateCancelled != true
            && ((classId.HasValue && v.ClassId == classId) || (visitId.HasValue && v.Id == visitId)));
    }

    // ===================================================================== F3b book a session

    public async Task<(int Status, string Json)> BookAppointmentAsync(string userName, AppointmentBookingRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.StartTime == null) throw StudioException.BadRequest("startTime is required.");

        var type = await RequireSessionTypeAsync(request.SessionTypeId, ct);
        var length = type.DefaultTimeLength ?? throw new StudioException(502, "The studio has not set a length for this session type.");
        var zone = await _mb.GetSiteZoneAsync(ct);
        var start = request.StartTime.Value.ToUniversalTime();
        var startLocal = start.ToOffset(zone.GetUtcOffset(start));
        if (start <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("startTime must be in the future.");

        var slot = await FindAvailabilityAsync(request.SessionTypeId, startLocal, request.StaffId, length, zone, ct);
        var clientId = await EnsureClientAsync(userName, request, allowCreate: true, ct);

        var prefix = $"appt:{userName}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmss}:";
        var key = prefix + await _store.NextGenerationAsync(prefix);
        var partnerRef = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        var end = startLocal.AddMinutes(length);

        WriteOutcome Outcome(long id) => new(id.ToString(CultureInfo.InvariantCulture), 201,
            new StudioBookingDto(id.ToString(CultureInfo.InvariantCulture), "appointment", null, request.SessionTypeId, StudioTime.Iso(startLocal), StudioTime.Iso(end)));

        return await RunClaimedAsync(key, StudioClaimKinds.AppointmentBooking, userName,
            async c =>
            {
                var r = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.AddAppointment(new R.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = slot.Staff!.Id,
                        StartDateTime = StudioTime.Wire(startLocal.DateTime),
                        PartnerExternalId = partnerRef,
                    },
                }, MindbodyGateway.WriteOptions, c), c);
                var id = r.Appointment?.Id ?? throw new StudioException(502, "The studio system did not return the booking.");
                return Outcome(id);
            },
            async c =>
            {
                var found = await FindAppointmentAsync(clientId, startLocal, request.SessionTypeId, partnerRef, zone, c);
                return found?.Id == null ? null : Outcome(found.Id.Value);
            }, ct);
    }

    private async Task<Availability> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset startLocal, long? staffId, int length, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = startLocal.DateTime.Date;
        var page = await _mb.WalkAsync<Availability>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetBookableItems(new R.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = StudioTime.Wire(day),
                RequestEndDate = StudioTime.Wire(day.AddDays(1)),
                RequestStaffIds = staffId.HasValue ? new[] { staffId.Value } : null,
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Availabilities, r.PaginationResponse);
        }, ct, maxPages: 5);
        if (page.Partial) throw new StudioException(503, "Availability could not be fully checked; try again later.");

        foreach (var a in page.Items)
        {
            if (a.StartDateTime == null || a.EndDateTime == null || a.Staff?.Id == null || a.Location?.Id == null) continue;
            if (staffId.HasValue && a.Staff.Id != staffId) continue;
            var from = StudioTime.FromSiteLocal(a.StartDateTime.Value.DateTime, zone);
            var lastStart = a.BookableEndDateTime.HasValue
                ? StudioTime.FromSiteLocal(a.BookableEndDateTime.Value.DateTime, zone)
                : StudioTime.FromSiteLocal(a.EndDateTime.Value.DateTime, zone).AddMinutes(-length);
            if (startLocal >= from && startLocal <= lastStart) return a;
        }
        throw StudioException.Conflict("No trainer is available to start a session of this type at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateTimeOffset startLocal, int sessionTypeId, string partnerRef, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = startLocal.DateTime.Date;
        var page = await _mb.WalkAsync<Appointment>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetStaffAppointments(new R.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.Wire(day),
                RequestEndDate = StudioTime.Wire(day.AddDays(1)),
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Appointments, r.PaginationResponse);
        }, ct, maxPages: 5);

        return page.Items.FirstOrDefault(a => !IsCancelled(a) &&
            (a.PartnerExternalId == partnerRef
             || (a.SessionTypeId == sessionTypeId && a.StartDateTime.HasValue
                 && StudioTime.FromSiteLocal(a.StartDateTime.Value.DateTime, zone) == startLocal)));
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status?.ToString()?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true;

    // ===================================================================== F4 cancel

    public Task<(int Status, string Json)> CancelClassAsync(string userName, string bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioClaimKinds.ClassBooking, StudioClaimKinds.ClassCancel, ct);

    public Task<(int Status, string Json)> CancelAppointmentAsync(string userName, string bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioClaimKinds.AppointmentBooking, StudioClaimKinds.AppointmentCancel, ct);

    private async Task<(int Status, string Json)> CancelAsync(string userName, string bookingId, string bookingKind, string cancelKind, CancellationToken ct)
    {
        // Ownership: only a booking this application recorded for this very user. Anything else is "not found".
        var booking = long.TryParse(bookingId, out _) ? await _store.FindBookingAsync(userName, bookingKind, bookingId) : null;
        if (booking?.ResultJson == null) throw StudioException.NotFound("No such booking.");
        var info = JsonSerializer.Deserialize<StudioBookingDto>(booking.ResultJson, Json)!;
        var clientRow = await _store.GetClientAsync(userName);
        if (clientRow?.State != StudioClientStates.Ready || clientRow.MindbodyClientId == null) throw StudioException.NotFound("No such booking.");
        var clientId = clientRow.MindbodyClientId;
        var zone = await _mb.GetSiteZoneAsync(ct);
        var id = long.Parse(bookingId, CultureInfo.InvariantCulture);

        var key = (cancelKind == StudioClaimKinds.ClassCancel ? "cancel-class:" : "cancel-appt:") + bookingId;
        var cancelled = new WriteOutcome(bookingId, 200, new StudioCancelDto(bookingId, "cancelled"));

        // A repeated cancel of an already-cancelled booking gets the first one's success (handled by the claim),
        // so the "already started" rule only applies to a booking that is still live.
        if (booking.State == StudioClaimStates.Done && DateTimeOffset.Parse(info.StartTime, CultureInfo.InvariantCulture) <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict("That booking has already started and can no longer be cancelled.");

        var startsAt = DateTimeOffset.Parse(info.StartTime, CultureInfo.InvariantCulture);
        var result = await RunClaimedAsync(key, cancelKind, userName,
            async c =>
            {
                if (cancelKind == StudioClaimKinds.ClassCancel)
                {
                    await _mb.StaffAsync(token => _mb.Client.ClassApi.RemoveClientFromClass(new R.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = info.ClassId!.Value, VisitId = (int)id },
                    }, MindbodyGateway.WriteOptions, c), c);
                }
                else
                {
                    await _mb.StaffAsync(token => _mb.Client.AppointmentApi.UpdateAppointment(new R.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = id, Execute = "cancel" },
                    }, MindbodyGateway.WriteOptions, c), c);
                }
                return cancelled;
            },
            async c =>
            {
                // done when the booking is no longer live at the studio
                bool live = cancelKind == StudioClaimKinds.ClassCancel
                    ? await FindVisitAsync(clientId, startsAt, null, id, zone, c) != null
                    : (await FindAppointmentByIdAsync(clientId, startsAt, id, zone, c)) is { } a && !IsCancelled(a);
                return live ? null : cancelled;
            }, ct);

        await _store.SetStateAsync(booking.Key, StudioClaimStates.Cancelled);
        return result;
    }

    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, DateTimeOffset around, long id, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = around.ToOffset(zone.GetUtcOffset(around)).DateTime.Date;
        var page = await _mb.WalkAsync<Appointment>(async (offset, c) =>
        {
            var r = await _mb.StaffAsync(token => _mb.Client.AppointmentApi.GetStaffAppointments(new R.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioTime.Wire(day),
                RequestEndDate = StudioTime.Wire(day.AddDays(1)),
                RequestLimit = MindbodyGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), c);
            return (r.Appointments, r.PaginationResponse);
        }, ct, maxPages: 5);
        return page.Items.FirstOrDefault(a => a.Id == id);
    }

    // ===================================================================== claims

    /// <summary>
    /// claim -> Mindbody call -> record the result on the claim. A second request for the same thing is refused
    /// by the store and answered with the first one's result.
    /// </summary>
    private async Task<(int Status, string Json)> RunClaimedAsync(string key, string kind, string userName,
        Func<CancellationToken, Task<WriteOutcome>> work, Func<CancellationToken, Task<WriteOutcome?>> reconcile, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = new StudioClaim { Key = key, Kind = kind, UserName = userName };
            if (await _store.TryClaimAsync(claim))
                return await ExecuteAsync(key, work, reconcile, ct);

            var settled = await AwaitSettledAsync(key, reconcile, ct);
            if (settled != null) return (settled.StatusCode, settled.ResultJson ?? "{}");
            // the first call was refused and its claim released: take the claim and make the call ourselves
        }
    }

    private async Task<(int Status, string Json)> ExecuteAsync(string key,
        Func<CancellationToken, Task<WriteOutcome>> work, Func<CancellationToken, Task<WriteOutcome?>> reconcile, CancellationToken ct)
    {
        try
        {
            var outcome = await work(ct);
            return await RecordAsync(key, outcome);
        }
        catch (Exception ex) when (StudioErrors.IsUnknownOutcome(ex))
        {
            // the write may have landed: settle it by re-reading the studio before answering
            _logger.LogWarning(ex, "A studio write has an unknown outcome; re-reading the studio");
            using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            WriteOutcome? found;
            try
            {
                found = await reconcile(fresh.Token);
            }
            catch (Exception)
            {
                throw StudioException.Conflict("The request is still in progress; its outcome is not known yet. Repeat it to get the result.");
            }
            if (found != null) return await RecordAsync(key, found);
            await _store.ReleaseClaimAsync(key);
            throw new StudioException(503, "The request did not go through; it is safe to try again.");
        }
        catch (Exception ex)
        {
            await _store.ReleaseClaimAsync(key);   // the studio refused it: free the claim
            throw StudioErrors.Translate(ex);
        }
    }

    private async Task<(int Status, string Json)> RecordAsync(string key, WriteOutcome outcome)
    {
        var json = JsonSerializer.Serialize(outcome.Body, Json);
        await _store.CompleteAsync(key, StudioClaimStates.Done, outcome.Status, outcome.BookingId, json);
        return (outcome.Status, json);
    }

    private async Task<StudioClaim?> AwaitSettledAsync(string key, Func<CancellationToken, Task<WriteOutcome?>> reconcile, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var claim = await _store.GetClaimAsync(key);
                if (claim == null) return null;
                if (claim.State != StudioClaimStates.Pending) return claim;
                if (DateTime.UtcNow - claim.CreatedUtc > StaleAfter)
                {
                    // the first caller never finished (crashed instance): settle it from what the studio holds
                    try
                    {
                        var found = await reconcile(ct);
                        if (found != null)
                        {
                            await RecordAsync(key, found);
                            return await _store.GetClaimAsync(key);
                        }
                        await _store.ReleaseClaimAsync(key);
                        return null;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { }
                }
                await Task.Delay(PollEvery, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw StudioException.Conflict("The same request is still in progress. Repeat it shortly to get its result.");
        }
    }

    // ===================================================================== studio client (find-or-create)

    private async Task<string> EnsureClientAsync(string userName, ClientDetails details, bool allowCreate, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _store.GetClientAsync(userName);
            if (row is { State: StudioClientStates.Ready, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row == null)
            {
                if (!allowCreate) throw StudioException.Conflict("That shopper has no studio profile yet; they must make a first booking themselves.");
                await ValidateNewClientAsync(details, ct);
                if (await _store.TryClaimClientAsync(new StudioClient { UserName = userName, HomeLocationId = details.HomeLocationId }))
                    return await CreateClientAsync(userName, details, ct);
                continue;   // another request claimed it first: wait for it below
            }

            // someone else is creating it: wait for the result
            if (DateTime.UtcNow - row.CreatedUtc > StaleAfter && allowCreate)
            {
                await _store.ReleaseClientAsync(userName);   // abandoned: CreateClient re-reads the studio by name+email before adding
                continue;
            }
            try { await Task.Delay(PollEvery, ct); }
            catch (OperationCanceledException) { throw StudioException.Conflict("Your studio profile is still being created. Repeat the request shortly."); }
        }
    }

    private async Task ValidateNewClientAsync(ClientDetails d, CancellationToken ct)
    {
        string[] missing = new[]
        {
            (d.HomeLocationId is > 0 ? null : "homeLocationId"), Need(d.FirstName, "firstName"), Need(d.LastName, "lastName"),
            Need(d.AddressLine1, "addressLine1"), Need(d.City, "city"), Need(d.State, "state"), Need(d.PostalCode, "postalCode"),
            (d.DateOfBirth == null ? "dateOfBirth" : null), Need(d.MobilePhone, "mobilePhone"), Need(d.ReferredBy, "referredBy"),
        }.Where(m => m != null).Select(m => m!).ToArray();
        if (missing.Length > 0)
            throw StudioException.BadRequest("First booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");

        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || d.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        if (!referrals.Contains(d.ReferredBy!.Trim(), StringComparer.OrdinalIgnoreCase))
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var required = await _mb.GetRequiredClientFieldsAsync(ct);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unmet = required.Where(f => !held.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw StudioException.BadRequest("The studio also requires: " + string.Join(", ", unmet) + ", which this app does not collect.");

        static string? Need(string? v, string name) => string.IsNullOrWhiteSpace(v) ? name : null;
    }

    private async Task<string> CreateClientAsync(string userName, ClientDetails d, CancellationToken ct)
    {
        var email = await ResolveEmailAsync(userName);
        var first = d.FirstName!.Trim();
        var last = d.LastName!.Trim();

        async Task<string?> FindDuplicateAsync(CancellationToken c)
        {
            var page = await _mb.WalkAsync<ClientDuplicate>(async (offset, cc) =>
            {
                var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.GetClientDuplicates(new R.ClientApi.GetClientDuplicatesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestFirstName = first,
                    RequestLastName = last,
                    RequestEmail = email,
                    RequestLimit = MindbodyGateway.PageSize,
                    RequestOffset = offset,
                }, cancellationToken: cc), cc);
                return (r.ClientDuplicates, r.PaginationResponse);
            }, c, maxPages: 5);
            return page.Items.FirstOrDefault(x => !string.IsNullOrEmpty(x.Id)
                && string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        try
        {
            var id = await FindDuplicateAsync(ct);
            if (id == null)
            {
                try
                {
                    var r = await _mb.StaffAsync(token => _mb.Client.ClientApi.AddClient(new R.ClientApi.AddClientOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = first,
                            LastName = last,
                            Email = email,
                            AddressLine1 = d.AddressLine1!.Trim(),
                            City = d.City!.Trim(),
                            State = d.State!.Trim(),
                            PostalCode = d.PostalCode!.Trim(),
                            BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = d.MobilePhone!.Trim(),
                            ReferredBy = d.ReferredBy!.Trim(),
                            HomeLocation = new Location { Id = d.HomeLocationId },
                        },
                    }, MindbodyGateway.WriteOptions, ct), ct);
                    id = r.Client?.Id;
                    if (string.IsNullOrEmpty(id)) throw new StudioException(502, "The studio system did not return the new client.");
                }
                catch (Exception ex) when (StudioErrors.IsClientRefusal(ex))
                {
                    // the create may have lost a race: the client exists now, so adopt it
                    id = await FindDuplicateAsync(ct);
                    if (id == null) throw;
                }
            }
            await _store.MarkClientReadyAsync(userName, id);
            return id;
        }
        catch (Exception ex) when (StudioErrors.IsUnknownOutcome(ex))
        {
            using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? found;
            try { found = await FindDuplicateAsync(fresh.Token); }
            catch (Exception) { throw StudioException.Conflict("Your studio profile is still being created. Repeat the request shortly."); }
            if (found != null)
            {
                await _store.MarkClientReadyAsync(userName, found);
                return found;
            }
            await _store.ReleaseClientAsync(userName);
            throw new StudioException(503, "The studio profile was not created; it is safe to try again.");
        }
        catch (Exception ex)
        {
            await _store.ReleaseClientAsync(userName);
            throw StudioErrors.Translate(ex);
        }
    }

    private async Task<string> ResolveEmailAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
        if (string.IsNullOrWhiteSpace(email)) throw StudioException.BadRequest("Your account has no email address, which the studio needs.");
        return email.Trim();
    }
}
