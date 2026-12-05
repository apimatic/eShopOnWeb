using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d\d:?\d\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---- 3a. book a class (shopper) and 6. book for a shopper (admin) ----------------------------------------------------

    /// <param name="byAdmin">A front-desk operator placing <paramref name="userName"/> in any class of the timetable.</param>
    public async Task<(BookingResult Booking, bool Created)> BookClassAsync(
        string? userName, ClassBookingInput input, bool byAdmin, CancellationToken ct)
    {
        if (input.ClassId is null) throw new StudioException(400, "missing_class", "'classId' is required.");
        var classId = input.ClassId.Value;
        var user = await RequireUserAsync(userName);
        var zone = await _clock.GetZoneAsync(ct);

        // Asked again (the app resends when it gets no answer): the booking that exists is the answer, whatever the class looks like now.
        var already = await LatestAsync($"class:{user.Id}:{classId}", ct);
        if (already is { State: StudioStates.Booked or StudioStates.Waitlisted }) return (ToResult(already, zone), false);

        var cls = await LoadClassAsync(classId, byAdmin, ct);
        var startWall = SiteClock.Wall(cls.StartDateTime!.Value);
        var endWall = cls.EndDateTime is { } e ? SiteClock.Wall(e) : startWall;

        var wantsWaitlist = input.Waitlist == true;
        var full = IsFull(cls, !byAdmin);
        if (full && !(wantsWaitlist && cls.IsWaitlistAvailable == true))
            throw new StudioException(409, "class_full",
                cls.IsWaitlistAvailable == true ? "The class is full; send waitlist=true to join its waitlist." : "The class is full.");

        var link = await _clients.EnsureClientAsync(user.Id, user.UserName!, input, ct);
        var key = $"class:{user.Id}:{classId}";

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var latest = await _db.StudioBookings.AsNoTracking().Where(b => b.BookingKey == key)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (latest is { State: StudioStates.Booked or StudioStates.Waitlisted })
                return (ToResult(latest, zone), false); // the same booking, asked for again

            StudioBooking row;
            if (latest is { State: StudioStates.Claimed })
            {
                if (_time.GetUtcNow() - latest.ClaimedAt <= StaleClaim) { await Task.Delay(PollEvery, ct); continue; }
                if (!await TakeOverAsync(latest, ct)) continue;
                row = latest;
            }
            else
            {
                row = new StudioBooking
                {
                    BookingKey = key,
                    Generation = (latest?.Generation ?? 0) + 1,
                    Id = Guid.NewGuid(),
                    Kind = "class",
                    OwnerUserId = user.Id,
                    ClientId = link.MindbodyClientId!,
                    ClassId = classId,
                    LocationId = cls.Location?.Id,
                    StaffId = cls.Staff?.Id,
                    StartWall = startWall,
                    EndWall = endWall,
                    ClaimedAt = _time.GetUtcNow(),
                };
                if (!await TryInsertAsync(row, ct)) continue; // another request holds the claim
            }

            var done = await PerformClassBookingAsync(row, link.MindbodyClientId!, startWall, full, ct);
            return (ToResult(done, zone), true);
        }
    }

    private Task<StudioBooking?> LatestAsync(string key, CancellationToken ct)
        => _db.StudioBookings.AsNoTracking().Where(b => b.BookingKey == key).OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);

    private async Task<Class> LoadClassAsync(int classId, bool byAdmin, CancellationToken ct)
    {
        var nowWall = await _clock.NowAsync(ct);
        var today = DateOnly.FromDateTime(nowWall);
        var (classes, truncated) = await ReadClassesAsync(today.AddDays(-1), today.AddDays(MaxClassDays), !byAdmin, [classId], ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null)
        {
            if (truncated) throw new StudioException(424, "studio_incomplete", "The studio's timetable could not be read completely.");
            throw new StudioException(404, "class_not_found",
                byAdmin ? "That class is not in the studio's timetable." : "That class is not one shoppers can book.");
        }
        if (cls.IsCanceled == true) throw new StudioException(409, "class_cancelled", "That class has been cancelled.");
        if (SiteClock.Wall(cls.StartDateTime.Value) <= nowWall)
            throw new StudioException(409, "class_started", "That class has already started.");
        if (!byAdmin && (cls.Active == false || cls.IsAvailable == false || cls.WebCapacity == 0))
            throw new StudioException(404, "class_not_found", "That class is not one shoppers can book.");
        return cls;
    }

    private async Task<StudioBooking> PerformClassBookingAsync(StudioBooking row, string clientId, DateTime startWall, bool full, CancellationToken ct)
    {
        var keepClaim = false;
        try
        {
            var found = await FindVisitAsync(clientId, row.ClassId!.Value, startWall, ct); // booked already (staff, earlier attempt)
            if (found is null)
            {
                var serviceId = await PickServiceAsync(clientId, row.ClassId.Value, ct);
                keepClaim = true; // from here on Mindbody may have acted
                try
                {
                    var response = await _gateway.WriteAsync((site, token) => _gateway.Api.ClassApi.AddClientToClass(
                        new AddClientToClassOperationRequest
                        {
                            SiteId = site,
                            Authorization = token,
                            Body = new AddClientToClassRequest
                            {
                                ClientId = clientId,
                                ClassId = row.ClassId.Value,
                                Waitlist = full ? true : null,
                                ClientServiceId = serviceId,
                                SendEmail = false,
                            },
                        }, cancellationToken: ct), ct);
                    var v = response.Visit;
                    found = new VisitRef(v?.Id, v?.WaitlistEntryId, v?.Id is null && v?.WaitlistEntryId is not null);
                    if (v is null || (v.Id is null && v.WaitlistEntryId is null))
                        found = await FindVisitAsync(clientId, row.ClassId.Value, startWall, ct)
                                ?? throw new StudioException(424, "studio_unreadable", "The studio did not confirm the booking.");
                    keepClaim = false;
                }
                catch (StudioException ex) when (ex.Code == "studio_refused")
                {
                    keepClaim = false;
                    found = await FindVisitAsync(clientId, row.ClassId.Value, startWall, ct);
                    if (found is null) throw MapRefusal(ex);
                }
                catch (StudioException ex)
                {
                    // The write may have landed (connection lost, 5xx): settle it by re-reading, not by reporting a failure.
                    using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    found = await FindVisitAsync(clientId, row.ClassId.Value, startWall, settle.Token);
                    if (found is null)
                    {
                        if (ex is not StudioUnknownOutcomeException) { keepClaim = false; throw; }
                        throw new StudioException(409, "in_progress", "Your booking is still being confirmed with the studio; try again in a moment.");
                    }
                    keepClaim = false;
                }
            }

            return await SaveBookedAsync(row, found.Waitlisted ? null : found.VisitId, found.Waitlisted ? found.WaitlistEntryId : null, null);
        }
        catch when (!keepClaim)
        {
            await ReleaseBookingAsync(row);
            throw;
        }
    }

    private sealed record VisitRef(long? VisitId, long? WaitlistEntryId, bool Waitlisted);

    /// <summary>The caller's live visit (or waitlist entry) in a class, read from their schedule.</summary>
    private async Task<VisitRef?> FindVisitAsync(string clientId, int classId, DateTime startWall, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var zone = await _clock.GetZoneAsync(ct);
        var (visits, truncated) = await PageAsync<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = SiteClock.DayParam(day, zone),
                    RequestEndDate = SiteClock.DayParam(day, zone),
                    RequestIncludeWaitlistEntries = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        var live = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true
                                              && !(v.AppointmentStatus?.Value is "Cancelled" or "LateCancelled"));
        if (live is null)
        {
            if (truncated) throw new StudioException(424, "studio_incomplete", "The caller's schedule could not be read completely.");
            return null;
        }
        return live.WaitlistInfo?.WaitlistId is { } w
            ? new VisitRef(null, w, true)
            : new VisitRef(live.Id, null, false);
    }

    private async Task<int?> PickServiceAsync(string clientId, int classId, CancellationToken ct)
    {
        var (services, _) = await PageAsync<ClientServiceWithActivationType>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.ClientApi.GetClientServices(
                new GetClientServicesOperationRequest
                {
                    SiteId = site, Authorization = token, RequestClientId = clientId, RequestClassId = classId,
                    RequestShowActiveOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.ClientServices, r.PaginationResponse?.TotalResults);
        });
        var usable = services.FirstOrDefault(s => s.Id is not null && s.Current != false && (s.Remaining is null || s.Remaining > 0));
        return usable?.Id is { } id ? checked((int)id) : null;
    }

    private static StudioException MapRefusal(StudioException ex)
    {
        var text = $"{ex.MindbodyCode} {ex.Message}".ToLowerInvariant();
        if (text.Contains("not available")) return new StudioException(409, "no_trainer_available", ex.Message, ex.MindbodyCode, ex);
        if (text.Contains("full") || text.Contains("capacity")) return new StudioException(409, "class_full", ex.Message, ex.MindbodyCode, ex);
        if (text.Contains("pricing") || text.Contains("payment") || text.Contains("pass")
            || text.Contains("remaining") || text.Contains("membership") || text.Contains("package"))
            return new StudioException(402, "payment_required",
                "The shopper has no pricing option that covers this booking: " + ex.Message, ex.MindbodyCode, ex);
        if (text.Contains("already")) return new StudioException(409, "already_booked", ex.Message, ex.MindbodyCode, ex);
        return ex;
    }

    // ---- 3b. book a one-to-one session --------------------------------------------------------------------------------

    public async Task<(BookingResult Booking, bool Created)> BookAppointmentAsync(
        string? userName, AppointmentBookingInput input, CancellationToken ct)
    {
        if (input.SessionTypeId is null) throw new StudioException(400, "missing_session_type", "'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(input.StartTime) || !HasOffset.IsMatch(input.StartTime.Trim())
            || !DateTimeOffset.TryParse(input.StartTime.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var startOffset))
            throw new StudioException(400, "invalid_start_time", "'startTime' must be an ISO-8601 date-time with its UTC offset, e.g. 2026-12-07T09:00:00-08:00.");

        var user = await RequireUserAsync(userName);
        var zone = await _clock.GetZoneAsync(ct);
        var nowWall = await _clock.NowAsync(ct);
        var startWall = TimeZoneInfo.ConvertTime(startOffset, zone).DateTime;
        startWall = new DateTime(startWall.Year, startWall.Month, startWall.Day, startWall.Hour, startWall.Minute, 0, DateTimeKind.Unspecified);

        var already = await LatestAsync($"appt:{user.Id}:{input.SessionTypeId}:{startWall:yyyyMMddHHmm}", ct);
        if (already is { State: StudioStates.Booked }) return (ToResult(already, zone), false);

        if (startWall <= nowWall) throw new StudioException(409, "start_in_past", "That session time has already passed.");

        var type = await RequireSessionTypeAsync(input.SessionTypeId.Value, ct);
        if (type.DefaultTimeLength is not > 0)
            throw new StudioException(422, "session_type_has_no_length", "That session type has no fixed length.");
        var grid = await ReadGridAsync(type.Id!.Value, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(startWall)))
            throw new StudioException(422, "not_a_session_time", "The studio does not start a session of this type at that time.");

        var link = await _clients.EnsureClientAsync(user.Id, user.UserName!, input, ct);
        var locationId = input.LocationId ?? link.HomeLocationId;
        var locations = await _gateway.ReadAsync((site, token) => _gateway.Api.SiteApi.GetLocations(
            new GetLocationsOperationRequest { SiteId = site, Authorization = token, RequestLimit = 200 }, cancellationToken: ct), ct);
        if (!(locations.Locations ?? []).Any(l => l.Id == locationId))
            throw new StudioException(422, "invalid_location", "locationId is not one of the studio's locations.");

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength.Value);
        var endWall = startWall + length;
        var key = $"appt:{user.Id}:{type.Id}:{startWall:yyyyMMddHHmm}";

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var latest = await _db.StudioBookings.AsNoTracking().Where(b => b.BookingKey == key)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (latest is { State: StudioStates.Booked }) return (ToResult(latest, zone), false);

            StudioBooking row;
            if (latest is { State: StudioStates.Claimed })
            {
                if (_time.GetUtcNow() - latest.ClaimedAt <= StaleClaim) { await Task.Delay(PollEvery, ct); continue; }
                if (!await TakeOverAsync(latest, ct)) continue;
                row = latest;
            }
            else
            {
                // a trainer must be free then, at that location (any other time on the grid is just a time the studio starts sessions)
                var staffId = await PickTrainerAsync(type.Id.Value, locationId, startWall, length, input.StaffId, ct);
                row = new StudioBooking
                {
                    BookingKey = key,
                    Generation = (latest?.Generation ?? 0) + 1,
                    Id = Guid.NewGuid(),
                    Kind = "appointment",
                    OwnerUserId = user.Id,
                    ClientId = link.MindbodyClientId!,
                    SessionTypeId = type.Id,
                    LocationId = locationId,
                    StaffId = staffId,
                    StartWall = startWall,
                    EndWall = endWall,
                    ClaimedAt = _time.GetUtcNow(),
                };
                if (!await TryInsertAsync(row, ct)) continue;
            }

            var done = await PerformAppointmentBookingAsync(row, ct);
            return (ToResult(done, zone), true);
        }
    }

    private async Task<long> PickTrainerAsync(int sessionTypeId, int locationId, DateTime startWall, TimeSpan length, long? wantedStaff, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var zone = await _clock.GetZoneAsync(ct);
        var (items, truncated) = await PageAsync<Availability>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLocationIds = [locationId],
                    RequestStaffIds = wantedStaff is { } s ? [s] : null,
                    RequestStartDate = SiteClock.DayParam(day, zone),
                    RequestEndDate = SiteClock.DayParam(day, zone),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        var match = items
            .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null)
            .Where(a => wantedStaff is null || a.Staff!.Id == wantedStaff)
            .Where(a => a.Location?.Id is null || a.Location.Id == locationId)
            .Where(a =>
            {
                var from = SiteClock.Wall(a.StartDateTime!.Value);
                var lastStart = a.BookableEndDateTime is { } b ? SiteClock.Wall(b)
                    : a.EndDateTime is { } en ? SiteClock.Wall(en) - length : from;
                return from <= startWall && startWall <= lastStart;
            })
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (match is null)
        {
            if (truncated) throw new StudioException(424, "studio_incomplete", "The studio's availability could not be read completely.");
            throw new StudioException(409, "no_trainer_available", "No trainer is free for that session at that time and location.");
        }
        return match.Staff!.Id!.Value;
    }

    private async Task<StudioBooking> PerformAppointmentBookingAsync(StudioBooking row, CancellationToken ct)
    {
        var keepClaim = false;
        try
        {
            var found = await FindAppointmentAsync(row, ct);
            if (found is null)
            {
                keepClaim = true;
                try
                {
                    var response = await _gateway.WriteAsync((site, token) => _gateway.Api.AppointmentApi.AddAppointment(
                        new AddAppointmentOperationRequest
                        {
                            SiteId = site,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = row.ClientId,
                                LocationId = row.LocationId!.Value,
                                SessionTypeId = row.SessionTypeId,
                                StaffId = row.StaffId,
                                StartDateTime = SiteClock.WallAsUtc(row.StartWall!.Value),
                                ApplyPayment = true,
                                SendEmail = false,
                                PartnerExternalId = row.Id.ToString("N"),
                            },
                        }, cancellationToken: ct), ct);
                    found = response.Appointment?.Id is { } id
                        ? new Appointment { Id = id, StartDateTime = response.Appointment.StartDateTime, Status = response.Appointment.Status }
                        : await FindAppointmentAsync(row, ct)
                          ?? throw new StudioException(424, "studio_unreadable", "The studio did not confirm the booking.");
                    keepClaim = false;
                }
                catch (StudioException ex) when (ex.Code == "studio_refused")
                {
                    keepClaim = false;
                    found = await FindAppointmentAsync(row, ct);
                    if (found is null) throw MapRefusal(ex);
                }
                catch (StudioException ex)
                {
                    // The write may have landed (connection lost, 5xx): settle it by re-reading, not by reporting a failure.
                    using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    found = await FindAppointmentAsync(row, settle.Token);
                    if (found is null)
                    {
                        if (ex is not StudioUnknownOutcomeException) { keepClaim = false; throw; }
                        throw new StudioException(409, "in_progress", "Your booking is still being confirmed with the studio; try again in a moment.");
                    }
                    keepClaim = false;
                }
            }
            return await SaveBookedAsync(row, null, null, found.Id);
        }
        catch when (!keepClaim)
        {
            await ReleaseBookingAsync(row);
            throw;
        }
    }

    /// <summary>The appointment we made (matched by the reference we sent), or one identical in type, time and client.</summary>
    private async Task<Appointment?> FindAppointmentAsync(StudioBooking row, CancellationToken ct, long? byId = null)
    {
        var day = DateOnly.FromDateTime(row.StartWall!.Value);
        var zone = await _clock.GetZoneAsync(ct);
        var (items, _) = await PageAsync<Appointment>(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((site, token) => _gateway.Api.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = site, Authorization = token, RequestClientId = row.ClientId,
                    RequestStartDate = SiteClock.DayParam(day, zone), RequestEndDate = SiteClock.DayParam(day, zone),
                    RequestLimit = limit, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        bool Live(Appointment a) => !(a.Status?.Value is "Cancelled" or "LateCancelled");
        if (byId is { } id) return items.FirstOrDefault(a => a.Id == id);
        return items.FirstOrDefault(a => Live(a) && a.PartnerExternalId == row.Id.ToString("N"))
               ?? items.FirstOrDefault(a => Live(a) && a.SessionTypeId == row.SessionTypeId && a.StartDateTime is { } s
                                            && SiteClock.Wall(s) == row.StartWall);
    }

    // ---- 4. cancel ----------------------------------------------------------------------------------------------------

    public async Task CancelAsync(string? userName, Guid bookingId, string kind, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var row = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OwnerUserId == user.Id && b.Kind == kind, ct);
        if (row is null) throw new StudioException(404, "booking_not_found", "No such booking of yours."); // same answer for someone else's id
        if (row.State == StudioStates.Cancelled) return;                                                   // asked again: still cancelled
        if (row.State == StudioStates.Claimed)
            throw new StudioException(409, "in_progress", "That booking is still being confirmed; try again in a moment.");
        var nowWall = await _clock.NowAsync(ct);
        if (row.StartWall is { } sw && sw <= nowWall)
            throw new StudioException(409, "already_started", "That booking has already started and cannot be cancelled here.");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await _db.StudioBookingCancels.AsNoTracking().FirstOrDefaultAsync(c => c.BookingId == bookingId, ct);
            if (claim is { State: StudioStates.Ready }) return;
            if (claim is null)
            {
                if (!await TryInsertCancelAsync(new StudioBookingCancel { BookingId = bookingId, ClaimedAt = _time.GetUtcNow() }, ct)) continue;
            }
            else
            {
                if (_time.GetUtcNow() - claim.ClaimedAt <= StaleClaim) { await Task.Delay(PollEvery, ct); continue; }
                if (!await TakeOverCancelAsync(claim, ct)) continue;
            }
            await PerformCancelAsync(row, ct);
            return;
        }
    }

    private async Task PerformCancelAsync(StudioBooking row, CancellationToken ct)
    {
        var keepClaim = false;
        try
        {
            async Task<bool> GoneAsync(CancellationToken token)
                => row.Kind == "class"
                    ? await FindVisitAsync(row.ClientId, row.ClassId!.Value, row.StartWall!.Value, token) is null
                    : (await FindAppointmentAsync(row, token, row.AppointmentId)) is not { } a || a.Status?.Value is "Cancelled" or "LateCancelled";

            if (!await GoneAsync(ct))
            {
                keepClaim = true;
                try
                {
                    if (row.Kind == "class" && row.State == StudioStates.Waitlisted)
                        await _gateway.WriteAsync((site, token) => _gateway.Api.ClassApi.RemoveFromWaitlist2(
                            new RemoveFromWaitlist2Request
                                { SiteId = site, Authorization = token, RequestWaitlistEntryIds = [checked((int)row.WaitlistEntryId!.Value)] },
                            cancellationToken: ct), ct);
                    else if (row.Kind == "class")
                        await _gateway.WriteAsync((site, token) => _gateway.Api.ClassApi.RemoveClientFromClass(
                            new RemoveClientFromClassOperationRequest
                            {
                                SiteId = site,
                                Authorization = token,
                                Body = new RemoveClientFromClassRequest
                                {
                                    ClientId = row.ClientId,
                                    ClassId = row.ClassId!.Value,
                                    VisitId = row.VisitId is { } v ? checked((int)v) : null,
                                    SendEmail = false,
                                },
                            }, cancellationToken: ct), ct);
                    else
                        await _gateway.WriteAsync((site, token) => _gateway.Api.AppointmentApi.UpdateAppointment(
                            new UpdateAppointmentOperationRequest
                            {
                                SiteId = site,
                                Authorization = token,
                                Body = new UpdateAppointmentRequest { AppointmentId = row.AppointmentId!.Value, Execute = "cancel", SendEmail = false },
                            }, cancellationToken: ct), ct);
                    keepClaim = false;
                }
                catch (StudioException ex) when (ex.Code == "studio_refused")
                {
                    keepClaim = false;
                    if (!await GoneAsync(ct)) throw; // refused and still booked: a real refusal; "already gone" falls through
                }
                catch (StudioException)
                {
                    using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    if (!await GoneAsync(settle.Token))
                    {
                        keepClaim = false; // provably still booked, so nothing was done: release the claim and ask to retry
                        throw new StudioException(424, "studio_unavailable", "The studio did not confirm the cancellation; please try again.");
                    }
                    keepClaim = false;
                }
            }

            var booking = await _db.StudioBookings.FirstAsync(b => b.BookingKey == row.BookingKey && b.Generation == row.Generation, CancellationToken.None);
            var cancel = await _db.StudioBookingCancels.FirstAsync(c => c.BookingId == row.Id, CancellationToken.None);
            booking.State = StudioStates.Cancelled;
            booking.Version++;
            cancel.State = StudioStates.Ready;
            cancel.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            _db.Entry(booking).State = EntityState.Detached;
            _db.Entry(cancel).State = EntityState.Detached;
        }
        catch when (!keepClaim)
        {
            await ReleaseCancelAsync(row.Id);
            throw;
        }
    }

    // ---- claim storage ----------------------------------------------------------------------------------------------

    private static BookingResult ToResult(StudioBooking b, TimeZoneInfo zone) => new(
        b.Id, b.Kind, b.State == StudioStates.Waitlisted ? "waitlisted" : b.State == StudioStates.Cancelled ? "cancelled" : "booked",
        b.ClassId, b.SessionTypeId,
        b.StartWall is { } s ? SiteClock.Format(s, zone) : null,
        b.EndWall is { } e ? SiteClock.Format(e, zone) : null,
        b.LocationId, b.StaffId);

    private async Task<StudioBooking> SaveBookedAsync(StudioBooking row, long? visitId, long? waitlistEntryId, long? appointmentId)
    {
        var tracked = await _db.StudioBookings.FirstAsync(b => b.BookingKey == row.BookingKey && b.Generation == row.Generation, CancellationToken.None);
        tracked.State = waitlistEntryId is not null ? StudioStates.Waitlisted : StudioStates.Booked;
        tracked.VisitId = visitId;
        tracked.WaitlistEntryId = waitlistEntryId;
        tracked.AppointmentId = appointmentId;
        tracked.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(tracked).State = EntityState.Detached;
        return tracked;
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        try
        {
            var tracked = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.BookingKey == row.BookingKey && b.Generation == row.Generation && b.State == StudioStates.Claimed);
            if (tracked is null) return;
            _db.StudioBookings.Remove(tracked);
            await _db.SaveChangesAsync();
            _db.Entry(tracked).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the booking claim {Key}; it expires on its own", row.BookingKey);
        }
    }

    private async Task ReleaseCancelAsync(Guid bookingId)
    {
        try
        {
            var tracked = await _db.StudioBookingCancels.FirstOrDefaultAsync(c => c.BookingId == bookingId && c.State == StudioStates.Claimed);
            if (tracked is null) return;
            _db.StudioBookingCancels.Remove(tracked);
            await _db.SaveChangesAsync();
            _db.Entry(tracked).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the cancel claim {BookingId}; it expires on its own", bookingId);
        }
    }

    private async Task<bool> TryInsertAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            _db.StudioBookings.Add(row);
            await _db.SaveChangesAsync(ct);
            _db.Entry(row).State = EntityState.Detached;
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(row).State = EntityState.Detached;
            var exists = await _db.StudioBookings.AsNoTracking()
                .AnyAsync(b => b.BookingKey == row.BookingKey && b.Generation == row.Generation, CancellationToken.None);
            if (exists) return false;
            throw;
        }
    }

    private async Task<bool> TryInsertCancelAsync(StudioBookingCancel row, CancellationToken ct)
    {
        try
        {
            _db.StudioBookingCancels.Add(row);
            await _db.SaveChangesAsync(ct);
            _db.Entry(row).State = EntityState.Detached;
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(row).State = EntityState.Detached;
            var exists = await _db.StudioBookingCancels.AsNoTracking().AnyAsync(c => c.BookingId == row.BookingId, CancellationToken.None);
            if (exists) return false;
            throw;
        }
    }

    /// <summary>A claim whose owner vanished (crash) is taken over by exactly one caller: the version check refuses the rest.</summary>
    private async Task<bool> TakeOverAsync(StudioBooking stale, CancellationToken ct)
    {
        var tracked = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.BookingKey == stale.BookingKey && b.Generation == stale.Generation && b.Version == stale.Version, ct);
        if (tracked is null) return false;
        tracked.ClaimedAt = _time.GetUtcNow();
        tracked.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
            stale.Version = tracked.Version;
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            _db.Entry(tracked).State = EntityState.Detached;
        }
    }

    private async Task<bool> TakeOverCancelAsync(StudioBookingCancel stale, CancellationToken ct)
    {
        var tracked = await _db.StudioBookingCancels.FirstOrDefaultAsync(c => c.BookingId == stale.BookingId && c.Version == stale.Version, ct);
        if (tracked is null) return false;
        tracked.ClaimedAt = _time.GetUtcNow();
        tracked.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            _db.Entry(tracked).State = EntityState.Detached;
        }
    }
}
