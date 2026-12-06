using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed partial class StudioService
{
    private sealed record BookingFact(long Id, DateTimeOffset? Start, DateTimeOffset? End);

    /// <summary>The store refused a second claim for the same primary key (SQL Server: DbUpdateException; the in-memory provider: ArgumentException).</summary>
    private static bool IsKeyConflict(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static bool IsRefusal(StudioException ex) => ex is not StudioUnknownOutcomeException && ex.StatusCode is >= 400 and < 500;

    private static bool IsClientMissing(StudioException ex)
        => (ex.Code?.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase) ?? false)
           || (ex.Message.Contains("client", StringComparison.OrdinalIgnoreCase) && ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ 3b. class booking

    public Task<StudioBookingResponse> BookClassAsync(string correlationId, string userName, ClassBookingBody body, CancellationToken ct)
        => BoundedAsync(ct, token => BookClassCoreAsync(correlationId, userName, body.ClassId, body, admin: false, token));

    /// <summary>A front-desk operator places a shopper in any class of the timetable.</summary>
    public Task<StudioBookingResponse> BookClassForShopperAsync(string correlationId, string shopperUserName, int classId, CancellationToken ct)
        => BoundedAsync(ct, token => BookClassCoreAsync(correlationId, shopperUserName, classId, null, admin: true, token));

    private async Task<StudioBookingResponse> BookClassCoreAsync(string correlationId, string userName, int classId, StudioClientDetails? details, bool admin, CancellationToken ct)
    {
        var key = classId.ToString(CultureInfo_Invariant);

        // The same request again (the app resends when it gets no answer): answer with the booking already made.
        var prior = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == ClassKind && b.Key == key, ct);
        if (prior is { Status: StudioClaimStatus.Completed, MindbodyBookingId: not null })
        {
            return ToBookingResponse(correlationId, prior, classId, null);
        }

        var zone = await _gw.GetSiteZoneAsync(ct);
        var cls = await RequireClassAsync(classId, requireShopperVisible: !admin, zone, ct);

        string clientId;
        if (admin)
        {
            clientId = await LinkedClientIdAsync(userName, ct)
                ?? throw new StudioException(409, $"'{userName}' has not made a first booking yet, so has no studio profile.");
        }
        else
        {
            clientId = await EnsureClientAsync(userName, details, ct);
        }

        var (row, replayed) = await ClaimBookingAsync(userName, ClassKind, key, clientId, async token =>
        {
            var visit = await FindClassVisitAsync(clientId, classId, zone, token);
            return visit;
        }, ct);
        if (replayed)
        {
            return ToBookingResponse(correlationId, row, classId, null);
        }

        try
        {
            AddClientToClassResponse response;
            try
            {
                response = await AddToClassAsync(clientId, classId, ct);
            }
            catch (StudioUnknownOutcomeException)
            {
                // The write may have landed: re-read the client's schedule by the class we sent.
                var fact = await TrySettleAsync(token => FindClassVisitAsync(clientId, classId, zone, token));
                if (fact is not null)
                {
                    await CompleteBookingAsync(row, fact, clientId);
                    return ToBookingResponse(correlationId, row, classId, null);
                }

                await MarkUnknownAsync(row);
                throw;
            }
            catch (StudioException ex) when (IsRefusal(ex))
            {
                // Already booked (by an earlier request or another channel)? Answer with what the studio holds.
                var fact = await FindClassVisitAsync(clientId, classId, zone, ct);
                if (fact is not null)
                {
                    await CompleteBookingAsync(row, fact, clientId);
                    return ToBookingResponse(correlationId, row, classId, null);
                }

                if (!admin && IsClientMissing(ex))
                {
                    // The linked client is gone from the studio: create it again from this request's details, then send once more.
                    await DropLinkAsync(userName);
                    clientId = await EnsureClientAsync(userName, details, ct);
                    response = await AddToClassAsync(clientId, classId, ct);
                }
                else
                {
                    throw;
                }
            }

            var visit = response.Visit;
            if (visit?.Id is null)
            {
                throw new StudioUnknownOutcomeException(502, "The studio did not return the booking.");
            }

            var made = new BookingFact(
                visit.Id.Value,
                visit.StartDateTime is { } s ? FromSiteClock(s, zone) : FromSiteClock(cls.StartDateTime!.Value, zone),
                visit.EndDateTime is { } e ? FromSiteClock(e, zone) : FromSiteClock(cls.EndDateTime!.Value, zone));
            await CompleteBookingAsync(row, made, clientId);
            return ToBookingResponse(correlationId, row, classId, null);
        }
        catch (StudioException) when (row.Status == StudioClaimStatus.Pending)
        {
            await ReleaseAsync(row); // refused for good
            throw;
        }
    }

    private Task<AddClientToClassResponse> AddToClassAsync(string clientId, int classId, CancellationToken ct)
        => _gw.CallAsync(auth => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, cancellationToken: ct), ct);

    private async Task<Class> RequireClassAsync(int classId, bool requireShopperVisible, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = Today(zone);
        var (list, _, complete) = await ReadClassesAsync(today.AddDays(-1), today.AddDays(400), [classId], ct);
        var cls = list.FirstOrDefault(c => c.Id == classId && c.StartDateTime is not null && c.EndDateTime is not null);
        if (cls is null)
        {
            if (!complete)
            {
                throw new StudioException(503, "The studio timetable could not be read in full; try again.");
            }

            throw new StudioException(404, $"Class {classId} is not in the studio timetable.");
        }

        if (cls.IsCanceled == true)
        {
            throw new StudioException(409, $"Class {classId} has been cancelled.");
        }

        if (requireShopperVisible)
        {
            if (cls.Active != true)
            {
                throw new StudioException(404, $"Class {classId} is not a class shoppers can attend.");
            }

            if (FromSiteClock(cls.EndDateTime!.Value, zone) <= DateTimeOffset.UtcNow)
            {
                throw new StudioException(409, $"Class {classId} has already finished.");
            }
        }

        return cls;
    }

    private async Task<BookingFact?> FindClassVisitAsync(string clientId, int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await ReadScheduleWideAsync(clientId, ct);
        var v = visits.FirstOrDefault(x => x.ClassId == classId && x.Id is not null && x.LateCancelled != true);
        return v is null ? null : new BookingFact(v.Id!.Value, Site(v.StartDateTime, zone), Site(v.EndDateTime, zone));
    }

    private static DateTimeOffset? Site(DateTimeOffset? t, TimeZoneInfo zone) => t is { } v ? FromSiteClock(v, zone) : null;

    // ------------------------------------------------------------------ 3c. appointment booking

    public Task<StudioBookingResponse> BookAppointmentAsync(string correlationId, string userName, AppointmentBookingBody body, CancellationToken ct)
        => BoundedAsync(ct, token => BookAppointmentCoreAsync(correlationId, userName, body, token));

    private async Task<StudioBookingResponse> BookAppointmentCoreAsync(string correlationId, string userName, AppointmentBookingBody body, CancellationToken ct)
    {
        var start = body.StartDateTime.ToUniversalTime();
        var key = $"{body.SessionTypeId}|{start:yyyyMMddTHHmmZ}";

        var prior = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == AppointmentKind && b.Key == key, ct);
        if (prior is { Status: StudioClaimStatus.Completed, MindbodyBookingId: not null })
        {
            return ToBookingResponse(correlationId, prior, null, body.SessionTypeId);
        }

        if (body.StartDateTime == default)
        {
            throw new StudioException(400, "startDateTime is required.");
        }

        if (start <= DateTimeOffset.UtcNow)
        {
            throw new StudioException(409, "startDateTime must be in the future.");
        }

        var zone = await _gw.GetSiteZoneAsync(ct);
        var type = await RequireSessionTypeAsync(body.SessionTypeId, ct);
        var availability = await RequireAvailabilityAsync(body, start, zone, ct);
        var staffId = availability.Staff?.Id ?? throw new StudioException(502, "The studio did not name the trainer for this time.");
        var end = type.DefaultTimeLength is { } minutes ? start.AddMinutes(minutes) : (DateTimeOffset?)null;

        var clientId = await EnsureClientAsync(userName, body, ct);

        var (row, replayed) = await ClaimBookingAsync(userName, AppointmentKind, key, clientId,
            token => FindAppointmentAsync(clientId, start, zone, token), ct);
        if (replayed)
        {
            return ToBookingResponse(correlationId, row, null, body.SessionTypeId);
        }

        try
        {
            AddAppointmentResponse response;
            try
            {
                response = await AddAppointmentAsync(clientId, body, start, end, staffId, zone, ct);
            }
            catch (StudioUnknownOutcomeException)
            {
                var fact = await TrySettleAsync(token => FindAppointmentAsync(clientId, start, zone, token));
                if (fact is not null)
                {
                    await CompleteBookingAsync(row, fact, clientId);
                    return ToBookingResponse(correlationId, row, null, body.SessionTypeId);
                }

                await MarkUnknownAsync(row);
                throw;
            }
            catch (StudioException ex) when (IsRefusal(ex))
            {
                var fact = await FindAppointmentAsync(clientId, start, zone, ct);
                if (fact is not null)
                {
                    await CompleteBookingAsync(row, fact, clientId);
                    return ToBookingResponse(correlationId, row, null, body.SessionTypeId);
                }

                if (!IsClientMissing(ex))
                {
                    throw;
                }

                await DropLinkAsync(userName);
                clientId = await EnsureClientAsync(userName, body, ct);
                response = await AddAppointmentAsync(clientId, body, start, end, staffId, zone, ct);
            }

            var appt = response.Appointment;
            if (appt?.Id is null)
            {
                throw new StudioUnknownOutcomeException(502, "The studio did not return the booking.");
            }

            await CompleteBookingAsync(row, new BookingFact(appt.Id.Value, TimeZoneInfo.ConvertTime(start, zone), end is { } e ? TimeZoneInfo.ConvertTime(e, zone) : null), clientId);
            return ToBookingResponse(correlationId, row, null, body.SessionTypeId);
        }
        catch (StudioException) when (row.Status == StudioClaimStatus.Pending)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    /// <summary>
    /// The studio reads the clock of a UTC-labelled time as its own local clock (a "-08:00" time is converted first and then
    /// read as local, which lands hours away). So the site-local clock goes out labelled UTC.
    /// </summary>
    private static DateTimeOffset AsStudioClock(DateTimeOffset instant, TimeZoneInfo zone)
        => new(DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private Task<AddAppointmentResponse> AddAppointmentAsync(string clientId, AppointmentBookingBody body, DateTimeOffset start, DateTimeOffset? end, long staffId, TimeZoneInfo zone, CancellationToken ct)
        => _gw.CallAsync(auth => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
            Body = new AddAppointmentRequest
            {
                ClientId = clientId,
                LocationId = body.LocationId,
                SessionTypeId = body.SessionTypeId,
                StaffId = staffId,
                StartDateTime = AsStudioClock(start, zone),
                EndDateTime = end is { } e ? AsStudioClock(e, zone) : null,
            },
        }, cancellationToken: ct), ct);

    /// <summary>The (session type, time, trainer, location) a shopper books must be one the studio says is bookable.</summary>
    private async Task<Availability> RequireAvailabilityAsync(AppointmentBookingBody body, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var (items, _, complete) = await ReadPagesAsync<Availability>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync(auth => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [body.SessionTypeId],
                RequestLocationIds = [body.LocationId],
                RequestStaffIds = body.StaffId is { } s ? [s] : null,
                RequestStartDate = DateOnWire(day),
                RequestEndDate = DateOnWire(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        // These times carry their real offset on the wire.
        var match = items.FirstOrDefault(a =>
            a.Location?.Id == body.LocationId
            && (body.StaffId is null || a.Staff?.Id == body.StaffId)
            && a.StartDateTime is { } s && a.BookableEndDateTime is { } e
            && start >= s && start <= e);
        if (match is null)
        {
            if (!complete)
            {
                throw new StudioException(503, "The bookable times could not be read in full; try again.");
            }

            throw new StudioException(409, "That session time is not bookable (no trainer is free then at that location).");
        }

        return match;
    }

    private async Task<BookingFact?> FindAppointmentAsync(string clientId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await ReadScheduleWideAsync(clientId, ct);
        var v = visits.FirstOrDefault(x => x.AppointmentId > 0 && x.LateCancelled != true
            && x.StartDateTime is { } s && FromSiteClock(s, zone) == start);
        return v is null ? null : new BookingFact(v.AppointmentId!.Value, Site(v.StartDateTime, zone), Site(v.EndDateTime, zone));
    }

    // ------------------------------------------------------------------ booking claims

    private static readonly System.Globalization.CultureInfo CultureInfo_Invariant = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>
    /// Claim → studio call → record. The claim is a row whose primary key is (user, kind, key): the second request for the
    /// same booking is refused by the store before it can reach the studio.
    /// </summary>
    private async Task<(StudioBooking Row, bool Replayed)> ClaimBookingAsync(
        string userName, string kind, string key, string clientId,
        Func<CancellationToken, Task<BookingFact?>> findInStudio, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = new StudioBooking
            {
                UserName = userName, Kind = kind, Key = key, MindbodyClientId = clientId,
                Status = StudioClaimStatus.Pending, UpdatedUtc = DateTimeOffset.UtcNow,
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct); // the claim
                return (row, false);
            }
            catch (Exception ex) when (IsKeyConflict(ex))
            {
                _db.ChangeTracker.Clear();
                var other = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.Key == key, ct);
                if (other is null)
                {
                    continue;
                }

                if (other.Status == StudioClaimStatus.Completed)
                {
                    return (other, true); // done already: answer with it
                }

                if (other.Status == StudioClaimStatus.Pending && DateTimeOffset.UtcNow - other.UpdatedUtc < StaleClaim)
                {
                    // The same request is in flight (the app resent it): wait for its result instead of failing.
                    var finished = await WaitAsync(async () =>
                    {
                        var r = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.Key == key, ct);
                        return r is null ? (true, null) : (r.Status != StudioClaimStatus.Pending, r.Status == StudioClaimStatus.Completed ? r : null);
                    }, ct);
                    if (finished is not null)
                    {
                        return (finished, true);
                    }

                    if (await _db.StudioBookings.AsNoTracking().AnyAsync(b => b.UserName == userName && b.Kind == kind && b.Key == key && b.Status == StudioClaimStatus.Pending, ct))
                    {
                        throw new StudioException(409, "This booking is still being processed; try again in a moment.");
                    }

                    continue;
                }

                if (other.Status is StudioClaimStatus.Unknown or StudioClaimStatus.Pending)
                {
                    var fact = await findInStudio(ct); // settle what the earlier request left unknown
                    if (fact is not null)
                    {
                        await CompleteBookingAsync(other, fact, clientId);
                        return (other, true);
                    }
                }

                // Cancelled earlier, or never reached the studio: the slot is free to book again.
                _db.StudioBookings.Remove(other);
                await _db.SaveChangesAsync(ct);
            }
        }

        throw new StudioException(409, "This booking is already being processed; try again in a moment.");
    }

    private async Task CompleteBookingAsync(StudioBooking row, BookingFact fact, string clientId)
    {
        row.Status = StudioClaimStatus.Completed;
        row.MindbodyBookingId = fact.Id;
        row.MindbodyClientId = clientId;
        row.StartTime = fact.Start;
        row.EndTime = fact.End;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkUnknownAsync(StudioBooking row)
    {
        row.Status = StudioClaimStatus.Unknown; // the next request for the same booking settles it
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<BookingFact?> TrySettleAsync(Func<CancellationToken, Task<BookingFact?>> find)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await find(cts.Token);
        }
        catch (StudioException)
        {
            return null; // still unknown
        }
    }

    private async Task DropLinkAsync(string userName)
    {
        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == userName, CancellationToken.None);
        if (link is not null)
        {
            await ReleaseAsync(link);
        }
    }

    private static StudioBookingResponse ToBookingResponse(string correlationId, StudioBooking row, int? classId, int? sessionTypeId)
        => new(correlationId, row.Kind, row.MindbodyBookingId ?? 0, classId, sessionTypeId, row.StartTime, row.EndTime, "booked");

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancelResponse> CancelAsync(string correlationId, string userName, string kind, long bookingId, CancellationToken ct)
        => BoundedAsync(ct, token => CancelCoreAsync(correlationId, userName, kind, bookingId, token));

    private async Task<StudioCancelResponse> CancelCoreAsync(string correlationId, string userName, string kind, long bookingId, CancellationToken ct)
    {
        var done = new StudioCancelResponse(correlationId, kind, bookingId, "cancelled");
        var clientId = await LinkedClientIdAsync(userName, ct)
            ?? throw new StudioException(404, "No such booking.");

        // Ownership comes from the studio: the booking must be on the schedule of this shopper's own client.
        var visits = await ReadScheduleWideAsync(clientId, ct);
        var visit = kind == ClassKind
            ? visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId > 0)
            : visits.FirstOrDefault(v => v.AppointmentId == bookingId);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = new StudioCancellation { Kind = kind, BookingId = bookingId, UserName = userName, Status = StudioClaimStatus.Pending, UpdatedUtc = DateTimeOffset.UtcNow };
            if (visit is null)
            {
                // Not on the schedule: either already cancelled by this shopper (the app resent the request) or not theirs.
                var earlier = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId && c.UserName == userName, ct);
                if (earlier is null)
                {
                    throw new StudioException(404, "No such booking.");
                }

                if (earlier.Status != StudioClaimStatus.Completed)
                {
                    earlier.Status = StudioClaimStatus.Completed; // it is gone from the schedule: settled
                    earlier.UpdatedUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    await MarkBookingCancelledAsync(userName, kind, bookingId);
                }

                return done;
            }

            _db.StudioCancellations.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct); // the claim
            }
            catch (Exception ex) when (IsKeyConflict(ex))
            {
                _db.ChangeTracker.Clear();
                var other = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId, ct);
                if (other is null)
                {
                    continue;
                }

                if (other.UserName != userName)
                {
                    throw new StudioException(404, "No such booking.");
                }

                if (other.Status == StudioClaimStatus.Pending && DateTimeOffset.UtcNow - other.UpdatedUtc < StaleClaim)
                {
                    // The same request is in flight (the app resent it): wait for its result instead of failing.
                    var finished = await WaitAsync(async () =>
                    {
                        var r = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId, ct);
                        return r is null ? (true, null) : (r.Status != StudioClaimStatus.Pending, r.Status == StudioClaimStatus.Completed ? r : null);
                    }, ct);
                    if (finished is not null)
                    {
                        return done;
                    }

                    if (await _db.StudioCancellations.AsNoTracking().AnyAsync(c => c.Kind == kind && c.BookingId == bookingId && c.Status == StudioClaimStatus.Pending, ct))
                    {
                        throw new StudioException(409, "This cancellation is still being processed; try again in a moment.");
                    }

                    continue;
                }

                // Completed but the booking is on the schedule again, or Unknown/stale: take the claim over and cancel.
                _db.StudioCancellations.Remove(other);
                await _db.SaveChangesAsync(ct);
                continue;
            }

            try
            {
                try
                {
                    await SendCancelAsync(kind, clientId, bookingId, visit, ct);
                }
                catch (StudioUnknownOutcomeException)
                {
                    if (await TrySettleGoneAsync(clientId, kind, bookingId))
                    {
                        await CompleteCancellationAsync(row, userName, kind, bookingId);
                        return done;
                    }

                    row.Status = StudioClaimStatus.Unknown;
                    row.UpdatedUtc = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                catch (StudioException ex) when (IsRefusal(ex))
                {
                    // Already cancelled? Then it is gone from the schedule: answer with success.
                    var again = await ReadScheduleWideAsync(clientId, ct);
                    var stillThere = kind == ClassKind
                        ? again.Any(v => v.Id == bookingId && v.ClassId > 0)
                        : again.Any(v => v.AppointmentId == bookingId);
                    if (stillThere)
                    {
                        throw;
                    }
                }

                await CompleteCancellationAsync(row, userName, kind, bookingId);
                return done;
            }
            catch (StudioException) when (row.Status == StudioClaimStatus.Pending)
            {
                await ReleaseAsync(row);
                throw;
            }
        }

        throw new StudioException(409, "This cancellation is already being processed; try again in a moment.");
    }

    private Task SendCancelAsync(string kind, string clientId, long bookingId, VisitWithWaitlistInfo visit, CancellationToken ct)
    {
        if (kind == ClassKind)
        {
            return _gw.CallAsync(auth => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = visit.ClassId!.Value,
                    ClientId = clientId,
                    VisitId = checked((int)bookingId),
                },
            }, cancellationToken: ct), ct);
        }

        return _gw.CallAsync(auth => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
            Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
        }, cancellationToken: ct), ct);
    }

    private async Task<bool> TrySettleGoneAsync(string clientId, string kind, long bookingId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var visits = await ReadScheduleWideAsync(clientId, cts.Token);
            return kind == ClassKind
                ? !visits.Any(v => v.Id == bookingId && v.ClassId > 0)
                : !visits.Any(v => v.AppointmentId == bookingId);
        }
        catch (StudioException)
        {
            return false;
        }
    }

    private async Task CompleteCancellationAsync(StudioCancellation row, string userName, string kind, long bookingId)
    {
        row.Status = StudioClaimStatus.Completed;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        await MarkBookingCancelledAsync(userName, kind, bookingId);
    }

    private async Task MarkBookingCancelledAsync(string userName, string kind, long bookingId)
    {
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId, CancellationToken.None);
        if (booking is not null)
        {
            booking.Status = StudioClaimStatus.Cancelled; // frees the same class/time to be booked again
            booking.UpdatedUtc = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainersResponse> ListTrainersAsync(string correlationId, CancellationToken ct)
        => BoundedAsync(ct, async token =>
        {
            var (staff, total, complete) = await ReadPagesAsync<Staff>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync(auth => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = auth,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: token), token);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            });

            var trainers = staff.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true).ToList();

            // Without the right permission the studio answers success but hides every contact field.
            if (trainers.Count > 0 && trainers.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
                && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone)))
            {
                _logger.LogError("The studio returned trainers without any contact details: the staff user may lack permission.");
                throw new StudioException(502, "The studio did not return trainer contact details.");
            }

            var dtos = trainers.Select(s => new StudioTrainerDto(
                s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio,
                s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.AppointmentInstructor, s.ClassTeacher)).ToList();
            return new StudioTrainersResponse(correlationId, dtos, complete, total);
        });
}
