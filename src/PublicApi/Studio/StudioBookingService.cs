using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioBookingDto(
    long BookingId, string Kind, int? ClassId, int? SessionTypeId, string? Name, string StartTime, string EndTime);

/// <summary>What is kept about a booking so a repeated request can be answered and a booking cancelled.</summary>
public record BookingData(
    int? ClassId, int? SessionTypeId, string? Name, DateTimeOffset Start, DateTimeOffset End, string? StaffId, int? LocationId);

/// <summary>
/// Booking and cancelling. Every write is claimed in the store first, so a request sent again
/// (by the app, which retries when it gets no answer) never reaches Mindbody twice and is answered
/// with the outcome of the first.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _mb;
    private readonly StudioStore _store;
    private readonly StudioClientService _clients;
    private readonly StudioCatalogService _catalog;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(MindbodyGateway mb, StudioStore store, StudioClientService clients,
        StudioCatalogService catalog, SiteClock clock, ILogger<StudioBookingService> logger)
    {
        _mb = mb;
        _store = store;
        _clients = clients;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    private static string Serialize(BookingData d) => JsonSerializer.Serialize(d, Json);
    private static BookingData Read(StudioRecord r) => JsonSerializer.Deserialize<BookingData>(r.Data!, Json)!;

    private async Task<StudioBookingDto> ToDtoAsync(StudioRecord record, string kind, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var d = Read(record);
        return new StudioBookingDto(long.Parse(record.MindbodyId!), kind, d.ClassId, d.SessionTypeId, d.Name,
            SiteClock.Format(zone, d.Start), SiteClock.Format(zone, d.End));
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v)
        => v.LateCancelled == true
           || (v.AppointmentStatus is { } s && (s == "Cancelled" || s == "LateCancelled"));

    // =============== class bookings ===============

    /// <param name="asOperator">The operator places a shopper in any class of the timetable.</param>
    public async Task<StudioBookingDto> BookClassAsync(
        Shopper shopper, int classId, NewClientDetails? details, bool asOperator, CancellationToken ct)
    {
        var key = $"book:class:{shopper.Key}:{classId}";

        // A request sent again is answered with the first one's booking.
        var existing = await SettleExistingAsync(key, shopper, ct);
        if (existing is not null) return await ToDtoAsync(existing, "class", ct);

        var zone = await _clock.GetZoneAsync(ct);
        var cls = await _catalog.FindClassAsync(classId, ct)
                  ?? throw new StudioException(404, "There is no upcoming class with that id.");
        var start = SiteClock.FromSiteLocalClock(zone, cls.StartDateTime)
                    ?? throw new StudioException(502, "The studio returned a class without a start time.");
        if (!asOperator && !StudioCatalogService.ShopperCanAttend(cls, zone, _clock.UtcNow))
            throw new StudioException(409, "That class is not open for booking.");
        if (asOperator)
        {
            if (cls.IsCanceled == true) throw new StudioException(409, "That class is cancelled.");
            if (start <= _clock.UtcNow) throw new StudioException(409, "That class has already started.");
            if (cls.MaxCapacity is { } mc && cls.TotalBooked is { } tb && tb >= mc)
                throw new StudioException(409, "That class is full.");
        }
        var end = SiteClock.FromSiteLocalClock(zone, cls.EndDateTime) ?? start;
        var data = new BookingData(classId, null, cls.ClassDescription?.Name, start, end, null, cls.Location?.Id);

        var clientId = await _clients.EnsureClientAsync(shopper, details, ct);

        if (!await _store.TryClaimAsync(key, StudioKinds.ClassBooking, shopper.Key, Serialize(data), ct))
        {
            var winner = await SettleExistingAsync(key, shopper, ct);
            if (winner is not null) return await ToDtoAsync(winner, "class", ct);
            throw new StudioException(409, "The booking is being made; please try again.");
        }

        long visitId;
        try
        {
            // The studio books the same client into the same class twice if asked: look before asking
            // (the claim above stops two requests; this stops a booking the studio already holds from before).
            var already = await FindClassVisitAsync(clientId, data, zone, ct);
            if (already?.Id is { } existingVisit)
            {
                visitId = existingVisit;
            }
            else
            {
                var visit = await _mb.AddClientToClassAsync(clientId, classId, ct);
                if (visit?.WaitlistEntryId is not null)
                {
                    await _store.ReleaseAsync(key, ct);
                    throw new StudioException(409, "That class is full.");
                }
                visitId = visit?.Id ?? throw new UnknownOutcomeException("The studio did not confirm the booking.");
            }
        }
        catch (MindbodyRefusalException refusal)
        {
            // Refused because the client is already in the class? Then the booking is done.
            var found = await FindClassVisitAsync(clientId, data, zone, ct);
            if (found?.Id is { } id)
            {
                _logger.LogInformation("Studio class booking already existed (code {Code})", refusal.Code);
                visitId = id;
            }
            else
            {
                await _store.ReleaseAsync(key, ct);
                throw;
            }
        }
        catch (UnknownOutcomeException)
        {
            long? settled = null;
            try
            {
                settled = (await FindClassVisitAsync(clientId, data, zone, ct))?.Id;
                if (settled is null) await _store.ReleaseAsync(key, ct); // it did not land
            }
            catch (StudioException)
            {
                await _store.SetAsync(key, StudioStates.Unknown, null, clientId, null, ct);
                throw;
            }
            if (settled is null) throw;
            visitId = settled.Value;
        }
        catch (StudioException)
        {
            await _store.ReleaseAsync(key, CancellationToken.None);
            throw;
        }

        await _store.SetAsync(key, StudioStates.Done, visitId.ToString(), clientId, null, ct);
        var record = (await _store.FindAsync(key, ct))!;
        return await ToDtoAsync(record, "class", ct);
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, BookingData data, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = data.Start.AddDays(-1);
        var visits = await _mb.GetClientScheduleAsync(clientId, day, data.Start.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == data.ClassId && v.Id is not null && !IsCancelled(v));
    }

    /// <summary>
    /// The booking an earlier request with this key made. Null when there is none (or it was cancelled and is booked afresh).
    /// A booking left Unknown, or claimed and never settled, is settled against Mindbody here.
    /// </summary>
    private async Task<StudioRecord?> SettleExistingAsync(string key, Shopper shopper, CancellationToken ct)
    {
        var record = await _store.FindAsync(key, ct);
        if (record is null) return null;

        if (record.State == StudioStates.Claimed)
            record = await _store.WaitSettledAsync(key, StaleClaim, ct);
        if (record is null) return null;
        if (record.State == StudioStates.Done && record.MindbodyId != null) return record;

        if (record.State == StudioStates.Cancelled)
        {
            await _store.ReleaseAsync(key, ct);
            return null;
        }

        // Unknown, or a claim that never settled: find out what Mindbody did.
        var data = Read(record);
        var clientRecord = await _store.FindAsync($"client:{shopper.Key}", ct);
        var clientId = record.ClientId ?? clientRecord?.ClientId;
        if (clientId is null) { await _store.ReleaseAsync(key, ct); return null; }
        var zone = await _clock.GetZoneAsync(ct);

        long? id;
        if (record.Kind == StudioKinds.ClassBooking)
            id = (await FindClassVisitAsync(clientId, data, zone, ct))?.Id;
        else
            id = (await FindAppointmentAsync(clientId, data, zone, ct))?.AppointmentId;
        if (id is null)
        {
            await _store.ReleaseAsync(key, ct);
            return null;
        }
        await _store.SetAsync(key, StudioStates.Done, id.Value.ToString(), clientId, null, ct);
        return await _store.FindAsync(key, ct);
    }

    // =============== appointment bookings ===============

    public async Task<StudioBookingDto> BookAppointmentAsync(
        Shopper shopper, int sessionTypeId, DateTimeOffset startTime, long? staffId, int? locationId,
        NewClientDetails? details, CancellationToken ct)
    {
        var start = startTime.ToUniversalTime();
        var key = $"book:appt:{shopper.Key}:{sessionTypeId}:{start.UtcTicks}";

        var existing = await SettleExistingAsync(key, shopper, ct);
        if (existing is not null) return await ToDtoAsync(existing, "appointment", ct);

        if (start <= _clock.UtcNow) throw new StudioException(409, "That time has already passed.");
        var zone = await _clock.GetZoneAsync(ct);
        var type = await _catalog.RequireSessionTypeAsync(sessionTypeId, ct);
        var length = StudioCatalogService.LengthOf(type);

        // The time must be one Mindbody offers: inside an availability of a trainer for this session type.
        var day = SiteClock.StartOfDay(zone, SiteClock.SiteDate(zone, start));
        var (availabilities, truncated) = await _mb.GetBookableItemsAsync(sessionTypeId, day, day, ct);
        var candidates = availabilities.Where(a =>
            a.SessionType?.Id == sessionTypeId
            && a.StartDateTime is { } s && a.BookableEndDateTime is { } e && s <= start && start <= e
            && (staffId is null || a.Staff?.Id == staffId)
            && (locationId is null || a.Location?.Id == locationId)
            && a.Staff?.Id is not null && a.Location?.Id is not null).ToList();
        if (candidates.Count == 0)
        {
            if (truncated) throw new StudioException(503, "The availability could not be fully checked; try again.");
            throw new StudioException(409, "No trainer is available for that session at that time.");
        }
        var availability = candidates[0];

        var data = new BookingData(null, sessionTypeId, type.Name, start, start.AddMinutes(length),
            availability.Staff!.Id!.ToString(), availability.Location!.Id);

        var clientId = await _clients.EnsureClientAsync(shopper, details, ct);

        if (!await _store.TryClaimAsync(key, StudioKinds.AppointmentBooking, shopper.Key, Serialize(data), ct))
        {
            var winner = await SettleExistingAsync(key, shopper, ct);
            if (winner is not null) return await ToDtoAsync(winner, "appointment", ct);
            throw new StudioException(409, "The booking is being made; please try again.");
        }

        long appointmentId;
        try
        {
            // An appointment the studio already holds for this client at this time is the answer.
            var held = await FindAppointmentAsync(clientId, data, zone, ct);
            if (held?.AppointmentId is { } heldId)
            {
                await _store.SetAsync(key, StudioStates.Done, heldId.ToString(), clientId, null, ct);
                return await ToDtoAsync((await _store.FindAsync(key, ct))!, "appointment", ct);
            }

            // Several trainers can cover the time: when one refuses, the next is tried (the claim stays).
            Appointment? appointment = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                try
                {
                    appointment = await _mb.AddAppointmentAsync(new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = candidate.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = candidate.Staff!.Id,
                        StartDateTime = start,
                        ApplyPayment = false,
                    }, ct);
                    data = data with { StaffId = candidate.Staff.Id.ToString(), LocationId = candidate.Location.Id };
                    break;
                }
                catch (MindbodyRefusalException) when (i < candidates.Count - 1)
                {
                    // try the next trainer
                }
            }
            appointmentId = appointment?.Id ?? throw new UnknownOutcomeException("The studio did not confirm the booking.");
        }
        catch (MindbodyRefusalException refusal)
        {
            var found = await FindAppointmentAsync(clientId, data, zone, ct);
            if (found?.AppointmentId is { } id)
            {
                _logger.LogInformation("Studio appointment already existed (code {Code})", refusal.Code);
                appointmentId = id;
            }
            else
            {
                await _store.ReleaseAsync(key, ct);
                throw;
            }
        }
        catch (UnknownOutcomeException)
        {
            long? settled = null;
            try
            {
                settled = (await FindAppointmentAsync(clientId, data, zone, ct))?.AppointmentId;
                if (settled is null) await _store.ReleaseAsync(key, ct);
            }
            catch (StudioException)
            {
                await _store.SetAsync(key, StudioStates.Unknown, null, clientId, null, ct);
                throw;
            }
            if (settled is null) throw;
            appointmentId = settled.Value;
        }
        catch (StudioException)
        {
            await _store.ReleaseAsync(key, CancellationToken.None);
            throw;
        }

        await _store.SetAsync(key, StudioStates.Done, appointmentId.ToString(), clientId, null, ct);
        var record = (await _store.FindAsync(key, ct))!;
        return await ToDtoAsync(record, "appointment", ct);
    }

    /// <summary>An appointment of this client at this start (the schedule's times are matched as instants or as site-local clock times).</summary>
    private async Task<VisitWithWaitlistInfo?> FindAppointmentAsync(string clientId, BookingData data, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await _mb.GetClientScheduleAsync(clientId, data.Start.AddDays(-1), data.Start.AddDays(1), ct);
        return visits.FirstOrDefault(v =>
            v.AppointmentId is not null && !IsCancelled(v) && v.StartDateTime is { } s
            && (s == data.Start || SiteClock.FromSiteLocalClock(zone, s) == data.Start)
            && (data.StaffId is null || v.StaffId is null || v.StaffId.ToString() == data.StaffId));
    }

    // =============== cancelling ===============

    public Task CancelClassBookingAsync(Shopper shopper, long bookingId, CancellationToken ct)
        => CancelAsync(shopper, bookingId, StudioKinds.ClassBooking, StudioKinds.ClassCancel, ct);

    public Task CancelAppointmentBookingAsync(Shopper shopper, long bookingId, CancellationToken ct)
        => CancelAsync(shopper, bookingId, StudioKinds.AppointmentBooking, StudioKinds.AppointmentCancel, ct);

    private async Task CancelAsync(Shopper shopper, long bookingId, string bookingKind, string cancelKind, CancellationToken ct)
    {
        // Only a booking this shopper made through the app can be cancelled by them; any other is "not found".
        var booking = await _store.FindByMindbodyIdAsync(bookingKind, bookingId.ToString(), shopper.Key, ct)
                      ?? throw new StudioException(404, "You have no such booking.");
        if (booking.State == StudioStates.Cancelled) return; // cancelled before: a repeated request succeeds too

        var cancelKey = $"{cancelKind}:{bookingId}";
        if (!await _store.TryClaimAsync(cancelKey, cancelKind, shopper.Key, null, ct))
        {
            var other = await _store.WaitSettledAsync(cancelKey, StaleClaim, ct);
            if (other?.State == StudioStates.Done) return;
            if (other is null || other.State == StudioStates.Claimed || other.State == StudioStates.Unknown)
            {
                // the other request never settled: take the claim over by settling against Mindbody below
                if (other is not null) await _store.ReleaseAsync(cancelKey, ct);
                if (!await _store.TryClaimAsync(cancelKey, cancelKind, shopper.Key, null, ct))
                    throw new StudioException(409, "The cancellation is being processed; please try again.");
            }
        }

        var data = Read(booking);
        var clientId = booking.ClientId ?? throw new StudioException(409, "The booking has no studio client.");
        var zone = await _clock.GetZoneAsync(ct);
        var isClass = bookingKind == StudioKinds.ClassBooking;

        try
        {
            if (isClass) await _mb.RemoveClientFromClassAsync(clientId, data.ClassId!.Value, bookingId, ct);
            else await _mb.CancelAppointmentAsync(bookingId, ct);
        }
        catch (MindbodyRefusalException refusal)
        {
            // Refused because it is already cancelled (or never was a live booking)? Then it is done.
            if (!await IsGoneAsync(clientId, data, bookingId, isClass, zone, ct))
            {
                await _store.ReleaseAsync(cancelKey, ct);
                throw;
            }
            _logger.LogInformation("Studio booking was already cancelled (code {Code})", refusal.Code);
        }
        catch (UnknownOutcomeException)
        {
            try
            {
                if (!await IsGoneAsync(clientId, data, bookingId, isClass, zone, ct))
                {
                    await _store.ReleaseAsync(cancelKey, ct);
                    throw;
                }
            }
            catch (StudioException ex) when (ex is not UnknownOutcomeException)
            {
                await _store.SetAsync(cancelKey, StudioStates.Unknown, null, null, null, ct);
                throw new UnknownOutcomeException("The cancellation could not be confirmed.", ex);
            }
        }
        catch (StudioException)
        {
            await _store.ReleaseAsync(cancelKey, CancellationToken.None);
            throw;
        }

        await _store.SetAsync(cancelKey, StudioStates.Done, bookingId.ToString(), clientId, null, ct);
        await _store.SetAsync(booking.Key, StudioStates.Cancelled, null, null, null, ct);
    }

    private async Task<bool> IsGoneAsync(string clientId, BookingData data, long bookingId, bool isClass, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await _mb.GetClientScheduleAsync(clientId, data.Start.AddDays(-1), data.Start.AddDays(1), ct);
        var live = isClass
            ? visits.Any(v => v.Id == bookingId && v.ClassId == data.ClassId && !IsCancelled(v))
            : visits.Any(v => v.AppointmentId == bookingId && !IsCancelled(v));
        return !live;
    }
}
