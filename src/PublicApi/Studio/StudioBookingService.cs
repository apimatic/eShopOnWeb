using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioBookingDto(long BookingId, string Kind, int? ClassId, int? SessionTypeId, long? StaffId, int? LocationId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);
public record StudioCancelDto(long BookingId, string Kind, string Status);

/// <summary>What a booking attempt is: its claim key, its checks, the write, and how to find the booking again if the write's outcome is unknown.</summary>
internal sealed record BookingSpec(
    string Owner, string Kind, string Target, string ClientId,
    int? ClassId, int? SessionTypeId, long? RequestedStaffId, long? StaffId, int? LocationId,
    Func<Task> Validate,
    Func<CancellationToken, Task<BookedItem>> Send,
    Func<CancellationToken, Task<BookedItem?>> Reread);

internal sealed record BookedItem(long BookingId, DateTimeOffset? Start, DateTimeOffset? End, long? StaffId = null, int? LocationId = null);

/// <summary>
/// Booking and cancelling. Every write follows one order: claim (a row whose primary key a second request is refused)
/// → Mindbody call → record the result on the claim. The second request waits for the first and answers with its result.
/// </summary>
public sealed class StudioBookingService
{
    internal const string ClassKind = "class";
    internal const string AppointmentKind = "appointment";
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnknownLease = TimeSpan.FromSeconds(30);

    private readonly MindbodyGateway _gateway;
    private readonly StudioReadService _read;
    private readonly StudioClientService _clients;
    private readonly SiteClock _clock;
    private readonly StudioStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(MindbodyGateway gateway, StudioReadService read, StudioClientService clients, SiteClock clock,
        StudioStore store, TimeProvider time, ILogger<StudioBookingService> logger)
    {
        _gateway = gateway;
        _read = read;
        _clients = clients;
        _clock = clock;
        _store = store;
        _time = time;
        _logger = logger;
    }

    private Task<T> Db<T>(Func<CatalogContext, Task<T>> work) => _store.Db(work);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    /// <summary>A date for a query: the studio reads the instant in its own zone, so noon UTC lands on the intended calendar day for any zone.</summary>
    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    // ================================================================ class booking

