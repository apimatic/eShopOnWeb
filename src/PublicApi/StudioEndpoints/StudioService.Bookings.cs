using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public partial class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";

    // ======================================================================================
    // 3a. Book a class (shopper)
    // ======================================================================================

    public async Task<StudioBookingResponse> BookClassAsync(string identityName, ClassBookingRequest request, CancellationToken ct)
    {
        var identity = NormalizeIdentity(identityName);
        if (request.ClassId <= 0)
            throw new StudioException(400, "A classId is required.");

        var key = $"class:{identity}:{request.ClassId}";

        // an app that re-sends a request that already succeeded must be told it succeeded
        var done = await FindDoneClaimAsync(key, ct);
        if (done is not null)
            return await ReplayClassAsync(done, request.ClassId, ct);

        var cls = await FindClassAsync(request.ClassId, null, forShopper: true, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var nowWall = await _clock.NowAsync(ct);
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (cls.StartDateTime!.Value.DateTime <= nowWall) throw new StudioException(409, "That class has already started.");
        if (IsFull(cls)) throw new StudioException(409, "That class is full.");

        var clientId = await EnsureClientAsync(identityName, identity, request, ct);
        return await BookClassCoreAsync(identity, key, clientId, cls, zone, ct);
    }

    // ======================================================================================
    // 6. Book for a shopper (front desk)
    // ======================================================================================

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminClassBookingRequest request, CancellationToken ct)
    {
        var identity = NormalizeIdentity(request.Shopper);
        if (request.ClassId <= 0)
            throw new StudioException(400, "A classId is required.");
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(request.ClassDate))
        {
            if (!DateOnly.TryParseExact(request.ClassDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                throw new StudioException(400, "classDate must be written yyyy-MM-dd.");
            date = d;
        }

        var link = await _claims.FindLinkAsync(identity, ct);
        if (link is not { State: StudioClientLink.Done })
            throw new StudioException(404, "That shopper has no studio client yet; they create it with their first booking.");

        var key = $"class:{identity}:{request.ClassId}";
        var done = await FindDoneClaimAsync(key, ct);
        if (done is not null)
            return await ReplayClassAsync(done, request.ClassId, ct);

        // any class in the timetable: no shopper-visibility rules, only that it exists and is not cancelled
        var cls = await FindClassAsync(request.ClassId, date, forShopper: false, ct);
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");

        var zone = await _clock.GetZoneAsync(ct);
        return await BookClassCoreAsync(identity, key, link.MindbodyClientId, cls, zone, ct);
    }

    private async Task<Class> FindClassAsync(int classId, DateOnly? date, bool forShopper, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var first = date ?? today;
        var last = date ?? today.AddDays(ClassSearchDays);

        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteClock.Wire(first.ToDateTime(TimeOnly.MinValue)),
            RequestEndDateTime = SiteClock.Wire(last.ToDateTime(TimeOnly.MinValue)),
            // shoppers only book what the studio shows them; the front desk sees the whole timetable
            RequestSchedulingWindow = forShopper ? true : null,
            RequestLimit = 10,
        }, cancellationToken: c), ct);

        var match = response.Classes?.FirstOrDefault(c => c.Id == classId);
        if (match is null || match.StartDateTime is null || match.EndDateTime is null)
            throw new StudioException(404, "There is no such class" + (forShopper ? " open for booking." : " in the timetable."));
        if (forShopper && match.Active != true)
            throw new StudioException(404, "There is no such class open for booking.");
        return match;
    }

    private async Task<StudioBookingClaim?> FindDoneClaimAsync(string key, CancellationToken ct)
    {
        var claim = await _claims.FindBookingByKeyAsync(key, ct);
        return claim is { State: StudioBookingClaim.Done, MindbodyId: not null } ? claim : null;
    }

    private async Task<StudioBookingResponse> ReplayClassAsync(StudioBookingClaim claim, int classId, CancellationToken ct)
    {
        var response = new StudioBookingResponse { BookingId = claim.MindbodyId!.Value, Kind = ClassKind, ClassId = classId, Replayed = true };
        try
        {
            var cls = await FindClassAsync(classId, null, forShopper: false, ct);
            var zone = await _clock.GetZoneAsync(ct);
            response.StartTime = SiteClock.Format(SiteClock.FromSdk(zone, cls.StartDateTime!.Value));
            response.EndTime = SiteClock.Format(SiteClock.FromSdk(zone, cls.EndDateTime!.Value));
        }
        catch (StudioException)
        {
            // the booking itself is certain; the class details are a courtesy
        }
        return response;
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(
        string identity, string key, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        StudioBookingResponse Result(long bookingId, bool replayed) => new()
        {
            BookingId = bookingId, Kind = ClassKind, ClassId = classId, Replayed = replayed,
            StartTime = SiteClock.Format(SiteClock.FromSdk(zone, cls.StartDateTime!.Value)),
            EndTime = SiteClock.Format(SiteClock.FromSdk(zone, cls.EndDateTime!.Value)),
        };

        // claim first: the store refuses a second request for this booking before the studio is called
        var (outcome, claim) = await _claims.ClaimBookingAsync(key, identity, ClassKind, ct);
        switch (outcome)
        {
            case ClaimOutcome.Replay:
                return Result(claim.MindbodyId ?? 0, true);
            case ClaimOutcome.InProgress:
            {
                var finished = await _claims.WaitForBookingAsync(key, ct);
                if (finished is { State: StudioBookingClaim.Done, MindbodyId: not null })
                    return Result(finished.MindbodyId.Value, true);
                throw new StudioException(409, "This booking is still being made, try again in a moment.");
            }
            case ClaimOutcome.AcquiredStale:
            {
                var visit = await FindVisitAsync(clientId, cls, zone, ct);
                if (visit?.Id is not null)
                {
                    await _claims.CompleteBookingAsync(claim, visit.Id, ct);
                    return Result(visit.Id.Value, true);
                }
                break;
            }
        }

        try
        {
            var response = await _gateway.WriteAsync((token, c) => _gateway.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, cancellationToken: c), ct);

            var visitId = response.Visit?.Id;
            if (visitId is null)
                throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);

            await _claims.CompleteBookingAsync(claim, visitId, ct);
            return Result(visitId.Value, false);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // the studio may have booked it: settle by reading the client's schedule
            using var settle = SettleBudget();
            VisitWithWaitlistInfo? found;
            try
            {
                found = await FindVisitAsync(clientId, cls, zone, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogError(ex, "Class booking {Key} outcome unknown and not re-readable; the claim stays pending", key);
                throw new StudioException(503, "The booking may or may not have been made; try again shortly.");
            }
            if (found?.Id is not null)
            {
                await _claims.CompleteBookingAsync(claim, found.Id, CancellationToken.None);
                return Result(found.Id.Value, false);
            }
            await _claims.ReleaseBookingAsync(claim);
            throw new StudioException(503, "The studio could not make the booking; try again.");
        }
        catch (StudioException)
        {
            await _claims.ReleaseBookingAsync(claim); // refused: give the claim back
            throw;
        }
    }

    /// <summary>A live (not cancelled) visit of this client in this class.</summary>
    private async Task<VisitWithWaitlistInfo?> FindVisitAsync(string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = SiteClock.Wire(cls.StartDateTime!.Value.DateTime.Date);
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientSchedule(
            new GetClientScheduleOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = day, RequestEndDate = day, RequestLimit = 200,
            }, cancellationToken: c), ct);
        return response.Visits?.FirstOrDefault(v => v.ClassId == cls.Id && !IsCancelled(v));
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true || v.AppointmentStatus?.Value is "Cancelled" or "LateCancelled";

    // ======================================================================================
    // 3b. Book a one-to-one session (shopper)
    // ======================================================================================

    public async Task<StudioBookingResponse> BookAppointmentAsync(string identityName, AppointmentBookingRequest request, CancellationToken ct)
    {
        var identity = NormalizeIdentity(identityName);
        if (request.SessionTypeId <= 0)
            throw new StudioException(400, "A sessionTypeId is required.");
        var zone = await _clock.GetZoneAsync(ct);
        var start = ParseStart(zone, request.StartTime);
        var key = $"appt:{identity}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmZ}";

        var done = await FindDoneClaimAsync(key, ct);
        if (done is not null)
            return AppointmentResult(zone, done.MindbodyId!.Value, request.SessionTypeId, start, await EndOfAsync(zone, request.SessionTypeId, start, ct), replayed: true);

        if (start.DateTime <= await _clock.NowAsync(ct))
            throw new StudioException(409, "That time has already passed.");

        var sessionType = await GetAppointmentSessionTypeAsync(request.SessionTypeId, ct);
        var grid = await GetGridAsync(request.SessionTypeId, ct);
        if (!grid.Contains(start.DateTime.TimeOfDay))
            throw new StudioException(400, "Sessions of this type do not start at that time.");

        var availability = await FindAvailabilityAsync(request.SessionTypeId, start, request.StaffId, zone, ct);
        var length = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 0;
        DateTimeOffset? end = length > 0 ? SiteClock.At(zone, start.DateTime.AddMinutes(length)) : null;

        var clientId = await EnsureClientAsync(identityName, identity, request, ct);
        var partnerId = "eshop-" + Hex(key, 24);

        var (outcome, claim) = await _claims.ClaimBookingAsync(key, identity, AppointmentKind, ct);
        switch (outcome)
        {
            case ClaimOutcome.Replay:
                return AppointmentResult(zone, claim.MindbodyId ?? 0, request.SessionTypeId, start, end, replayed: true);
            case ClaimOutcome.InProgress:
            {
                var finished = await _claims.WaitForBookingAsync(key, ct);
                if (finished is { State: StudioBookingClaim.Done, MindbodyId: not null })
                    return AppointmentResult(zone, finished.MindbodyId.Value, request.SessionTypeId, start, end, replayed: true);
                throw new StudioException(409, "This booking is still being made, try again in a moment.");
            }
            case ClaimOutcome.AcquiredStale:
            {
                var existing = await FindAppointmentAsync(clientId, partnerId, start, zone, ct);
                if (existing?.Id is not null)
                {
                    await _claims.CompleteBookingAsync(claim, existing.Id, ct);
                    return AppointmentResult(zone, existing.Id.Value, request.SessionTypeId, start, end, replayed: true);
                }
                break;
            }
        }

        try
        {
            var response = await _gateway.WriteAsync((token, c) => _gateway.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = availability.LocationId,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = availability.StaffId,
                        StartDateTime = SiteClock.Wire(start.DateTime),
                        SendEmail = false,
                        PartnerExternalId = partnerId,
                    },
                }, cancellationToken: c), ct);

            var id = response.Appointment?.Id;
            if (id is null)
                throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);

            await _claims.CompleteBookingAsync(claim, id, ct);
            return AppointmentResult(zone, id.Value, request.SessionTypeId, start, end, replayed: false);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // the studio may have booked it: settle by reading the client's appointments for our reference
            using var settle = SettleBudget();
            Appointment? found;
            try
            {
                found = await FindAppointmentAsync(clientId, partnerId, start, zone, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogError(ex, "Appointment booking {Key} outcome unknown and not re-readable; the claim stays pending", key);
                throw new StudioException(503, "The booking may or may not have been made; try again shortly.");
            }
            if (found?.Id is not null)
            {
                await _claims.CompleteBookingAsync(claim, found.Id, CancellationToken.None);
                return AppointmentResult(zone, found.Id.Value, request.SessionTypeId, start, end, replayed: false);
            }
            await _claims.ReleaseBookingAsync(claim);
            throw new StudioException(503, "The studio could not make the booking; try again.");
        }
        catch (StudioException)
        {
            await _claims.ReleaseBookingAsync(claim);
            throw;
        }
    }

    /// <summary>Best-effort end of a session (start + the type's length); null when it cannot be told.</summary>
    private async Task<DateTimeOffset?> EndOfAsync(TimeZoneInfo zone, int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        try
        {
            var type = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 0;
            return minutes > 0 ? SiteClock.At(zone, start.DateTime.AddMinutes(minutes)) : null;
        }
        catch (StudioException)
        {
            return null; // the booking itself is certain; the end time is a courtesy
        }
    }

    private static StudioBookingResponse AppointmentResult(TimeZoneInfo zone, long id, int sessionTypeId,
        DateTimeOffset start, DateTimeOffset? end, bool replayed) => new()
    {
        BookingId = id, Kind = AppointmentKind, SessionTypeId = sessionTypeId, Replayed = replayed,
        StartTime = SiteClock.Format(start), EndTime = end is null ? null : SiteClock.Format(end.Value),
    };

    /// <summary>
    /// A start time: with an offset it is that instant shown in the studio's time; without one it
    /// is already the studio's wall-clock time.
    /// </summary>
    private static DateTimeOffset ParseStart(TimeZoneInfo zone, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new StudioException(400, "A startTime is required.");
        text = text.Trim();
        DateTime wall;
        if (OffsetSuffix().IsMatch(text))
        {
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
                throw new StudioException(400, "startTime must be an ISO-8601 date-time.");
            wall = TimeZoneInfo.ConvertTime(instant, zone).DateTime;
        }
        else if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out wall))
            throw new StudioException(400, "startTime must be an ISO-8601 date-time.");

        if (wall.Second != 0 || wall.Millisecond != 0)
            throw new StudioException(400, "startTime must fall on a whole minute.");
        return SiteClock.At(zone, wall);
    }

    private sealed record ChosenAvailability(long StaffId, int LocationId);

    /// <summary>A trainer who is free to start a session of this type at that time.</summary>
    private async Task<ChosenAvailability> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset start, long? staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = SiteClock.Wire(start.DateTime.Date);
        var (items, _, complete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = day, RequestEndDate = SiteClock.Wire(start.DateTime.Date.AddDays(1)),
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.Availabilities, page.PaginationResponse?.TotalResults), LookupPageCap, ct);

        var wall = start.DateTime;
        var match = items
            .Where(a => a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is not null)
            .Where(a => staffId is null || a.Staff!.Id == staffId)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime)
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (match is not null)
            return new ChosenAvailability(match.Staff!.Id!.Value, match.Location!.Id!.Value);

        if (!complete)
            throw new StudioException(409, "Availability for that time could not be confirmed, try again.");
        throw new StudioException(409, staffId is null
            ? "No trainer is free at that time."
            : "That trainer is not free at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, string partnerId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = SiteClock.Wire(start.DateTime.Date);
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = day, RequestEndDate = day, RequestLimit = 200,
            }, cancellationToken: c), ct);
        return response.Appointments?.FirstOrDefault(a => a.PartnerExternalId == partnerId && !IsCancelled(a.Status?.Value));
    }

    private static bool IsCancelled(string? status) => status is "Cancelled" or "LateCancelled";

    // ======================================================================================
    // 4. Cancel
    // ======================================================================================

    public async Task<StudioCancelResponse> CancelClassBookingAsync(string identityName, long bookingId, CancellationToken ct)
    {
        var identity = NormalizeIdentity(identityName);
        var link = await _claims.FindLinkAsync(identity, ct);
        if (link is not { State: StudioClientLink.Done })
            throw new StudioException(404, "There is no such booking.");
        var clientId = link.MindbodyClientId;

        // an app re-sending a cancel that already went through is told it went through
        var claim = await _claims.FindBookingAsync(identity, ClassKind, bookingId, ct);
        if (claim is { State: StudioBookingClaim.Cancelled })
            return new StudioCancelResponse { BookingId = bookingId };

        // only the caller's own booking: it must be in the caller's own schedule
        var visit = await FindOwnVisitAsync(clientId, bookingId, ct);
        if (visit is null)
            throw new StudioException(404, "There is no such booking.");
        if (IsCancelled(visit) || visit.ClassId is null)
        {
            if (visit.ClassId is null) throw new StudioException(404, "There is no such class booking.");
            if (claim is not null) await _claims.MarkCancelledAsync(claim);
            return new StudioCancelResponse { BookingId = bookingId };
        }

        try
        {
            await _gateway.WriteAsync((token, c) => _gateway.Client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                        SendEmail = false,
                    },
                }, cancellationToken: c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // the studio may have cancelled it: the booking is gone from the schedule if it did
            using var settle = SettleBudget();
            VisitWithWaitlistInfo? after;
            try
            {
                after = await FindOwnVisitAsync(clientId, bookingId, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogError(ex, "Class cancel {BookingId} outcome unknown and not re-readable", bookingId);
                throw new StudioException(503, "The cancellation may or may not have gone through; try again shortly.");
            }
            if (after is not null && !IsCancelled(after))
                throw new StudioException(503, "The studio could not cancel the booking; try again.");
        }

        if (claim is not null) await _claims.MarkCancelledAsync(claim);
        return new StudioCancelResponse { BookingId = bookingId };
    }

    private async Task<VisitWithWaitlistInfo?> FindOwnVisitAsync(string clientId, long visitId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var from = SiteClock.Wire(today.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        var to = SiteClock.Wire(today.AddDays(ClassSearchDays).ToDateTime(TimeOnly.MinValue));

        var (visits, _, complete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = from, RequestEndDate = to, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.Visits, page.PaginationResponse?.TotalResults), LookupPageCap, ct);

        var match = visits.FirstOrDefault(v => v.Id == visitId);
        if (match is null && !complete)
            throw new StudioException(503, "Your schedule could not be read in full, try again.");
        return match;
    }

    public async Task<StudioCancelResponse> CancelAppointmentBookingAsync(string identityName, long bookingId, CancellationToken ct)
    {
        var identity = NormalizeIdentity(identityName);
        var link = await _claims.FindLinkAsync(identity, ct);
        if (link is not { State: StudioClientLink.Done })
            throw new StudioException(404, "There is no such booking.");
        var clientId = link.MindbodyClientId;

        var claim = await _claims.FindBookingAsync(identity, AppointmentKind, bookingId, ct);
        if (claim is { State: StudioBookingClaim.Cancelled })
            return new StudioCancelResponse { BookingId = bookingId };

        // only the caller's own booking: the appointment must belong to the caller's client
        var appointment = await FindOwnAppointmentAsync(clientId, bookingId, ct);
        if (appointment is null)
            throw new StudioException(404, "There is no such booking.");
        if (IsCancelled(appointment.Status?.Value))
        {
            if (claim is not null) await _claims.MarkCancelledAsync(claim);
            return new StudioCancelResponse { BookingId = bookingId };
        }

        try
        {
            await _gateway.WriteAsync((token, c) => _gateway.Client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                }, cancellationToken: c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            using var settle = SettleBudget();
            Appointment? after;
            try
            {
                after = await FindOwnAppointmentAsync(clientId, bookingId, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogError(ex, "Appointment cancel {BookingId} outcome unknown and not re-readable", bookingId);
                throw new StudioException(503, "The cancellation may or may not have gone through; try again shortly.");
            }
            if (after is not null && !IsCancelled(after.Status?.Value))
                throw new StudioException(503, "The studio could not cancel the booking; try again.");
        }

        if (claim is not null) await _claims.MarkCancelledAsync(claim);
        return new StudioCancelResponse { BookingId = bookingId };
    }

    private async Task<Appointment?> FindOwnAppointmentAsync(string clientId, long appointmentId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var from = SiteClock.Wire(today.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        var to = SiteClock.Wire(today.AddDays(365).ToDateTime(TimeOnly.MinValue));

        if (appointmentId is <= 0 or > int.MaxValue)
            return null; // the studio's appointment ids are 32-bit: this one cannot be anyone's
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestAppointmentIds = [(int)appointmentId], RequestClientId = clientId,
                RequestStartDate = from, RequestEndDate = to, RequestLimit = 10,
            }, cancellationToken: c), ct);
        // someone else's appointment is reported exactly like one that does not exist
        return response.Appointments?.FirstOrDefault(a => a.Id == appointmentId && string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
    }
}
