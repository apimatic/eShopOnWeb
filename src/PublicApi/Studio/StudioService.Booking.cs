using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Booking and cancelling. Every write follows: claim (a primary-key insert in our own store) -> Mindbody call (never
/// resent by the SDK) -> record the result. A repeat of the same request (the app resends on silence) finds the claim and
/// returns the stored booking, or settles an unknown outcome by re-reading Mindbody, instead of booking twice.
/// </summary>
public sealed partial class StudioService
{
    // ------------------------------------------------------------------ claims

    /// <summary>
    /// Takes the claim for <paramref name="key"/>. Returns (row, true) when the caller owns a Pending claim and must run the
    /// Mindbody write, or (row, false) when the booking already exists.
    /// </summary>
    private async Task<(StudioBooking Row, bool Execute)> ClaimAsync(string key, Func<CancellationToken, Task<StudioBooking>> prepareNew,
        Func<StudioBooking, CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);

            if (row is null)
            {
                var fresh = await prepareNew(ct);
                if (await TryInsertAsync(fresh, ct))
                    return (fresh, true);
                continue; // the store refused the second claim: read the winner's row
            }

            switch (row.Status)
            {
                case StudioBooking.BOOKED:
                    return (row, false);

                case StudioBooking.CANCELLING:
                    throw new StudioException(409, "A cancellation of this booking is in progress.", TimeSpan.FromSeconds(3));

                case StudioBooking.CANCELLED:
                {
                    var fresh = await prepareNew(ct);
                    CopyBooking(fresh, row);
                    row.Status = StudioBooking.PENDING;
                    if (await TrySaveGuardedAsync(ct))
                        return (row, true);
                    continue;
                }

                case StudioBooking.PENDING when DateTime.UtcNow - row.UpdatedUtc < StaleClaimAge:
                    for (var i = 0; i < 10 && row.Status == StudioBooking.PENDING; i++)
                    {
                        await Task.Delay(500, ct);
                        await _db.Entry(row).ReloadAsync(ct);
                    }
                    if (row.Status == StudioBooking.BOOKED)
                        return (row, false);
                    if (row.Status == StudioBooking.PENDING && _db.Entry(row).State != EntityState.Detached)
                        throw new StudioException(409, "This booking is still being made. Please try again in a moment.", TimeSpan.FromSeconds(3));
                    _db.ChangeTracker.Clear();
                    continue;

                case StudioBooking.PENDING: // stale: its creator never finished. Mark it Unknown (guarded), then settle it.
                    row.Status = StudioBooking.UNKNOWN;
                    row.UpdatedUtc = DateTime.UtcNow;
                    if (!await TrySaveGuardedAsync(ct))
                        _logger.LogInformation("Stale studio claim {Key} was taken by another request", key);
                    continue;

                default: // UNKNOWN: ask Mindbody whether the booking exists
                {
                    var id = await reconcile(row, ct);
                    if (id is not null)
                    {
                        row.Status = StudioBooking.BOOKED;
                        row.MindbodyBookingId = id;
                        row.UpdatedUtc = DateTime.UtcNow;
                        if (await TrySaveGuardedAsync(ct))
                            return (row, false);
                        continue;
                    }
                    row.Status = StudioBooking.PENDING; // Mindbody has nothing: this request takes over the claim
                    row.UpdatedUtc = DateTime.UtcNow;
                    if (await TrySaveGuardedAsync(ct))
                        return (row, true);
                    continue;
                }
            }
        }

        throw new StudioException(409, "This booking is being handled by another request. Please try again in a moment.", TimeSpan.FromSeconds(3));
    }

    private static void CopyBooking(StudioBooking from, StudioBooking to)
    {
        to.Kind = from.Kind;
        to.MindbodyClientId = from.MindbodyClientId;
        to.ClassId = from.ClassId;
        to.SessionTypeId = from.SessionTypeId;
        to.LocationId = from.LocationId;
        to.StaffId = from.StaffId;
        to.PartnerReference = from.PartnerReference;
        to.StartTime = from.StartTime;
        to.EndTime = from.EndTime;
        to.MindbodyBookingId = null;
        to.UpdatedUtc = DateTime.UtcNow;
    }

    /// <summary>Runs the Mindbody write for a claim this request owns, and records the outcome.</summary>
    private async Task<StudioBooking> ExecuteBookingAsync(StudioBooking row, Func<StudioCall, CancellationToken, Task<long?>> write,
        Func<StudioBooking, CancellationToken, Task<long?>> reconcile, CancellationToken ct)
    {
        try
        {
            var id = await _gateway.WriteAsync(write, ct);
            if (id is null)
                throw new StudioUnknownOutcomeException("The studio's answer carried no booking id.");
            return await MarkBookedAsync(row, id.Value, ct);
        }
        catch (StudioRefusedException refused)
        {
            // Mindbody said no. If it already holds this very booking (the app's earlier try got through), that is a success.
            long? existing = null;
            try { existing = await reconcile(row, CancellationToken.None); } catch (StudioException) { /* cannot tell: treat as refused */ }
            if (existing is not null)
                return await MarkBookedAsync(row, existing.Value, ct);
            await ReleaseAsync(row);
            _logger.LogInformation("Studio refused booking {Key}: {Reason}", row.Key, refused.Message);
            throw;
        }
        catch (StudioUnknownOutcomeException)
        {
            // The connection failed or the answer was unreadable: the booking may exist. Settle it here, before answering.
            _gateway.GrantReconcileBudget();
            long? found = null;
            try { found = await reconcile(row, CancellationToken.None); } catch (StudioException) { /* still unknown */ }
            if (found is not null)
                return await MarkBookedAsync(row, found.Value, ct);

            row.Status = StudioBooking.UNKNOWN; // recorded as unknown, not failed: the next identical request settles it
            row.UpdatedUtc = DateTime.UtcNow;
            await TrySaveGuardedAsync(CancellationToken.None);
            _logger.LogError("Outcome of studio booking {Key} is unknown", row.Key);
            throw new StudioException(503, "The studio did not confirm the booking. Please try again.", TimeSpan.FromSeconds(3));
        }
        catch (StudioException)
        {
            await ReleaseAsync(row); // the call was never made (staff login / configuration problem)
            throw;
        }
    }

    private async Task<StudioBooking> MarkBookedAsync(StudioBooking row, long bookingId, CancellationToken ct)
    {
        row.Status = StudioBooking.BOOKED;
        row.MindbodyBookingId = bookingId;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return row;
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.Kind, b.MindbodyBookingId ?? 0, b.ClassId, b.SessionTypeId, b.LocationId, b.StaffId, b.StartTime, b.EndTime, b.Status);

    // ------------------------------------------------------------------ 3. book a class

    public async Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string userName, ClassBookingRequest req, CancellationToken ct)
    {
        if (req.ClassId <= 0)
            throw new StudioException(400, "'classId' is required.");
        var client = await EnsureClientAsync(userName, req, ct);
        return await BookClassForAsync(userName, client, req.ClassId, admin: false, ct);
    }

    private async Task<(StudioBookingDto, bool)> BookClassForAsync(string userName, StudioClient client, int classId, bool admin, CancellationToken ct)
    {
        var key = $"class:{userName}:{classId}";
        var zone = await GetZoneAsync(ct);

        var (row, execute) = await ClaimAsync(key, async token =>
        {
            var cls = await GetBookableClassAsync(classId, admin, client.MindbodyClientId, zone, token);
            var start = StudioTime.FromWire(cls.StartDateTime!.Value, zone);
            return new StudioBooking
            {
                Key = key, UserName = userName, Kind = StudioBooking.KIND_CLASS, MindbodyClientId = client.MindbodyClientId!,
                ClassId = classId, LocationId = cls.Location?.Id, PartnerReference = Reference(key),
                StartTime = start, EndTime = cls.EndDateTime is { } e ? StudioTime.FromWire(e, zone) : start,
                Status = StudioBooking.PENDING
            };
        }, ReconcileClassAsync, ct);

        if (!execute)
            return (ToDto(row), false);

        row = await ExecuteBookingAsync(row, async (c, token) =>
        {
            var r = await c.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new AddClientToClassRequest
                {
                    ClientId = row.MindbodyClientId, ClassId = classId, SendEmail = false, BookAsDropIn = true
                }
            }, c.Options, token);
            if (r.Visit?.WaitlistEntryId is not null)
                throw new StudioUnknownOutcomeException("The client was waitlisted instead of booked.");
            return r.Visit?.Id;
        }, ReconcileClassAsync, ct);
        return (ToDto(row), true);
    }

    private async Task<Class> GetBookableClassAsync(int classId, bool admin, string? clientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.Today(zone);
        // A class id lookup without dates only covers today, so look 90 days ahead.
        var classes = await GetClassesAsync(today, today.AddDays(90), new[] { classId }, schedulingWindow: !admin, clientId, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
            throw new StudioException(404, $"Class {classId} was not found in the studio timetable.");
        if (WhyNotBookable(cls, zone, admin, clientKnown: clientId is not null) is { } why)
            throw new StudioException(409, why);
        return cls;
    }

    private async Task<long?> ReconcileClassAsync(StudioBooking row, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(row.StartTime.DateTime);
        var visits = await _gateway.ReadAsync((c, token) => c.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = row.MindbodyClientId,
            RequestStartDate = DateFilter(day), RequestEndDate = DateFilter(day.AddDays(1)),
            RequestLimit = 100
        }, c.Options, token), ct);
        return visits.Visits?.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true)?.Id;
    }

    // ------------------------------------------------------------------ 3. book a one-to-one session

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string userName, AppointmentBookingRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId <= 0)
            throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.StartTime is not { } requested)
            throw new StudioException(400, "'startTime' is required (ISO-8601 with UTC offset), one of the times from the slots endpoint.");

        var zone = await GetZoneAsync(ct);
        var wallStart = StudioTime.ToWall(requested, zone);
        var client = await EnsureClientAsync(userName, req, ct);
        var key = $"appt:{userName}:{req.SessionTypeId}:{wallStart:yyyyMMddTHHmm}";

        var (row, execute) = await ClaimAsync(key, async token =>
        {
            var st = await RequireAppointmentSessionTypeAsync(req.SessionTypeId, token);
            var length = SessionLength(st);
            var start = StudioTime.FromWall(wallStart, zone);
            if (start <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "That session time has already passed.");

            // The time must be one the slot list offers for this session type ...
            var times = await GetSlotTimesAsync(req.SessionTypeId, token);
            if (!times.Contains(wallStart.TimeOfDay))
                throw new StudioException(409, "That is not a time a session of this type can start.");

            // ... and a trainer must actually be free then.
            var available = await FindAvailabilityAsync(req.SessionTypeId, wallStart, req.StaffId, token)
                            ?? throw new StudioException(409, "No trainer is free at that time. Choose another time.");

            return new StudioBooking
            {
                Key = key, UserName = userName, Kind = StudioBooking.KIND_APPOINTMENT, MindbodyClientId = client.MindbodyClientId!,
                SessionTypeId = req.SessionTypeId, LocationId = available.Location?.Id, StaffId = available.Staff?.Id,
                PartnerReference = Reference(key), StartTime = start, EndTime = StudioTime.FromWall(wallStart.AddMinutes(length), zone),
                Status = StudioBooking.PENDING
            };
        }, ReconcileAppointmentAsync, ct);

        if (!execute)
            return (ToDto(row), false);

        row = await ExecuteBookingAsync(row, async (c, token) =>
        {
            var r = await c.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new AddAppointmentRequest
                {
                    ClientId = row.MindbodyClientId,
                    LocationId = row.LocationId ?? client.HomeLocationId,
                    SessionTypeId = row.SessionTypeId,
                    StaffId = row.StaffId,
                    StartDateTime = StudioTime.ForWallClock(row.StartTime.DateTime),
                    EndDateTime = StudioTime.ForWallClock(row.EndTime.DateTime),
                    PartnerExternalId = row.PartnerReference,
                    SendEmail = false
                }
            }, c.Options, token);
            return r.Appointment?.Id;
        }, ReconcileAppointmentAsync, ct);
        return (ToDto(row), true);
    }

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, DateTime wallStart, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wallStart);
        var items = await WalkAsync(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((c, token) => c.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStaffIds = staffId is { } s ? new[] { s } : null,
                RequestStartDate = DateFilter(day),
                RequestEndDate = DateFilter(day),
                RequestLimit = limit, RequestOffset = offset
            }, c.Options, token), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, maxPages: 5);

        // Availability times are the studio's wall clock; the last bookable start is BookableEndDateTime.
        return items
            .Where(a => a.StartDateTime is not null && a.BookableEndDateTime is not null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wallStart && wallStart <= a.BookableEndDateTime!.Value.DateTime)
            .Where(a => staffId is null || a.Staff?.Id == staffId)
            .OrderBy(a => a.Staff?.Id)
            .FirstOrDefault();
    }

    private async Task<long?> ReconcileAppointmentAsync(StudioBooking row, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(row.StartTime.DateTime);
        var r = await _gateway.ReadAsync((c, token) => c.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = row.MindbodyClientId,
            RequestStartDate = DateFilter(day), RequestEndDate = DateFilter(day), RequestLimit = 100
        }, c.Options, token), ct);

        return r.Appointments?
            .Where(a => !IsCancelled(a.Status))
            // GetStaffAppointments does not echo PartnerExternalId (verified), so match on what we sent: type and start time.
            .FirstOrDefault(a => a.PartnerExternalId == row.PartnerReference ||
                                 (a.SessionTypeId == row.SessionTypeId && a.StartDateTime?.DateTime == row.StartTime.DateTime))?.Id;
    }

    private static bool IsCancelled(MindbodyPublicApi.Models.Enums.Status? s) =>
        s?.Value is "Cancelled" or "LateCancelled";

    private static string Reference(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();

    // ------------------------------------------------------------------ 6. book for a shopper (front desk)

    public async Task<(StudioBookingDto Booking, bool Created)> AdminBookClassAsync(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper))
            throw new StudioException(400, "'shopper' is required.");
        if (req.ClassId <= 0)
            throw new StudioException(400, "'classId' is required.");

        var shopper = req.Shopper.Trim();
        var client = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == shopper, ct);
        if (client is not { Status: StudioClient.ACTIVE })
        {
            // Not an eShop shopper we know: accept a Mindbody client id of an existing studio client instead.
            var found = await _gateway.ReadAsync((c, token) => c.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, RequestClientIDs = new[] { shopper }
            }, c.Options, token), ct);
            var mb = found.Clients?.FirstOrDefault(c => c.Id == shopper);
            if (mb is null)
                throw new StudioException(404, $"'{shopper}' is not a studio client. The shopper must have booked once (or be a studio client id).");
            client = new StudioClient { UserName = shopper, Status = StudioClient.ACTIVE, MindbodyClientId = mb.Id };
        }

        return await BookClassForAsync(shopper, client, req.ClassId, admin: true, ct);
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task CancelClassAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBooking.KIND_CLASS, bookingId, async (row, c, token) =>
        {
            await c.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.ClassId!.Value,
                    ClientId = row.MindbodyClientId,
                    VisitId = row.MindbodyBookingId is <= int.MaxValue and { } v ? (int)v : null,
                    LateCancel = false,
                    SendEmail = false
                }
            }, c.Options, token);
        }, async (row, token) => await ReconcileClassAsync(row, token) is null, ct);

    public Task CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBooking.KIND_APPOINTMENT, bookingId, async (row, c, token) =>
        {
            await c.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new UpdateAppointmentRequest { AppointmentId = row.MindbodyBookingId!.Value, Execute = "cancel", SendEmail = false }
            }, c.Options, token);
        }, async (row, token) =>
        {
            var day = DateOnly.FromDateTime(row.StartTime.DateTime);
            var r = await _gateway.ReadAsync((c, t) => c.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = row.MindbodyClientId,
                RequestAppointmentIds = row.MindbodyBookingId is <= int.MaxValue and { } apptId ? new[] { (int)apptId } : null,
                RequestStartDate = DateFilter(day), RequestEndDate = DateFilter(day)
            }, c.Options, t), token);
            var appt = r.Appointments?.FirstOrDefault(a => a.Id == row.MindbodyBookingId);
            return appt is null || IsCancelled(appt.Status);
        }, ct);

    private async Task CancelAsync(string userName, string kind, long bookingId,
        Func<StudioBooking, StudioCall, CancellationToken, Task> write, Func<StudioBooking, CancellationToken, Task<bool>> isGone,
        CancellationToken ct)
    {
        await GetZoneAsync(ct);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId, ct);
            if (row is null)
                throw new StudioException(404, "Booking not found.");

            if (row.Status == StudioBooking.CANCELLED)
                return; // a repeated cancel is a success

            if (row.Status == StudioBooking.PENDING)
                throw new StudioException(409, "The booking is still being made.", TimeSpan.FromSeconds(3));

            if (row.Status == StudioBooking.CANCELLING && DateTime.UtcNow - row.UpdatedUtc < StaleClaimAge)
            {
                for (var i = 0; i < 10 && row.Status == StudioBooking.CANCELLING; i++)
                {
                    await Task.Delay(500, ct);
                    await _db.Entry(row).ReloadAsync(ct);
                }
                if (row.Status == StudioBooking.CANCELLED)
                    return;
                throw new StudioException(409, "The cancellation is in progress. Please try again in a moment.", TimeSpan.FromSeconds(3));
            }

            if (row.StartTime <= DateTimeOffset.UtcNow)
                throw new StudioException(409, "The booking has already started and can no longer be cancelled.");

            if (row.Status != StudioBooking.CANCELLING)
            {
                row.Status = StudioBooking.CANCELLING;
                row.UpdatedUtc = DateTime.UtcNow;
                if (!await TrySaveGuardedAsync(ct))
                    continue; // another cancel or a replay moved the row first: re-read it
            }

            await ExecuteCancelAsync(row, write, isGone, ct);
            return;
        }

        throw new StudioException(409, "The booking is being changed by another request. Please try again.", TimeSpan.FromSeconds(3));
    }

    private async Task ExecuteCancelAsync(StudioBooking row, Func<StudioBooking, StudioCall, CancellationToken, Task> write,
        Func<StudioBooking, CancellationToken, Task<bool>> isGone, CancellationToken ct)
    {
        async Task Done()
        {
            row.Status = StudioBooking.CANCELLED;
            row.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        async Task Revert()
        {
            row.Status = StudioBooking.BOOKED;
            row.UpdatedUtc = DateTime.UtcNow;
            try { await TrySaveGuardedAsync(CancellationToken.None); } catch (DbUpdateException) { /* settled later as a stale claim */ }
        }

        try
        {
            await _gateway.WriteAsync(async (c, token) => { await write(row, c, token); return true; }, ct);
            await Done();
        }
        catch (StudioRefusedException)
        {
            // Mindbody refused; if the booking is already gone there, the cancel has in effect happened.
            var gone = false;
            try { gone = await isGone(row, CancellationToken.None); } catch (StudioException) { /* cannot tell */ }
            if (gone) { await Done(); return; }
            await Revert();
            throw;
        }
        catch (StudioUnknownOutcomeException)
        {
            _gateway.GrantReconcileBudget();
            var gone = false;
            try { gone = await isGone(row, CancellationToken.None); } catch (StudioException) { /* still unknown */ }
            if (gone) { await Done(); return; }
            await Revert();
            throw new StudioException(503, "The studio did not confirm the cancellation. Please try again.", TimeSpan.FromSeconds(3));
        }
        catch (StudioException)
        {
            await Revert();
            throw;
        }
    }
}