    /// <summary>Books a place in a class for a shopper. <paramref name="forShopper"/> picks the shopper's predicate; the operator's is looser.</summary>
    public async Task<StudioBookingDto> BookClassAsync(string owner, string email, StudioClientDetails? details, int classId, bool forShopper, CancellationToken ct)
    {
        var clientId = await _clients.GetStoredClientIdAsync(owner);
        if (clientId is null)
        {
            if (!forShopper) throw new StudioException(404, "That shopper has no studio profile yet; they create one with their first booking.");
            // a repeated request must get the first one's answer even though the class has since filled
            var done = await FindBookedAsync(owner, ClassKind, classId.ToString());
            if (done is not null) return ToDto(done);
            await _read.FindClassAsync(classId, forShopper, ct); // the class must be offered before a profile is created for it
            clientId = await _clients.EnsureClientAsync(owner, email, details, ct);
        }

        var spec = new BookingSpec(owner, ClassKind, classId.ToString(), clientId, classId, null, null, null, null,
            Validate: async () => await _read.FindClassAsync(classId, forShopper, ct),
            Send: async token =>
            {
                var r = await _gateway.Write("AddClientToClass", c => c.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true, SendEmail = false },
                }, c.Options, c.Ct), token);
                var v = r.Visit ?? throw new StudioException(502, "The studio booked the class but did not return the booking.");
                return new BookedItem(v.Id ?? throw new StudioException(502, "The studio booked the class but did not return its id."), v.StartDateTime, v.EndDateTime);
            },
            Reread: async token =>
            {
                // the client's own schedule is the studio's record of who is booked into what
                var (from, to) = _read.TimetableWindow();
                var read = await StudioReadService.Walk<VisitWithWaitlistInfo>(async offset =>
                {
                    var r = await _gateway.Read(c => c.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                    {
                        SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = clientId,
                        RequestStartDate = DayStart(from), RequestEndDate = DayStart(to),
                        RequestLimit = StudioReadService.PageSize, RequestOffset = offset,
                    }, c.Options, c.Ct), token);
                    return (r.Visits, r.PaginationResponse?.TotalResults);
                }, token);
                var visit = read.Items.FirstOrDefault(v => v.ClassId == classId && v.Id.HasValue && v.LateCancelled != true);
                return visit is null ? null : new BookedItem(visit.Id!.Value, visit.StartDateTime, null);
            });

        var row = await BookAsync(spec, ct);
        return ToDto(row);
    }

    // ================================================================ appointment booking

    public async Task<StudioBookingDto> BookAppointmentAsync(string owner, string email, StudioClientDetails? details,
        int sessionTypeId, DateTimeOffset startTime, long? staffId, CancellationToken ct)
    {
        var target = $"{sessionTypeId}:{startTime.UtcTicks}";
        var done = await FindBookedAsync(owner, AppointmentKind, target);
        if (done is not null) return ToDto(CheckSameAsk(done, staffId));

        var type = await _read.EnsureOfferedSessionType(sessionTypeId, ct);
        if (type.ResourceRequired == true)
            throw new StudioException(409, "That session type needs a resource, which cannot be booked through the app.");
        var length = type.DefaultTimeLength ?? throw new StudioException(409, "That session type has no set length.");
        await EnsureSlotBookableAsync(sessionTypeId, startTime, staffId, ct);

        var clientId = await _clients.GetStoredClientIdAsync(owner) ?? await _clients.EnsureClientAsync(owner, email, details, ct);

        var day = DateOnly.FromDateTime(startTime.DateTime);
        var offset = await _clock.OffsetAsync(day, ct);
        var start = startTime.ToOffset(offset);
        var end = start.AddMinutes(length);
        Availability? availability = null;

        var spec = new BookingSpec(owner, AppointmentKind, target, clientId, null, sessionTypeId, staffId, null, null,
            Validate: async () => { availability = await _read.FindAvailabilityAsync(sessionTypeId, startTime, staffId, ct); await EnsureOnGrid(sessionTypeId, start, ct); },
            Send: async token =>
            {
                var a = availability ?? await _read.FindAvailabilityAsync(sessionTypeId, startTime, staffId, ct);
                var r = await _gateway.Write("AddAppointment", c => c.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = a.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = a.Staff!.Id!.Value,
                        // The studio reads the digits of the time we send as its own wall clock and ignores the offset
                        // (the SDK always writes UTC), so send the wall-clock digits as they are.
                        StartDateTime = new DateTimeOffset(start.DateTime, TimeSpan.Zero),
                        EndDateTime = new DateTimeOffset(end.DateTime, TimeSpan.Zero),
                        ApplyPayment = false,
                        SendEmail = false,
                    },
                }, c.Options, c.Ct), token);
                var ap = r.Appointment ?? throw new StudioException(502, "The studio booked the session but did not return the booking.");
                return new BookedItem(ap.Id ?? throw new StudioException(502, "The studio booked the session but did not return its id."), start, end, a.Staff!.Id, a.Location!.Id);
            },
            Reread: async token =>
            {
                var found = await FindAppointmentAsync(clientId, sessionTypeId, start, token);
                return found is null ? null : new BookedItem(found.Id!.Value, start, end, found.StaffId, found.LocationId);
            });

        var row = await BookAsync(spec, ct);
        return ToDto(CheckSameAsk(row, staffId));
    }

    private StudioBooking CheckSameAsk(StudioBooking row, long? requestedStaff)
    {
        if (requestedStaff.HasValue && row.StaffId.HasValue && row.StaffId != requestedStaff)
            throw new StudioException(409, "That time is already booked for you with a different trainer.");
        return row;
    }

    private async Task EnsureOnGrid(int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        var grid = await _read.GridAsync(sessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(start.DateTime)))
            throw new StudioException(409, "That is not a time a session of this type can start.");
    }

    /// <summary>The start time must be one the slots list returns and be bookable with a trainer.</summary>
    private async Task EnsureSlotBookableAsync(int sessionTypeId, DateTimeOffset startTime, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startTime.DateTime);
        var offset = await _clock.OffsetAsync(day, ct);
        await EnsureOnGrid(sessionTypeId, startTime.ToOffset(offset), ct);
        await _read.FindAvailabilityAsync(sessionTypeId, startTime, staffId, ct);
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var r = await _gateway.Read(c => c.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = clientId,
            RequestStartDate = DayStart(day), RequestEndDate = DayStart(day), RequestLimit = StudioReadService.PageSize,
        }, c.Options, c.Ct), ct);
        // the studio's appointment times are wall-clock text: compare the wall clock
        return (r.Appointments ?? []).FirstOrDefault(a => a.Id.HasValue && a.ClientId == clientId && a.SessionTypeId == sessionTypeId
            && a.StartDateTime.HasValue && a.StartDateTime.Value.DateTime == start.DateTime
            && a.Status != Status.Cancelled && a.Status != Status.LateCancelled);
    }

    // ================================================================ the booking claim

    private Task<StudioBooking?> FindBookedAsync(string owner, string kind, string target) =>
        Db(c => c.StudioBookings.AsNoTracking()
            .Where(b => b.OwnerUserKey == owner && b.Kind == kind && b.Target == target)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync())
        .ContinueWith(t => t.Result is { State: StudioStates.Booked } ? t.Result : null);

    private async Task<StudioBooking> BookAsync(BookingSpec spec, CancellationToken ct)
    {
        while (true)
        {
            var latest = await Db(c => c.StudioBookings.AsNoTracking()
                .Where(b => b.OwnerUserKey == spec.Owner && b.Kind == spec.Kind && b.Target == spec.Target)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct));

            if (latest is { State: StudioStates.Booked })
                return latest; // the same request again: the first one's answer

            if (latest is { State: StudioStates.Pending or StudioStates.Unknown })
            {
                if (latest.LeaseUntilUtc >= Now)
                {
                    await WaitAsync(ct, "Your booking is still being made; try again in a moment.");
                    continue;
                }
                if (!await TryTakeoverAsync(latest))
                    continue;
                // the first request died or lost its connection: look the booking up before sending anything
                var found = await SettleAsync(spec, latest, leaseRanOut: true);
                if (found is not null) return found;
                continue; // nothing there: the claim was released, start again
            }

            var generation = latest is { State: StudioStates.Cancelled } ? latest.Generation + 1 : 1;
            await spec.Validate(); // before the claim: a refused request never takes one

            var claim = new StudioBooking
            {
                OwnerUserKey = spec.Owner, Kind = spec.Kind, Target = spec.Target, Generation = generation,
                State = StudioStates.Pending, MindbodyClientId = spec.ClientId, ClassId = spec.ClassId, SessionTypeId = spec.SessionTypeId,
                LeaseUntilUtc = Now + Lease,
            };
            if (!await _store.TryInsertAsync(claim))
                continue; // the primary key refused it: another request holds the claim; wait for it above

            BookedItem item;
            try
            {
                item = await spec.Send(ct);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or OperationCanceledException)
            {
                var found = await SettleAsync(spec, claim, leaseRanOut: false);
                if (found is not null) return found;
                throw new StudioException(504, "The studio did not confirm the booking yet; send the request again.", ex);
            }
            catch (Exception)
            {
                await DeleteBooking(claim);
                throw; // the studio refused: free the claim
            }

            return await RecordAsync(claim, item);
        }
    }

    private async Task<StudioBooking> RecordAsync(StudioBooking claim, BookedItem item)
    {
        await MutateBooking(claim, _ => true, b =>
        {
            b.State = StudioStates.Booked;
            b.MindbodyBookingId = item.BookingId;
            b.StartTime = item.Start;
            b.EndTime = item.End;
            b.StaffId = item.StaffId;
            b.LocationId = item.LocationId;
        });
        claim.State = StudioStates.Booked;
        claim.MindbodyBookingId = item.BookingId;
        claim.StartTime = item.Start;
        claim.EndTime = item.End;
        claim.StaffId = item.StaffId;
        claim.LocationId = item.LocationId;
        return claim;
    }

    private Task<bool> MutateBooking(StudioBooking k, Func<StudioBooking, bool> guard, Action<StudioBooking> change) =>
        _store.MutateAsync(c => c.StudioBookings.FirstOrDefaultAsync(b => b.OwnerUserKey == k.OwnerUserKey && b.Kind == k.Kind && b.Target == k.Target && b.Generation == k.Generation), guard, change);

    private Task DeleteBooking(StudioBooking k) =>
        _store.DeleteAsync(c => c.StudioBookings.FirstOrDefaultAsync(b => b.OwnerUserKey == k.OwnerUserKey && b.Kind == k.Kind && b.Target == k.Target && b.Generation == k.Generation), b => b.State != StudioStates.Booked);

    /// <summary>
    /// Looks the booking up at the studio. Found: recorded as booked. Not found: after a lease that ran out the write did not
    /// land, so the claim is freed for a fresh send; right after our own failed send it becomes Unknown for a short lease
    /// (the write may still be in flight) and the next request settles it.
    /// </summary>
    private async Task<StudioBooking?> SettleAsync(BookingSpec spec, StudioBooking claim, bool leaseRanOut)
    {
        using var again = MindbodyGateway.CreateBudget(CancellationToken.None, TimeSpan.FromSeconds(5));
        BookedItem? found = null;
        var readOk = true;
        try { found = await spec.Reread(again.Token); }
        catch (Exception ex) { readOk = false; _logger.LogWarning("Re-read after an unknown outcome failed: {Kind}", ex.GetType().Name); }

        if (found is not null) return await RecordAsync(claim, found);

        if (leaseRanOut && readOk)
        {
            await DeleteBooking(claim);
            return null;
        }
        var until = Now + UnknownLease;
        await MutateBooking(claim, b => b.State != StudioStates.Booked, b => { b.State = StudioStates.Unknown; b.LeaseUntilUtc = until; });
        return null;
    }

    private Task<bool> TryTakeoverAsync(StudioBooking row) =>
        MutateBooking(row, b => b.LeaseUntilUtc == row.LeaseUntilUtc && b.State != StudioStates.Booked, b => b.LeaseUntilUtc = Now + Lease);

    private static async Task WaitAsync(CancellationToken ct, string inProgress)
    {
        try { await Task.Delay(200, ct); }
        catch (OperationCanceledException) { throw new StudioException(409, inProgress); }
        if (ct.IsCancellationRequested) throw new StudioException(409, inProgress);
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.MindbodyBookingId!.Value, b.Kind, b.ClassId, b.SessionTypeId, b.StaffId, b.LocationId, b.StartTime, b.EndTime);

    // ================================================================ cancel

    public async Task<StudioCancelDto> CancelAsync(string owner, string kind, long bookingId, CancellationToken ct)
    {
        // only a booking this app recorded for the caller can be cancelled by the caller
        var booking = await Db(c => c.StudioBookings.AsNoTracking()
            .Where(b => b.OwnerUserKey == owner && b.Kind == kind && b.MindbodyBookingId == bookingId)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct));
        if (booking is null || booking.State is StudioStates.Pending or StudioStates.Unknown)
            throw new StudioException(404, "You have no such booking.");
        var done = new StudioCancelDto(bookingId, kind, "cancelled");
        if (booking.State == StudioStates.Cancelled) return done;

        while (true)
        {
            var claim = await Db(c => c.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.MindbodyBookingId == bookingId, ct));

            if (claim is { State: StudioStates.Cancelled })
            {
                await MarkCancelled(booking);
                return done;
            }

            if (claim is not null)
            {
                if (claim.LeaseUntilUtc >= Now)
                {
                    await WaitAsync(ct, "Your cancellation is still being processed; try again in a moment.");
                    continue;
                }
                if (!await TryTakeoverCancellationAsync(claim)) continue;
                // the first cancel died or lost its connection: see whether the booking is gone
                if (await IsGoneAsync(booking))
                {
                    await RecordCancelled(booking);
                    return done;
                }
            }
            else
            {
                if (!await _store.TryInsertAsync(new StudioCancellation { Kind = kind, MindbodyBookingId = bookingId, State = StudioStates.Cancelling, LeaseUntilUtc = Now + Lease }))
                    continue; // the primary key refused it: a re-sent DELETE is already being handled; wait for it
            }

            try
            {
                await SendCancelAsync(booking, ct);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or OperationCanceledException)
            {
                if (await IsGoneAsync(booking))
                {
                    await RecordCancelled(booking);
                    return done;
                }
                var until = Now + UnknownLease;
                await _store.MutateAsync(c => c.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == kind && x.MindbodyBookingId == bookingId),
                    x => x.State != StudioStates.Cancelled, x => x.LeaseUntilUtc = until);
                throw new StudioException(504, "The studio did not confirm the cancellation yet; send the request again.", ex);
            }
            catch (Exception)
            {
                await _store.DeleteAsync(c => c.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == kind && x.MindbodyBookingId == bookingId), x => x.State != StudioStates.Cancelled);
                throw; // the studio refused: free the claim
            }

            await RecordCancelled(booking);
            return done;
        }
    }

    private async Task SendCancelAsync(StudioBooking b, CancellationToken ct)
    {
        if (b.Kind == ClassKind)
        {
            await _gateway.Write("RemoveClientFromClass", c => c.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new RemoveClientFromClassRequest { ClassId = b.ClassId!.Value, ClientId = b.MindbodyClientId, VisitId = (int)b.MindbodyBookingId!.Value, SendEmail = false },
            }, c.Options, c.Ct), ct);
        }
        else
        {
            await _gateway.Write("UpdateAppointment", c => c.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                Body = new UpdateAppointmentRequest { AppointmentId = b.MindbodyBookingId!.Value, Execute = "cancel" },
            }, c.Options, c.Ct), ct);
        }
    }

    /// <summary>True when the studio no longer holds the booking (absent or cancelled). A failed look-up is not "gone".</summary>
    private async Task<bool> IsGoneAsync(StudioBooking b)
    {
        using var again = MindbodyGateway.CreateBudget(CancellationToken.None, TimeSpan.FromSeconds(5));
        try
        {
            var day = DateOnly.FromDateTime((b.StartTime ?? DateTimeOffset.UtcNow).DateTime);
            if (b.Kind == ClassKind)
            {
                var r = await _gateway.Read(c => c.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                {
                    SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = b.MindbodyClientId,
                    RequestStartDate = DayStart(day), RequestEndDate = DayStart(day), RequestLimit = StudioReadService.PageSize,
                }, c.Options, c.Ct), again.Token);
                return !(r.Visits ?? []).Any(v => v.Id == b.MindbodyBookingId && v.LateCancelled != true);
            }
            var a = await _gateway.Read(c => c.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId, Authorization = c.Authorization, RequestClientId = b.MindbodyClientId,
                RequestAppointmentIds = [(int)b.MindbodyBookingId!.Value],
                RequestStartDate = DayStart(day), RequestEndDate = DayStart(day),
            }, c.Options, c.Ct), again.Token);
            var ap = (a.Appointments ?? []).FirstOrDefault(x => x.Id == b.MindbodyBookingId);
            return ap is null || ap.Status == Status.Cancelled || ap.Status == Status.LateCancelled;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Re-read after an unknown cancel outcome failed: {Kind}", ex.GetType().Name);
            return false;
        }
    }

    private Task<bool> TryTakeoverCancellationAsync(StudioCancellation row) =>
        _store.MutateAsync(c => c.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == row.Kind && x.MindbodyBookingId == row.MindbodyBookingId),
            x => x.LeaseUntilUtc == row.LeaseUntilUtc && x.State != StudioStates.Cancelled, x => x.LeaseUntilUtc = Now + Lease);

    private async Task RecordCancelled(StudioBooking booking)
    {
        await _store.MutateAsync(c => c.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == booking.Kind && x.MindbodyBookingId == booking.MindbodyBookingId),
            _ => true, x => x.State = StudioStates.Cancelled);
        await MarkCancelled(booking);
    }

    private Task<bool> MarkCancelled(StudioBooking booking) => MutateBooking(booking, _ => true, b => b.State = StudioStates.Cancelled);
}
