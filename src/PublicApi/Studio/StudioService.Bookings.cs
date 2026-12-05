using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed partial class StudioService
{
    // ---------------------------------------------------------------- claims

    /// <summary>
    /// Takes the claim for one booking: inserted before Mindbody is called, so a second concurrent request
    /// for the same booking is refused by the primary key. Returns the claim to proceed with, or the id of
    /// the booking that already exists (the app resends requests; the repeat gets the same answer).
    /// </summary>
    private async Task<(StudioBookingClaim? Claim, long? ExistingBookingId)> AcquireClaimAsync(
        string key, string username, string clientId, string kind, Func<Task<long?>> findCurrent, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var now = DateTime.UtcNow;
            var claim = new StudioBookingClaim
            {
                Key = key, Username = username, ClientId = clientId, Kind = kind,
                Status = StudioClaimStatus.InProgress, CreatedUtc = now, UpdatedUtc = now,
            };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, null);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing is null) continue;

            var settle = existing.Status switch
            {
                StudioClaimStatus.Booked or StudioClaimStatus.Unknown => true,
                StudioClaimStatus.InProgress => DateTime.UtcNow - existing.UpdatedUtc > StaleAfter,
                _ => false,
            };

            if (existing.Status == StudioClaimStatus.InProgress && !settle)
            {
                if (DateTime.UtcNow > deadline)
                    throw new StudioException(409, "This booking is already being made. Try again in a moment.");
                await Task.Delay(500, ct);
                continue;
            }

            if (settle)
            {
                // Is the booking really there at the studio? (it may have been cancelled elsewhere, or be unsettled)
                var current = await findCurrent();
                if (current is not null)
                {
                    await SetClaimAsync(key, StudioClaimStatus.Booked, current, ct);
                    return (null, current);
                }
            }

            // Released (cancelled / refused), or no longer booked: take the claim over; only one caller wins.
            var tracked = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (tracked is null) continue;
            tracked.Status = StudioClaimStatus.InProgress;
            tracked.ProviderBookingId = null;
            tracked.UpdatedUtc = DateTime.UtcNow;
            tracked.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
                return (tracked, null);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(tracked).State = EntityState.Detached;
                // someone else took it over; look again
            }
        }
    }

    /// <summary>
    /// The store refused a second claim for the same key (a database raises DbUpdateException; the in-memory
    /// provider used by tests raises the key clash directly).
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) =>
        ex is DbUpdateException
        || (ex is InvalidOperationException or ArgumentException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private async Task SetClaimAsync(string key, StudioClaimStatus status, long? bookingId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (claim is null) return;
            claim.Status = status;
            if (bookingId is not null) claim.ProviderBookingId = bookingId;
            claim.UpdatedUtc = DateTime.UtcNow;
            claim.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }
        }
    }

    // ---------------------------------------------------------------- visits / appointments (reads used to settle and to verify)

    private async Task<(Visit? Visit, bool Truncated)> FindVisitAsync(string clientId, Func<Visit, bool> match, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var (items, truncated, _, _) = await ReadPages<Visit>(async off =>
        {
            var r = await _gw.Read("GetClientVisits", (c, token) => c.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.StartOfDay(from, zone),
                RequestEndDate = SiteClock.StartOfDay(to, zone),
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Visit>)(r.Visits ?? new List<Visit>());
            return new Page<Visit>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, 0, match);
        return (items.FirstOrDefault(match), truncated);
    }

    private async Task<(Appointment? Appointment, bool Truncated)> FindAppointmentAsync(
        string? clientId, IReadOnlyList<int>? ids, Func<Appointment, bool> match, DateOnly from, DateOnly to, IReadOnlyList<long>? staffIds, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var (items, truncated, _, _) = await ReadPages<Appointment>(async off =>
        {
            var r = await _gw.Read("GetStaffAppointments", (c, token) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStaffIds = staffIds,
                RequestStartDate = SiteClock.StartOfDay(from, zone),
                RequestEndDate = SiteClock.StartOfDay(to, zone),
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Appointment>)(r.Appointments ?? new List<Appointment>());
            return new Page<Appointment>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, 0, match);
        return (items.FirstOrDefault(match), truncated);
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is not null && a.Status.Value.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- book a class

    /// <summary>A shopper books a place in a class (or the front desk does, for a shopper).</summary>
    public async Task<StudioClassBookingDto> BookClassAsync(string username, int? classId, StudioClientDetails? details, bool byStaff, CancellationToken requestAborted)
    {
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);

        var clientId = byStaff
            ? await ResolveShopperClientAsync(username, ct)
            : await EnsureClientAsync(username, details, ct);

        var today = await _clock.TodayAsync(ct);
        var key = Id("class:", clientId, classId);
        var winFrom = today.AddDays(-7);
        var winTo = today.AddDays(365);

        Task<long?> FindCurrentAt(CancellationToken token) => FindClassVisitId(clientId, classId.Value, winFrom, winTo, token);

        // The class must be one this application offers (shoppers) / one in the timetable (front desk).
        async Task<Class> LoadOffered()
        {
            var from = byStaff ? winFrom : today;
            var (classes, _, _) = await ReadClasses(from, today.AddDays(byStaff ? 365 : 90), new[] { classId.Value }, byStaff ? null : clientId, !byStaff, 0, ct);
            var found = classes.FirstOrDefault(c => c.Id == classId);
            if (found is null) throw new StudioException(404, byStaff ? "That class is not in the timetable." : "That class is not open for booking.");
            if (!byStaff && !Offered(found, zone, DateTimeOffset.UtcNow, true))
                throw new StudioException(SpotsLeft(found) is 0 ? 409 : 404, SpotsLeft(found) is 0 ? "That class is full." : "That class is not open for booking.");
            if (byStaff)
            {
                if (found.IsCanceled == true) throw new StudioException(404, "That class is cancelled.");
                if (found.MaxCapacity is int max && found.TotalBooked is int booked && booked >= max) throw new StudioException(409, "That class is full.");
            }
            return found;
        }

        // A repeat of a booking that already exists (the app resends) is answered with that booking,
        // before asking whether the class is still open: it is no longer open to this shopper, they are in it.
        StudioBookingClaim? claim;
        long? existingId;
        Class cls;
        var prior = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (prior is not null && prior.Status != StudioClaimStatus.Released)
        {
            (claim, existingId) = await AcquireClaimAsync(key, username, clientId, "class", () => FindCurrentAt(ct), ct);
            if (existingId is not null)
            {
                var known = await TryDescribeClass(classId.Value, winFrom, winTo, zone, ct);
                return new StudioClassBookingDto(existingId.Value, classId.Value, known.Start, known.End);
            }
            try { cls = await LoadOffered(); }
            catch (StudioException)
            {
                await SetClaimAsync(key, StudioClaimStatus.Released, null, CancellationToken.None);
                throw;
            }
        }
        else
        {
            cls = await LoadOffered();
            (claim, existingId) = await AcquireClaimAsync(key, username, clientId, "class", () => FindCurrentAt(ct), ct);
            if (existingId is not null)
                return new StudioClassBookingDto(existingId.Value, classId.Value, Local(cls.StartDateTime, zone), Local(cls.EndDateTime, zone));
        }

        var start = Local(cls.StartDateTime, zone);
        var end = Local(cls.EndDateTime, zone);

        try
        {
            var response = await _gw.Write("AddClientToClass", (c, token) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId.Value,
                    RequirePayment = false,
                    Waitlist = false,
                },
            }, MindbodyGateway.NoRetry, ct), ct);

            var visit = response.Visit;
            if (visit?.Id is null) throw new StudioException(502, "The studio did not confirm the booking.") { OutcomeUnknown = true };
            if (visit.WaitlistEntryId is not null)
            {
                await SetClaimAsync(key, StudioClaimStatus.Released, null, CancellationToken.None);
                throw new StudioException(409, "That class is full; you were not booked.");
            }
            await SetClaimAsync(key, StudioClaimStatus.Booked, visit.Id, CancellationToken.None);
            return new StudioClassBookingDto(visit.Id.Value, classId.Value, start, end);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // It may have landed. Settle it here, before answering, by reading the client's visits.
            long? found = null;
            try { found = await FindCurrentUnbudgeted(); } catch (StudioException) { }
            if (found is not null)
            {
                await SetClaimAsync(key, StudioClaimStatus.Booked, found, CancellationToken.None);
                return new StudioClassBookingDto(found.Value, classId.Value, start, end);
            }
            await SetClaimAsync(key, StudioClaimStatus.Unknown, null, CancellationToken.None);
            throw;
        }
        catch (StudioException ex) when (ex.StatusCode != 409 || ex.ProviderRefused)
        {
            await SetClaimAsync(key, StudioClaimStatus.Released, null, CancellationToken.None);
            throw;
        }

        // The budget may be spent; the settling read gets its own short window.
        async Task<long?> FindCurrentUnbudgeted()
        {
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await FindCurrentAt(settle.Token);
        }
    }

    private async Task<long?> FindClassVisitId(string clientId, int classId, DateOnly from, DateOnly to, CancellationToken ct) =>
        (await FindVisitAsync(clientId, v => v.ClassId == classId && v.ClientId == clientId, from, to, ct)).Visit?.Id;

    /// <summary>The class times for an existing booking; null times when the studio no longer lists the class.</summary>
    private async Task<(DateTimeOffset? Start, DateTimeOffset? End)> TryDescribeClass(int classId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var (classes, _, _) = await ReadClasses(from, to, new[] { classId }, null, false, 0, ct);
            var c = classes.FirstOrDefault(x => x.Id == classId);
            return c is null ? (null, null) : (Local(c.StartDateTime, zone), Local(c.EndDateTime, zone));
        }
        catch (StudioException)
        {
            return (null, null);
        }
    }

    // ---------------------------------------------------------------- book an appointment

    public async Task<StudioAppointmentBookingDto> BookAppointmentAsync(string username, StudioAppointmentBookingRequest req, CancellationToken requestAborted)
    {
        if (req.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.LocationId is null) throw new StudioException(400, "'locationId' is required.");
        if (req.StartTime is null) throw new StudioException(400, "'startTime' is required.");

        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);

        var type = await RequireAppointmentSessionType(req.SessionTypeId.Value, ct);
        var clientId = await EnsureClientAsync(username, req, ct);

        // The slot must be one the studio offers: a bookable item for that trainer/location/session type at that time.
        var wanted = SiteClock.WallClockDigits(req.StartTime.Value);
        var day = DateOnly.FromDateTime(wanted);
        var (items, truncated, _, _) = await ReadPages<Availability>(async off =>
        {
            var r = await _gw.Read("GetBookableItems", (c, token) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { req.SessionTypeId.Value },
                RequestLocationIds = new[] { req.LocationId.Value },
                RequestStaffIds = req.TrainerId is null ? null : new[] { req.TrainerId.Value },
                RequestStartDate = SiteClock.StartOfDay(day, zone),
                RequestEndDate = SiteClock.StartOfDay(day, zone),
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Availability>)(r.Availabilities ?? new List<Availability>());
            return new Page<Availability>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, 0, a => Offers(a, wanted));
        var candidates = items.Where(a => Offers(a, wanted)).Select(a => a.Staff!.Id!.Value).Distinct().ToList();
        if (candidates.Count == 0)
        {
            if (truncated) throw new StudioException(503, "The studio's availability could not be fully read. Try again.");
            throw new StudioException(409, "That time is not available.");
        }

        var startLocal = SiteClock.FromWallClock(wanted, zone) ?? throw new StudioException(400, "That time does not exist on the studio's clock.");
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        DateTimeOffset? endLocal = length is > 0 ? TimeZoneInfo.ConvertTime(startLocal.AddMinutes(length.Value), zone) : null;

        // A repeat of a booking that exists (the app resends) is answered with that booking, whichever trainer has it.
        var already = (await FindAppointmentAsync(clientId, null,
            a => !IsCancelled(a) && a.SessionTypeId == req.SessionTypeId && a.StartDateTime is not null
                 && SiteClock.WallClockDigits(a.StartDateTime.Value) == wanted,
            day, day, null, ct)).Appointment;
        if (already?.Id is not null)
            return new StudioAppointmentBookingDto(already.Id.Value, req.SessionTypeId.Value, already.StaffId ?? candidates[0], req.LocationId.Value, startLocal, endLocal);

        // The studio may refuse a trainer who is free but not set up for this service: then the next free trainer is tried.
        StudioException? last = null;
        foreach (var candidate in candidates.Take(4))
        {
            try
            {
                return await BookWithTrainer(candidate);
            }
            catch (StudioException ex) when (ex.ProviderRefused && req.TrainerId is null)
            {
                last = ex;
            }
        }
        throw last!;

        async Task<StudioAppointmentBookingDto> BookWithTrainer(long trainerId)
        {
            var key = Id("appt:", clientId, req.SessionTypeId, trainerId, wanted.Ticks);

            async Task<long?> FindCurrent(CancellationToken token) =>
                (await FindAppointmentAsync(clientId, null,
                    a => !IsCancelled(a) && (a.PartnerExternalId == key
                        || (a.StaffId == trainerId && a.SessionTypeId == req.SessionTypeId && a.StartDateTime is not null && SiteClock.WallClockDigits(a.StartDateTime.Value) == wanted)),
                    day, day, new[] { trainerId }, token)).Appointment?.Id;

            var (claim, existingId) = await AcquireClaimAsync(key, username, clientId, "appointment", () => FindCurrent(ct), ct);
            if (existingId is not null)
                return new StudioAppointmentBookingDto(existingId.Value, req.SessionTypeId.Value, trainerId, req.LocationId.Value, startLocal, endLocal);

            try
            {
                var response = await _gw.Write("AddAppointment", (c, token) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = req.LocationId.Value,
                        SessionTypeId = req.SessionTypeId.Value,
                        StaffId = trainerId,
                        // The studio reads the wall-clock digits; the SDK writes them as given with a Z.
                        StartDateTime = new DateTimeOffset(wanted, TimeSpan.Zero),
                        ApplyPayment = false,
                        PartnerExternalId = key,
                    },
                }, MindbodyGateway.NoRetry, ct), ct);

                var id = response.Appointment?.Id;
                if (id is null) throw new StudioException(502, "The studio did not confirm the booking.") { OutcomeUnknown = true };
                await SetClaimAsync(key, StudioClaimStatus.Booked, id, CancellationToken.None);
                return new StudioAppointmentBookingDto(id.Value, req.SessionTypeId.Value, trainerId, req.LocationId.Value, startLocal, endLocal);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                long? found = null;
                try
                {
                    using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    found = await FindCurrent(settle.Token);
                }
                catch (StudioException) { }
                if (found is not null)
                {
                    await SetClaimAsync(key, StudioClaimStatus.Booked, found, CancellationToken.None);
                    return new StudioAppointmentBookingDto(found.Value, req.SessionTypeId.Value, trainerId, req.LocationId.Value, startLocal, endLocal);
                }
                await SetClaimAsync(key, StudioClaimStatus.Unknown, null, CancellationToken.None);
                throw;
            }
            catch (StudioException)
            {
                await SetClaimAsync(key, StudioClaimStatus.Released, null, CancellationToken.None);
                throw;
            }
        }
    }

    /// <summary>An availability that can start a session at exactly <paramref name="wanted"/>.</summary>
    private static bool Offers(Availability a, DateTime wanted)
    {
        if (a.StartDateTime is null || a.Staff?.Id is null) return false;
        var start = SiteClock.WallClockDigits(a.StartDateTime.Value);
        var lastStart = a.BookableEndDateTime is null ? (DateTime?)null : SiteClock.WallClockDigits(a.BookableEndDateTime.Value);
        if (wanted < start || (lastStart is not null && wanted > lastStart)) return false;
        // On the studio's start-time grid (increments from the availability's own start).
        return true;
    }

    // ---------------------------------------------------------------- cancel

    private async Task<string> RequireClientForCancel(string username, CancellationToken ct) =>
        await FindClientIdAsync(username, ct) ?? throw new StudioException(404, "Booking not found.");

    /// <summary>Cancels the shopper's own class booking. A repeat of a cancel that already landed also succeeds.</summary>
    public async Task<StudioCancelDto> CancelClassBookingAsync(string username, long bookingId, CancellationToken requestAborted)
    {
        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;

        if (await AlreadyCancelled(username, bookingId, "class", ct)) return new StudioCancelDto(bookingId, "cancelled");

        var clientId = await RequireClientForCancel(username, ct);
        var today = await _clock.TodayAsync(ct);
        var (visit, truncated) = await FindVisitAsync(clientId, v => v.Id == bookingId && v.ClientId == clientId, today.AddDays(-1), today.AddDays(90), ct);
        if (visit is null)
        {
            if (truncated) throw new StudioException(503, "Your bookings could not be fully read. Try again.");
            throw new StudioException(404, "Booking not found.");
        }
        if (visit.ClassId is null) throw new StudioException(404, "Booking not found.");

        try
        {
            await _gw.Write("RemoveClientFromClass", (c, token) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest { ClassId = visit.ClassId.Value, ClientId = clientId, VisitId = (int)bookingId },
            }, MindbodyGateway.NoRetry, ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // It may have landed: if the visit is gone, it did.
            bool gone;
            try
            {
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var (again, again_truncated) = await FindVisitAsync(clientId, v => v.Id == bookingId, today.AddDays(-1), today.AddDays(90), settle.Token);
                gone = again is null && !again_truncated;
            }
            catch (StudioException) { throw ex; }
            if (!gone) throw;
        }

        await ReleaseByBookingId(username, bookingId, "class");
        return new StudioCancelDto(bookingId, "cancelled");
    }

    public async Task<StudioCancelDto> CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken requestAborted)
    {
        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;

        if (await AlreadyCancelled(username, bookingId, "appointment", ct)) return new StudioCancelDto(bookingId, "cancelled");

        var clientId = await RequireClientForCancel(username, ct);
        if (bookingId is < int.MinValue or > int.MaxValue) throw new StudioException(404, "Booking not found.");
        var today = await _clock.TodayAsync(ct);
        var ids = new[] { (int)bookingId };
        var (appt, truncated) = await FindAppointmentAsync(null, ids, a => a.Id == bookingId, today.AddDays(-1), today.AddDays(365), null, ct);
        if (appt is null || appt.ClientId != clientId)
        {
            if (appt is null && truncated) throw new StudioException(503, "Your bookings could not be fully read. Try again.");
            throw new StudioException(404, "Booking not found.");
        }
        if (IsCancelled(appt))
        {
            await ReleaseByBookingId(username, bookingId, "appointment");
            return new StudioCancelDto(bookingId, "cancelled");
        }

        try
        {
            await _gw.Write("UpdateAppointment", (c, token) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, MindbodyGateway.NoRetry, ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            bool cancelled;
            try
            {
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var (again, _) = await FindAppointmentAsync(null, ids, a => a.Id == bookingId, today.AddDays(-1), today.AddDays(365), null, settle.Token);
                // The studio stops listing an appointment once it is cancelled.
                cancelled = again is null || IsCancelled(again);
            }
            catch (StudioException) { throw ex; }
            if (!cancelled) throw;
        }

        await ReleaseByBookingId(username, bookingId, "appointment");
        return new StudioCancelDto(bookingId, "cancelled");
    }

    /// <summary>The owner's repeat of a cancel that already went through (the claim says released).</summary>
    private async Task<bool> AlreadyCancelled(string username, long bookingId, string kind, CancellationToken ct) =>
        await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c =>
            c.ProviderBookingId == bookingId && c.Username == username && c.Kind == kind && c.Status == StudioClaimStatus.Released, ct);

    private async Task ReleaseByBookingId(string username, long bookingId, string kind)
    {
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c =>
            c.ProviderBookingId == bookingId && c.Username == username && c.Kind == kind, CancellationToken.None);
        if (claim is null) return;
        await SetClaimAsync(claim.Key, StudioClaimStatus.Released, null, CancellationToken.None);
    }
}
