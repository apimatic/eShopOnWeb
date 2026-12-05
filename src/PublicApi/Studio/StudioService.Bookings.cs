using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    // ---- feature 3 / 6: book a class ----------------------------------------------------------------------------

    /// <summary>Books the shopper into a class; <paramref name="operatorMode"/> books any class of the timetable.</summary>
    public async Task<StudioBookingDto> BookClassAsync(StudioShopper user, int? classId, ClientDetails? details, bool operatorMode, CancellationToken ct)
    {
        if (classId is null)
            throw StudioException.BadRequest("classId is required.");

        var zone = await _clock.ZoneAsync(ct);
        var identity = user.UserName;

        // A request sent again after the booking was made is answered with that booking, whatever the class looks like now.
        var key = $"class:{StudioClientService.Key(identity)}:{classId.Value}";
        if (await FindConfirmedAsync(key, ct) is { } already)
            return ToDto(already, zone);

        var existingClient = await _clients.FindExistingAsync(identity, ct);

        // The class must be one this studio offers: the shopper list's rules, or any live class of the timetable.
        var cls = await FindClassAsync(zone, classId.Value, !operatorMode, existingClient, ct);
        if (cls is null || !InTimetable(cls))
            throw StudioException.NotFound("There is no such class in the timetable.");
        var start = SiteClock.FromLocal(cls.StartDateTime!.Value, zone);
        var end = SiteClock.FromLocal(cls.EndDateTime!.Value, zone);
        if (start <= _clock.UtcNow)
            throw StudioException.Conflict("That class has already started.");
        if (operatorMode)
        {
            if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
                throw StudioException.Conflict("That class is full.");
        }
        else if (!IsOffered(cls, existingClient is not null))
            throw StudioException.Conflict("That class is not open for booking (full, closed to online booking, or not available to you).");

        var clientId = await _clients.ResolveAsync(user, details, ct);

        var draft = new StudioBooking
        {
            BookingKey = key,
            OwnerIdentity = StudioClientService.Key(identity),
            Kind = StudioBooking.KindClass,
            MindbodyClientId = clientId,
            ClassId = classId.Value,
            StartUtc = start,
            EndUtc = end,
        };

        var claim = await ClaimAsync(draft, (b, token) => ProbeClassAsync(b, zone, token), ct);
        if (claim.Replay)
            return ToDto(claim.Booking, zone);

        try
        {
            var response = await _gateway.CallAsync((auth, token) => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value, SendEmail = false },
            }, cancellationToken: token), true, ct);

            var visit = response.Visit;
            if (visit?.WaitlistEntryId is not null)
            {
                await ReleaseAsync(claim);
                throw StudioException.Conflict("That class is full; the studio would only have put you on a waiting list, which is not supported.");
            }

            if (visit?.Id is null)
                throw new StudioProviderException(null, null, null, true);

            await ConfirmAsync(claim.Booking, visit.Id.Value, ct);
            _logger.LogInformation("Class booking confirmed {BookingKey} visit={VisitId}", claim.Booking.BookingKey, visit.Id);
            return ToDto(claim.Booking, zone);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            return await SettleAfterUnknownAsync(claim, ex, (b, token) => ProbeClassAsync(b, zone, token), zone);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await SettleQuietlyAsync(claim, (b, token) => ProbeClassAsync(b, zone, token));
            throw;
        }
    }

    private Task<StudioBooking?> FindConfirmedAsync(string key, CancellationToken ct) =>
        _db.StudioBookings.AsNoTracking().Where(b => b.BookingKey == key && b.State == StudioBooking.Confirmed).FirstOrDefaultAsync(ct);

    private async Task<Class?> FindClassAsync(TimeZoneInfo zone, int classId, bool shopper, string? clientId, CancellationToken ct)
    {
        var today = await _clock.TodayAsync(ct);
        var classes = await FetchClassesAsync(zone, today.AddDays(-1), today.AddDays(ClassLookAheadDays), [classId], shopper, clientId, ct);
        return classes.FirstOrDefault(c => c.Id == classId);
    }

    // ---- feature 3: book a one-to-one session --------------------------------------------------------------------

    public async Task<StudioBookingDto> BookAppointmentAsync(StudioShopper user, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is null || request.StaffId is null || request.LocationId is null || string.IsNullOrWhiteSpace(request.StartTime))
            throw StudioException.BadRequest("sessionTypeId, staffId, locationId and startTime are required.");
        var text = request.StartTime.Trim();
        if (!HasOffset.IsMatch(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw StudioException.BadRequest("startTime must be an ISO-8601 date-time with a UTC offset.");

        var zone = await _clock.ZoneAsync(ct);
        var start = parsed.ToUniversalTime();

        var key = $"appt:{StudioClientService.Key(user.UserName)}:{request.SessionTypeId}:{request.StaffId}:{start:yyyyMMddHHmm}";
        if (await FindConfirmedAsync(key, ct) is { } already)
            return ToDto(already, zone);
        if (start <= _clock.UtcNow)
            throw StudioException.Conflict("That time has already passed.");

        var type = await RequireAppointmentTypeAsync(request.SessionTypeId.Value, ct);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength
            ?? throw StudioException.Unprocessable("This session type has no length configured in the studio.");
        var localStart = TimeZoneInfo.ConvertTime(start, zone);

        // The time must be one the studio starts this type of session at ...
        var starts = await ActiveStartTimesAsync(request.SessionTypeId.Value, ct);
        if (!starts.Contains(localStart.TimeOfDay))
            throw StudioException.Conflict("That is not a time at which this session type can start.");

        // ... and the trainer must be free at the chosen place then.
        var day = DateOnly.FromDateTime(localStart.DateTime);
        var items = await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [request.SessionTypeId.Value],
                RequestLocationIds = [request.LocationId.Value],
                RequestStaffIds = [request.StaffId.Value],
                RequestStartDate = SiteClock.DateParam(day, zone),
                RequestEndDate = SiteClock.DateParam(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
        }, 20, ct);

        var bookable = items.Any(a =>
            a.StartDateTime is not null
            && a.Staff?.Id == request.StaffId && a.Location?.Id == request.LocationId
            && SiteClock.FromLocal(a.StartDateTime.Value, zone) <= start
            && start <= SiteClock.FromLocal(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone));
        if (!bookable)
            throw StudioException.Conflict("That trainer cannot be booked at that time and place.");

        var identity = user.UserName;
        var clientId = await _clients.ResolveAsync(user, request, ct);

        var draft = new StudioBooking
        {
            BookingKey = key,
            OwnerIdentity = StudioClientService.Key(identity),
            Kind = StudioBooking.KindAppointment,
            MindbodyClientId = clientId,
            SessionTypeId = request.SessionTypeId,
            StaffId = request.StaffId,
            LocationId = request.LocationId,
            StartUtc = start,
            EndUtc = start.AddMinutes(minutes),
        };

        var claim = await ClaimAsync(draft, (b, token) => ProbeAppointmentAsync(b, zone, token), ct);
        if (claim.Replay)
            return ToDto(claim.Booking, zone);

        try
        {
            var response = await _gateway.CallAsync((auth, token) => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = request.LocationId.Value,
                    SessionTypeId = request.SessionTypeId,
                    StaffId = request.StaffId,
                    StartDateTime = SiteClock.BodyParam(localStart.DateTime),
                    EndDateTime = SiteClock.BodyParam(localStart.DateTime.AddMinutes(minutes)),
                    SendEmail = false,
                    PartnerExternalId = ExternalId(claim.Booking),
                },
            }, cancellationToken: token), true, ct);

            var id = response.Appointment?.Id;
            if (id is null)
                throw new StudioProviderException(null, null, null, true);

            await ConfirmAsync(claim.Booking, id.Value, ct);
            _logger.LogInformation("Appointment booking confirmed {BookingKey} appointment={AppointmentId}", claim.Booking.BookingKey, id);
            return ToDto(claim.Booking, zone);
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            return await SettleAfterUnknownAsync(claim, ex, (b, token) => ProbeAppointmentAsync(b, zone, token), zone);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await SettleQuietlyAsync(claim, (b, token) => ProbeAppointmentAsync(b, zone, token));
            throw;
        }
    }

    private static string ExternalId(StudioBooking b) => "eshop-" + Hash(b.BookingKey);

    // ---- feature 4: cancel ---------------------------------------------------------------------------------------

    public Task<StudioCancellationDto> CancelClassAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, bookingId, StudioBooking.KindClass, ct);

    public Task<StudioCancellationDto> CancelAppointmentAsync(string identity, long bookingId, CancellationToken ct) =>
        CancelAsync(identity, bookingId, StudioBooking.KindAppointment, ct);

    private async Task<StudioCancellationDto> CancelAsync(string identity, long bookingId, string kind, CancellationToken ct)
    {
        var owner = StudioClientService.Key(identity);
        var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.MindbodyId == bookingId && b.OwnerIdentity == owner, ct);
        if (booking is null)
            throw StudioException.NotFound("There is no such booking.");

        var zone = await _clock.ZoneAsync(ct);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            switch (booking.State)
            {
                case StudioBooking.Cancelled:
                    return new StudioCancellationDto(bookingId, "Cancelled"); // a repeated cancellation is a success too
                case StudioBooking.Pending:
                    throw StudioException.Conflict("That booking is still being made; please retry.");
            }

            if (booking.State == StudioBooking.Confirmed || _clock.UtcNow - booking.AttemptStartedUtc > TakeoverAge)
            {
                booking.State = StudioBooking.Cancelling;
                booking.AttemptStartedUtc = _clock.UtcNow;
                booking.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _db.Entry(booking).ReloadAsync(ct);
                    continue;
                }

                return await PerformCancelAsync(booking, zone, ct);
            }

            // Cancelling by someone else, recently: wait for it, then look again.
            await Task.Delay(500, ct);
            await _db.Entry(booking).ReloadAsync(ct);
        }

        throw StudioException.Conflict("That booking is being cancelled; please retry.");
    }

    private async Task<StudioCancellationDto> PerformCancelAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        var id = booking.MindbodyId!.Value;
        async Task Revert()
        {
            booking.State = StudioBooking.Confirmed;
            booking.Version++;
            await SaveQuietlyAsync();
        }

        try
        {
            if (booking.Kind == StudioBooking.KindClass)
            {
                await _gateway.CallAsync((auth, token) => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.MindbodyClientId,
                        VisitId = (int)id,
                        SendEmail = false,
                    },
                }, cancellationToken: token), true, ct);
            }
            else
            {
                await _gateway.CallAsync((auth, token) => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    Body = new UpdateAppointmentRequest { AppointmentId = id, Execute = "cancel", SendEmail = false },
                }, cancellationToken: token), true, ct);
            }
        }
        catch (Exception ex) when (ex is StudioProviderException { OutcomeUnknown: true } or OperationCanceledException)
        {
            // The cancellation may have been carried out: look before deciding.
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            bool? gone;
            try
            {
                gone = await IsCancelledAsync(booking, zone, settle.Token);
            }
            catch (StudioException)
            {
                gone = null;
            }

            if (gone == true)
            {
                await MarkCancelledAsync(booking);
                return new StudioCancellationDto(id, "Cancelled");
            }

            await Revert();
            if (ex is OperationCanceledException) throw;
            throw gone == false ? new StudioProviderException(null, null, null, false, ex) : ex;
        }
        catch (StudioException)
        {
            await Revert();
            throw;
        }

        await MarkCancelledAsync(booking);
        _logger.LogInformation("Booking cancelled {BookingKey}", booking.BookingKey);
        return new StudioCancellationDto(id, "Cancelled");
    }

    private async Task MarkCancelledAsync(StudioBooking booking)
    {
        booking.State = StudioBooking.Cancelled;
        booking.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SaveQuietlyAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not save a studio booking state");
        }
    }

    private async Task<bool?> IsCancelledAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        if (booking.Kind == StudioBooking.KindClass)
        {
            var visits = await ScheduleAsync(booking, zone, ct);
            var visit = visits.FirstOrDefault(v => v.Id == booking.MindbodyId);
            return visit is null || visit.LateCancelled == true;
        }

        var appointments = await AppointmentsAsync(booking, zone, null, booking.MindbodyId, ct);
        var appointment = appointments.FirstOrDefault(a => a.Id == booking.MindbodyId);
        return appointment is null || appointment.Status == Status.Cancelled || appointment.Status == Status.LateCancelled;
    }

    // ---- claims and settling ------------------------------------------------------------------------------------

    private sealed record ProbeResult(bool ReadOk, long? MindbodyId);

    private sealed record BookingClaim(StudioBooking Booking, bool Replay, bool Reclaimed);

    private delegate Task<ProbeResult> Probe(StudioBooking booking, CancellationToken ct);

    /// <summary>
    /// Takes the booking's primary key before Mindbody is called. The second caller is refused by the key and finds
    /// the first one's outcome: a confirmed booking is simply answered again, an unfinished one is waited for and, if it
    /// stays unfinished, looked up at Mindbody.
    /// </summary>
    private async Task<BookingClaim> ClaimAsync(StudioBooking draft, Probe probe, CancellationToken ct)
    {
        draft.State = StudioBooking.Pending;
        draft.AttemptStartedUtc = _clock.UtcNow;
        _db.StudioBookings.Add(draft);
        try
        {
            await _db.SaveChangesAsync(ct);
            return new BookingClaim(draft, false, false);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(draft).State = EntityState.Detached;
        }

        var deadline = _clock.UtcNow + MaxWait;
        var polls = 0;
        while (true)
        {
            var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BookingKey == draft.BookingKey, ct);
            if (existing is null)
                return await ClaimAsync(draft, probe, ct);
            await _db.Entry(existing).ReloadAsync(ct);

            switch (existing.State)
            {
                case StudioBooking.Confirmed:
                    return new BookingClaim(existing, true, false);

                case StudioBooking.Cancelling:
                    throw StudioException.Conflict("That booking is being cancelled; please retry.");

                case StudioBooking.Cancelled:
                    existing.State = StudioBooking.Pending;
                    CopyPlan(draft, existing);
                    existing.AttemptStartedUtc = _clock.UtcNow;
                    existing.Version++;
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return new BookingClaim(existing, false, true);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        continue;
                    }

                default: // Pending: another request, or an earlier attempt whose outcome was never settled
                    if (polls > 0 && polls % 4 == 0)
                    {
                        // Looking is harmless: if the booking landed, answer with it.
                        ProbeResult found;
                        try { found = await probe(existing, ct); }
                        catch (StudioException) { found = new ProbeResult(false, null); }
                        if (found.ReadOk && found.MindbodyId is not null)
                        {
                            await ConfirmAsync(existing, found.MindbodyId.Value, ct);
                            return new BookingClaim(existing, true, false);
                        }

                        if (found.ReadOk && _clock.UtcNow - existing.AttemptStartedUtc > TakeoverAge)
                        {
                            existing.AttemptStartedUtc = _clock.UtcNow;
                            existing.Version++;
                            try
                            {
                                await _db.SaveChangesAsync(ct);
                                CopyPlan(draft, existing);
                                return new BookingClaim(existing, false, false);
                            }
                            catch (DbUpdateConcurrencyException)
                            {
                                continue;
                            }
                        }
                    }

                    if (_clock.UtcNow >= deadline)
                        throw StudioException.Conflict("That booking is still being made; please retry.");
                    polls++;
                    await Task.Delay(500, ct);
                    break;
            }
        }
    }

    private static void CopyPlan(StudioBooking from, StudioBooking to)
    {
        to.MindbodyClientId = from.MindbodyClientId;
        to.ClassId = from.ClassId;
        to.SessionTypeId = from.SessionTypeId;
        to.StaffId = from.StaffId;
        to.LocationId = from.LocationId;
        to.StartUtc = from.StartUtc;
        to.EndUtc = from.EndUtc;
        to.MindbodyId = null;
    }

    private async Task ConfirmAsync(StudioBooking booking, long mindbodyId, CancellationToken ct)
    {
        booking.State = StudioBooking.Confirmed;
        booking.MindbodyId = mindbodyId;
        booking.Version++;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(booking).ReloadAsync(ct); // someone else settled it with the same answer
        }
    }

    private async Task ReleaseAsync(BookingClaim claim)
    {
        try
        {
            if (claim.Reclaimed)
            {
                claim.Booking.State = StudioBooking.Cancelled;
                claim.Booking.Version++;
            }
            else
            {
                _db.StudioBookings.Remove(claim.Booking);
            }

            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release a studio booking claim");
        }
    }

    /// <summary>A write whose answer was lost: look it up, in the write's own catch, before answering.</summary>
    private async Task<StudioBookingDto> SettleAfterUnknownAsync(BookingClaim claim, StudioProviderException unknown, Probe probe, TimeZoneInfo zone)
    {
        using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ProbeResult found;
        try
        {
            found = await probe(claim.Booking, settle.Token);
        }
        catch (StudioException)
        {
            found = new ProbeResult(false, null);
        }

        if (found.ReadOk && found.MindbodyId is not null)
        {
            await ConfirmAsync(claim.Booking, found.MindbodyId.Value, CancellationToken.None);
            _logger.LogWarning("Booking {BookingKey} settled after an unanswered call: it had been made", claim.Booking.BookingKey);
            return ToDto(claim.Booking, zone);
        }

        if (found.ReadOk)
        {
            await ReleaseAsync(claim);
            throw new StudioProviderException(null, null, null, false, unknown); // nothing was booked: a retry is safe
        }

        // Still unknown: the claim stays Pending; the next request for the same booking looks it up first.
        _logger.LogError("Booking {BookingKey} left unsettled after an unanswered call", claim.Booking.BookingKey);
        throw unknown;
    }

    private async Task SettleQuietlyAsync(BookingClaim claim, Probe probe)
    {
        using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var found = await probe(claim.Booking, settle.Token);
            if (found.ReadOk && found.MindbodyId is not null)
                await ConfirmAsync(claim.Booking, found.MindbodyId.Value, CancellationToken.None);
            else if (found.ReadOk)
                await ReleaseAsync(claim);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            // stays Pending
        }
    }

    // ---- reading back what Mindbody holds ------------------------------------------------------------------------

    private async Task<ProbeResult> ProbeClassAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await ScheduleAsync(booking, zone, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == booking.ClassId && v.LateCancelled != true && v.Id is not null);
        return new ProbeResult(true, visit?.Id);
    }

    private async Task<ProbeResult> ProbeAppointmentAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        var appointments = await AppointmentsAsync(booking, zone, ExternalId(booking), null, ct);
        var match = appointments.FirstOrDefault(a => a.Id is not null && a.PartnerExternalId == ExternalId(booking)
                                                     && a.Status != Status.Cancelled && a.Status != Status.LateCancelled);
        return new ProbeResult(true, match?.Id);
    }

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(StudioBooking booking, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(booking.StartUtc, zone).DateTime);
        return await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestClientId = booking.MindbodyClientId,
                RequestStartDate = SiteClock.DateParam(day.AddDays(-1), zone),
                RequestEndDate = SiteClock.DateParam(day.AddDays(1), zone),
                RequestIncludeWaitlistEntries = false,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits, r.PaginationResponse?.TotalResults);
        }, 10, ct);
    }

    private async Task<List<Appointment>> AppointmentsAsync(StudioBooking booking, TimeZoneInfo zone, string? externalId, long? appointmentId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(booking.StartUtc, zone).DateTime);
        return await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestClientId = booking.MindbodyClientId,
                RequestStartDate = SiteClock.DateParam(day.AddDays(-1), zone),
                RequestEndDate = SiteClock.DateParam(day.AddDays(1), zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse?.TotalResults);
        }, 10, ct);
    }

    private static StudioBookingDto ToDto(StudioBooking b, TimeZoneInfo zone) => new(
        b.MindbodyId ?? 0, b.Kind, "Booked", SiteClock.Format(b.StartUtc, zone), SiteClock.Format(b.EndUtc, zone),
        b.ClassId, b.SessionTypeId, b.StaffId, b.LocationId);
}
