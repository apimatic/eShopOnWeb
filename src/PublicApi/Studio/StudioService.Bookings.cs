using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    /// <summary>What a booking handler learns from validating the request, before the claim is made.</summary>
    private record Prepared(
        int? ClassId, int? SessionTypeId, long? StaffId, int? LocationId, DateTimeOffset? Start, DateTimeOffset? End);

    // ---- 3a. book a class (shopper, or staff for a shopper) -----------------------------------

    public Task<StudioBookingDto> BookClassAsync(string user, BookClassRequest request, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
            var classId = request.ClassId.Value;
            var id = BookingId(user, StudioBooking.CLASS, classId.ToString());

            // A repeat of a booking that already went through answers the same success.
            if (await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct) is { State: StudioBooking.BOOKED } done)
                return ToDto(done);

            var clientId = await EnsureClientAsync(user, request, ct);
            return await BookAsync(user, clientId, StudioBooking.CLASS, classId.ToString(),
                c => PrepareClassAsync(classId, shopper: true, c), ct);
        });

    public Task<StudioBookingDto> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
            if (request.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
            var shopper = request.Shopper.Trim();
            var classId = request.ClassId.Value;
            var clientId = await RequireActiveClientAsync(shopper, ct);
            return await BookAsync(shopper, clientId, StudioBooking.CLASS, classId.ToString(),
                c => PrepareClassAsync(classId, shopper: false, c), ct);
        });

    private async Task<Prepared> PrepareClassAsync(int classId, bool shopper, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var today = SiteToday(zone);
        var response = await _gateway.CallAsync(token => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = AtSite(today.AddDays(-1).ToDateTime(TimeOnly.MinValue), zone),
            RequestEndDateTime = AtSite(today.AddDays(365).ToDateTime(TimeOnly.MinValue), zone),
            // Shoppers book what they can see; staff can place a shopper in any class of the timetable.
            RequestHideCanceledClasses = shopper ? true : null,
            RequestSchedulingWindow = shopper ? true : null,
        }, cancellationToken: ct), ct);

        var c = response.Classes?.FirstOrDefault(x => x.Id == classId);
        if (c?.StartDateTime is null || c.EndDateTime is null)
            throw new StudioException(404, $"Class {classId} is not in the timetable.");
        var start = AtSite(c.StartDateTime.Value, zone);
        var end = AtSite(c.EndDateTime.Value, zone);
        if (shopper)
        {
            if (c.Active != true) throw new StudioException(404, $"Class {classId} is not open to shoppers.");
            if (c.IsCanceled == true) throw new StudioException(409, "That class has been canceled.");
            if (end <= DateTimeOffset.UtcNow) throw new StudioException(409, "That class is already over.");
            if (c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value)
                throw new StudioException(409, "That class is full.");
        }
        return new Prepared(classId, null, null, c.Location?.Id, start, end);
    }

    // ---- 3b. book a one-to-one session --------------------------------------------------------

    public Task<StudioBookingDto> BookAppointmentAsync(string user, BookAppointmentRequest request, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            if (request.SessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
            if (request.StartTime is null) throw new StudioException(400, "'startTime' is required.");
            var sessionTypeId = request.SessionTypeId.Value;
            var startUtc = request.StartTime.Value.UtcDateTime;
            var key = $"{sessionTypeId}:{startUtc.Ticks}";
            var id = BookingId(user, StudioBooking.APPOINTMENT, key);

            if (await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct) is { State: StudioBooking.BOOKED } done)
                return ToDto(done);

            var clientId = await EnsureClientAsync(user, request, ct);
            return await BookAsync(user, clientId, StudioBooking.APPOINTMENT, key,
                c => PrepareAppointmentAsync(sessionTypeId, request, c), ct);
        });

    private async Task<Prepared> PrepareAppointmentAsync(int sessionTypeId, BookAppointmentRequest request, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var sessionType = await FindSessionTypeAsync(sessionTypeId, ct);
        var length = sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60;

        var start = AtSite(TimeZoneInfo.ConvertTime(request.StartTime!.Value, zone).DateTime, zone);
        if (start <= DateTimeOffset.UtcNow) throw new StudioException(400, "That time has already passed.");

        // The start must be one of the times offered for this session type that day.
        var offered = await GetStartTimesAsync(sessionTypeId, ct);
        if (!offered.Contains(TimeOnly.FromDateTime(start.DateTime)))
            throw new StudioException(400, "That is not a time a session of this type can start.");

        // ... and a trainer must be free then.
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, truncated) = await _gateway.ReadAllAsync<Availability>(async (token, offset, limit) =>
        {
            var r = await _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = AtSite(day.ToDateTime(TimeOnly.MinValue), zone),
                RequestEndDate = AtSite(day.ToDateTime(TimeOnly.MinValue), zone),
                RequestLocationIds = request.LocationId is > 0 ? [request.LocationId.Value] : null,
                RequestStaffIds = request.TrainerId is > 0 ? [request.TrainerId.Value] : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

        var wall = start.DateTime;
        var match = items
            .Where(a => a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall)
            .Where(a => a.BookableEndDateTime.HasValue
                ? wall <= a.BookableEndDateTime.Value.DateTime
                : a.EndDateTime.HasValue && wall.AddMinutes(length) <= a.EndDateTime.Value.DateTime)
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (match is null)
        {
            if (truncated) throw new StudioException(503, "Trainer availability could not be read in full; try again.");
            throw new StudioException(409, "No trainer is free at that time.");
        }
        return new Prepared(null, sessionTypeId, match.Staff!.Id, match.Location!.Id, start, start.AddMinutes(length));
    }

    // ---- the claim -> call -> record flow shared by every booking -----------------------------

    private async Task<StudioBookingDto> BookAsync(string owner, string clientId, string kind, string key,
        Func<CancellationToken, Task<Prepared>> prepare, CancellationToken ct)
    {
        var id = BookingId(owner, kind, key);
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == id, ct);

        if (row != null)
        {
            switch (row.State)
            {
                case StudioBooking.BOOKED:
                    return ToDto(row);
                case StudioBooking.CANCELLING:
                    throw new StudioException(409, "That booking is being cancelled.");
                case StudioBooking.PENDING:
                    // An earlier try may have gone through after the app stopped waiting.
                    var settled = await SettleBookingAsync(row);
                    if (settled.Id is { } found)
                    {
                        await MarkBookedAsync(row, found);
                        return ToDto(row);
                    }
                    if (!settled.Known || DateTimeOffset.UtcNow - row.UpdatedAt < ClaimLease)
                        throw new StudioException(409, "That booking is already being made; try again in a moment.");
                    break;
            }
        }

        var p = await prepare(ct);

        // Claim before calling Mindbody: the primary key refuses a second claim for the same target.
        var created = row is null;
        if (row is null)
        {
            row = new StudioBooking { Id = id, Owner = owner, Kind = kind, MindbodyClientId = clientId };
            Fill(row, p);
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, CancellationToken.None);
                if (existing is { State: StudioBooking.BOOKED }) return ToDto(existing);
                throw new StudioException(409, "That booking is already being made; try again in a moment.");
            }
        }
        else
        {
            Fill(row, p);
            row.State = StudioBooking.PENDING;
            row.Version++;
            try { await _db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateConcurrencyException) { throw new StudioException(409, "That booking is already being made; try again in a moment."); }
        }

        try
        {
            var mindbodyId = kind == StudioBooking.CLASS ? await AddToClassAsync(row, ct) : await AddAppointmentAsync(row, ct);
            await MarkBookedAsync(row, mindbodyId);
            _logger.LogInformation("Booked {Kind} {BookingId} for {Owner} (Mindbody {MindbodyId})", kind, id, owner, mindbodyId);
            return ToDto(row);
        }
        catch (Exception ex) when (ex is StudioOutcomeUnknownException or OperationCanceledException)
        {
            // The write may have landed: settle it from Mindbody before answering.
            var found = (await SettleBookingAsync(row)).Id;
            if (found != null)
            {
                await MarkBookedAsync(row, found);
                return ToDto(row);
            }
            _logger.LogWarning("Booking {BookingId} has an unknown outcome; left pending", id);
            throw new StudioOutcomeUnknownException("The studio system did not confirm the booking in time; try again.", ex);
        }
        catch (StudioException)
        {
            // Mindbody refused: release the claim.
            if (created) _db.StudioBookings.Remove(row);
            else { row.State = StudioBooking.CANCELLED; row.Version++; }
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private static void Fill(StudioBooking row, Prepared p)
    {
        row.ClassId = p.ClassId;
        row.SessionTypeId = p.SessionTypeId;
        row.StaffId = p.StaffId;
        row.LocationId = p.LocationId;
        row.StartTime = p.Start;
        row.EndTime = p.End;
        row.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task MarkBookedAsync(StudioBooking row, long? mindbodyId)
    {
        row.State = StudioBooking.BOOKED;
        row.MindbodyId = mindbodyId;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<long?> AddToClassAsync(StudioBooking row, CancellationToken ct)
    {
        var r = await _gateway.CallAsync(token => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = row.MindbodyClientId, ClassId = row.ClassId!.Value },
        }, cancellationToken: ct), ct, isWrite: true);

        if (r.Visit is null) throw new StudioOutcomeUnknownException("The studio system's answer about the booking could not be read.");
        if (r.Visit.WaitlistEntryId.HasValue) throw new StudioException(409, "That class is full.");
        return r.Visit.Id;
    }

    private async Task<long?> AddAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        var r = await _gateway.CallAsync(token => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            Body = new AddAppointmentRequest
            {
                ClientId = row.MindbodyClientId,
                LocationId = row.LocationId!.Value,
                SessionTypeId = row.SessionTypeId,
                StaffId = row.StaffId,
                StartDateTime = row.StartTime,
            },
        }, cancellationToken: ct), ct, isWrite: true);

        if (r.Appointment?.Id is null) throw new StudioOutcomeUnknownException("The studio system's answer about the booking could not be read.");
        return r.Appointment.Id;
    }

    // ---- settling unknown outcomes ------------------------------------------------------------

    /// <summary>
    /// Re-reads Mindbody for the booking. <c>Known</c> is false when the re-read itself failed (still unknown);
    /// otherwise <c>Id</c> is the Mindbody id when Mindbody holds the booking, or null when it does not.
    /// </summary>
    private async Task<(bool Known, long? Id)> SettleBookingAsync(StudioBooking row)
    {
        using var settle = SettleSource();
        try
        {
            return (true, await FindBookingAsync(row, settle.Token));
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return (false, null);
        }
    }

    private async Task<long?> FindBookingAsync(StudioBooking row, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var day = DateOnly.FromDateTime((row.StartTime ?? DateTimeOffset.UtcNow).DateTime);
        var from = AtSite(day.ToDateTime(TimeOnly.MinValue), zone);
        var to = AtSite(day.ToDateTime(new TimeOnly(23, 59, 59)), zone);

        if (row.Kind == StudioBooking.CLASS)
        {
            var (visits, _) = await _gateway.ReadAllAsync<Visit>(async (token, offset, limit) =>
            {
                var r = await _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClientId = row.MindbodyClientId,
                    RequestStartDate = from,
                    RequestEndDate = to,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            }, ct);
            return visits.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true)?.Id;
        }

        var (appointments, _) = await _gateway.ReadAllAsync<Appointment>(async (token, offset, limit) =>
        {
            var r = await _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = from,
                RequestEndDate = to,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        var startWall = row.StartTime?.DateTime;
        return appointments.FirstOrDefault(a =>
            a.SessionTypeId == row.SessionTypeId
            && a.StartDateTime?.DateTime == startWall
            && a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled
            && a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled)?.Id;
    }

    // ---- 4. cancel ----------------------------------------------------------------------------

    public Task<StudioBookingDto> CancelAsync(string user, string kind, string bookingId, CancellationToken requestCt) =>
        WithBudgetAsync(requestCt, async ct =>
        {
            // Only the shopper's own booking; anything else looks like it does not exist.
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId, ct);
            if (row is null || row.Owner != user || row.Kind != kind)
                throw new StudioException(404, "No such booking.");

            switch (row.State)
            {
                case StudioBooking.CANCELLED:
                    return ToDto(row);
                case StudioBooking.PENDING:
                    // The booking never completed (or is still being made).
                    var pending = await SettleBookingAsync(row);
                    if (pending.Known && pending.Id is null && DateTimeOffset.UtcNow - row.UpdatedAt >= ClaimLease)
                    {
                        await MarkCancelledAsync(row);
                        return ToDto(row);
                    }
                    throw new StudioException(409, "That booking is still being made; try again in a moment.");
                case StudioBooking.CANCELLING:
                    var cancelling = await SettleBookingAsync(row);
                    if (cancelling.Known && cancelling.Id is null)
                    {
                        await MarkCancelledAsync(row);
                        return ToDto(row);
                    }
                    if (!cancelling.Known || DateTimeOffset.UtcNow - row.UpdatedAt < ClaimLease)
                        throw new StudioException(409, "That booking is already being cancelled; try again in a moment.");
                    break;
            }

            // Claim the cancellation: a second concurrent cancel is refused by the concurrency token.
            row.State = StudioBooking.CANCELLING;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.Version++;
            try { await _db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateConcurrencyException) { throw new StudioException(409, "That booking is already being cancelled; try again in a moment."); }

            try
            {
                if (kind == StudioBooking.CLASS) await RemoveFromClassAsync(row, ct);
                else await CancelAppointmentAsync(row, ct);
                await MarkCancelledAsync(row);
                _logger.LogInformation("Cancelled {Kind} {BookingId} for {Owner}", kind, bookingId, user);
                return ToDto(row);
            }
            catch (Exception ex) when (ex is StudioOutcomeUnknownException or OperationCanceledException)
            {
                var gone = await SettleBookingAsync(row);
                if (gone.Known && gone.Id is null)
                {
                    await MarkCancelledAsync(row);
                    return ToDto(row);
                }
                _logger.LogWarning("Cancellation {BookingId} has an unknown outcome; left cancelling", bookingId);
                throw new StudioOutcomeUnknownException("The studio system did not confirm the cancellation in time; try again.", ex);
            }
            catch (StudioException)
            {
                // Mindbody refused: the booking stands.
                row.State = StudioBooking.BOOKED;
                row.Version++;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        });

    private async Task MarkCancelledAsync(StudioBooking row)
    {
        row.State = StudioBooking.CANCELLED;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RemoveFromClassAsync(StudioBooking row, CancellationToken ct)
    {
        await _gateway.CallAsync(token => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            Body = new RemoveClientFromClassRequest
            {
                ClientId = row.MindbodyClientId,
                ClassId = row.ClassId!.Value,
                VisitId = row.MindbodyId is { } v and <= int.MaxValue ? (int)v : null,
            },
        }, cancellationToken: ct), ct, isWrite: true);
    }

    private async Task CancelAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        await _gateway.CallAsync(token => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyId!.Value, Execute = "cancel" },
        }, cancellationToken: ct), ct, isWrite: true);
    }
}
