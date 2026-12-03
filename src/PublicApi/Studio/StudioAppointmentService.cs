using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioSlotDto
{
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class StudioSlotListDto
{
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
    public string? NextFrom { get; set; }
    /// <summary>Slots are the times a session may start; whether a trainer is free then is checked when booking.</summary>
    public string Note { get; set; } = "times a session can start; a trainer being free is checked when you book";
}

public class StudioAppointmentService
{
    private const int MaxSlots = 5000;
    private const int PageSize = 100;

    private readonly StudioMindbody _mb;
    private readonly StudioClientService _clients;
    private readonly StudioClaims _claims;
    private readonly ILogger<StudioAppointmentService> _logger;

    public StudioAppointmentService(StudioMindbody mb, StudioClientService clients, StudioClaims claims,
        ILogger<StudioAppointmentService> logger)
    {
        _mb = mb;
        _clients = clients;
        _claims = claims;
        _logger = logger;
    }

    private async Task<SessionType> AppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _mb.SessionTypesAsync(ct);
        var t = types.FirstOrDefault(x => x.Id == sessionTypeId && x.Type is { } k && k.Is("Appointment"));
        return t ?? throw StudioException.NotFound($"{sessionTypeId} is not a session type the studio offers online");
    }

    private static int LengthMinutes(SessionType t) => t.DefaultTimeLength is > 0 ? t.DefaultTimeLength.Value : 60;

    // ---- slots ---------------------------------------------------------------------------------

    public async Task<StudioSlotListDto> SlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (from > to) throw StudioException.BadRequest("from must not be after to");
        var type = await AppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _mb.ZoneAsync(ct);

        var times = new SortedSet<TimeOnly>();
        var offset = 0;
        for (var call = 0; call < 20; call++)
        {
            var o = offset;
            var r = await _mb.ReadAsync((tok, t) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
                new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLimit = PageSize, RequestOffset = o,
                }, cancellationToken: t), ct);

            // the per-type list is complete on the first page; otherwise walk the pages
            var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
            foreach (var s in perType ?? r.ActiveSessionTimes ?? [])
                if (TryTime(s, out var tod)) times.Add(tod);
            if (perType is not null) break;

            var count = r.ActiveSessionTimes?.Count ?? 0;
            offset += PageSize;
            if (count < PageSize || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }

        var result = new StudioSlotListDto { SessionTypeId = sessionTypeId };
        var length = TimeSpan.FromMinutes(LengthMinutes(type));
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                if (result.Slots.Count >= MaxSlots)
                {
                    result.Truncated = true;
                    result.NextFrom = day.ToString("yyyy-MM-dd");
                    return result;
                }
                var wall = day.ToDateTime(tod);
                var start = StudioMindbody.FromSiteWallClock(new DateTimeOffset(wall, TimeSpan.Zero), zone);
                result.Slots.Add(new StudioSlotDto
                {
                    StartTime = StudioMindbody.Iso(start),
                    EndTime = StudioMindbody.Iso(start + length),
                });
            }
        }
        return result;
    }

    private static bool TryTime(string? s, out TimeOnly t)
    {
        t = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out t)) return true;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) { t = TimeOnly.FromDateTime(dt); return true; }
        return false;
    }

    // ---- book ----------------------------------------------------------------------------------

    public async Task<StudioBookingDto> BookAsync(string buyerId, int sessionTypeId, DateTimeOffset startTime, long? staffId,
        int? locationId, StudioProfile? profile, CancellationToken ct)
    {
        var type = await AppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _mb.ZoneAsync(ct);
        var start = TimeZoneInfo.ConvertTime(startTime, zone);
        var length = TimeSpan.FromMinutes(LengthMinutes(type));
        var key = $"appt:{buyerId}:{sessionTypeId}:{startTime.UtcDateTime:yyyyMMddTHHmm}Z";

        Availability? slot = null;
        if (await _claims.GetAsync(key, ct) is null)
        {
            slot = await FindSlotAsync(sessionTypeId, start, length, staffId, locationId, zone, ct);
            if (slot is null && await _claims.GetAsync(key, ct) is null)
                throw StudioException.Conflict("no trainer is free for that session at that time");
        }

        var link = await _clients.FindOrCreateAsync(buyerId, profile, ct);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (slot is not null && await _claims.TryClaimAsync(key, buyerId, "appt", ct))
                return await BookClaimedAsync(key, link, sessionTypeId, slot, start, length, zone, ct);

            if (slot is null || await _claims.GetAsync(key, ct) is not null)
            {
                var settled = await _claims.AwaitSettledAsync(key, ct);
                if (settled?.MindbodyBookingId is { } id)
                {
                    // the first request recorded which trainer and location it was given
                    var parts = (settled.ResultJson ?? "").Split(',');
                    long? doneStaff = parts.Length == 2 && long.TryParse(parts[0], out var st) ? st : staffId;
                    int? doneLocation = parts.Length == 2 && int.TryParse(parts[1], out var lo) ? lo : locationId;
                    return new StudioBookingDto
                    {
                        BookingId = id, SessionTypeId = sessionTypeId, ClientId = link.MindbodyClientId,
                        StaffId = doneStaff, LocationId = doneLocation,
                        StartTime = StudioMindbody.Iso(start), EndTime = StudioMindbody.Iso(start + length),
                    };
                }
            }
            if (slot is null)
            {
                slot = await FindSlotAsync(sessionTypeId, start, length, staffId, locationId, zone, ct)
                    ?? throw StudioException.Conflict("no trainer is free for that session at that time");
            }
        }
        throw StudioException.Conflict("the same booking is still in progress; it has not failed, ask again shortly");
    }

    private async Task<Availability?> FindSlotAsync(int sessionTypeId, DateTimeOffset start, TimeSpan length, long? staffId,
        int? locationId, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var offset = 0;
        for (var page = 0; page < 5; page++)
        {
            var o = offset;
            var r = await _mb.ReadAsync((tok, t) => _mb.Client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestStartDate = StudioMindbody.DateParam(day, zone),
                    RequestEndDate = StudioMindbody.DateParam(day, zone),
                    RequestLimit = PageSize, RequestOffset = o,
                }, cancellationToken: t), ct);
            foreach (var a in r.Availabilities ?? [])
            {
                if (a.StartDateTime is null || a.Staff?.Id is null) continue;
                if (staffId is not null && a.Staff.Id != staffId) continue;
                if (locationId is not null && a.Location?.Id != locationId) continue;
                var from = StudioMindbody.FromSiteWallClock(a.StartDateTime.Value, zone);
                var until = StudioMindbody.FromSiteWallClock(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone);
                if (from <= start && start + length <= until && a.Location?.Id is not null) return a;
            }
            var count = r.Availabilities?.Count ?? 0;
            offset += PageSize;
            if (count < PageSize) return null;
        }
        throw new StudioException(503, "could not check the trainers' availability; try again");
    }

    private async Task<StudioBookingDto> BookClaimedAsync(string key, StudioClientLink link, int sessionTypeId, Availability slot,
        DateTimeOffset start, TimeSpan length, TimeZoneInfo zone, CancellationToken ct)
    {
        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location!.Id!.Value;
        var reference = StudioClaims.Hash(key);
        AddAppointmentResponse response;
        try
        {
            response = await _mb.CallRawAsync((tok, t) => _mb.Client.AppointmentApi.AddAppointment(
                new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        LocationId = locationId,
                        ClientId = link.MindbodyClientId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        StartDateTime = StudioMindbody.ToSiteWallClockLabelledUtc(start, zone),
                        PartnerExternalId = reference,
                    },
                }, cancellationToken: t), ct);
        }
        catch (Exception ex) when (ex is ApiException || StudioMindbody.IsAmbiguous(ex))
        {
            if (!StudioMindbody.IsAmbiguous(ex))
            {
                await _claims.ReleaseAsync(key);
                throw _mb.Translate(ex);
            }
            var (found, read) = await FindAppointmentAsync(link, sessionTypeId, staffId, start, reference, zone);
            if (found is { } id)
            {
                await _claims.CompleteAsync(key, id, $"{staffId},{locationId}");
                return Dto(id, link, sessionTypeId, staffId, locationId, start, length);
            }
            if (read)
            {
                await _claims.ReleaseAsync(key);
                throw _mb.Translate(ex);
            }
            await _claims.MarkUnknownAsync(key);
            throw StudioException.Conflict("the booking may have gone through and is being checked; ask again shortly");
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            await _claims.ReleaseAsync(key);
            throw _mb.Translate(ex);
        }
        catch
        {
            await _claims.ReleaseAsync(key);
            throw;
        }

        var appointmentId = response.Appointment?.Id;
        if (appointmentId is null)
        {
            await _claims.ReleaseAsync(key);
            throw new StudioException(502, "the studio did not return the booking");
        }
        await _claims.CompleteAsync(key, appointmentId, $"{staffId},{locationId}");
        _logger.LogInformation("Booked appointment {AppointmentId}", appointmentId);
        return Dto(appointmentId.Value, link, sessionTypeId, staffId, locationId, start, length);
    }

    private static StudioBookingDto Dto(long id, StudioClientLink link, int sessionTypeId, long staffId, int locationId,
        DateTimeOffset start, TimeSpan length) => new()
    {
        BookingId = id, SessionTypeId = sessionTypeId, StaffId = staffId, LocationId = locationId, ClientId = link.MindbodyClientId,
        StartTime = StudioMindbody.Iso(start), EndTime = StudioMindbody.Iso(start + length),
    };

    private async Task<(long? Id, bool Read)> FindAppointmentAsync(StudioClientLink link, int sessionTypeId, long staffId,
        DateTimeOffset start, string reference, TimeZoneInfo zone)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var day = DateOnly.FromDateTime(start.DateTime);
            var r = await _mb.ReadAsync((tok, t) => _mb.Client.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok, RequestClientId = link.MindbodyClientId,
                    RequestStartDate = StudioMindbody.DateParam(day, zone), RequestEndDate = StudioMindbody.DateParam(day, zone),
                }, cancellationToken: t), cts.Token);
            var hit = r.Appointments?.FirstOrDefault(a => !IsCancelled(a) &&
                (a.PartnerExternalId == reference ||
                 (a.SessionTypeId == sessionTypeId && a.StaffId == staffId && a.StartDateTime is { } s
                  && StudioMindbody.FromSiteWallClock(s, zone) == start)));
            return (hit?.Id, true);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return (null, false);
        }
    }

    private static bool IsCancelled(Appointment a) => a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));

    // ---- cancel --------------------------------------------------------------------------------

    public async Task CancelAsync(string buyerId, long bookingId, CancellationToken ct)
    {
        var key = $"cancel-appt:{buyerId}:{bookingId}";
        var done = await _claims.GetAsync(key, ct);
        if (done is not null)
        {
            if (done.State != StudioBookingClaim.Done) await _claims.AwaitSettledAsync(key, ct);
            return;
        }

        var link = await _clients.RequireLinkAsync(buyerId, ct);
        var appt = await FindOwnAsync(link, bookingId, ct)
            ?? throw StudioException.NotFound("no such appointment booking for this shopper");
        if (IsCancelled(appt)) return;

        if (!await _claims.TryClaimAsync(key, buyerId, "cancel-appt", ct))
        {
            if (await _claims.AwaitSettledAsync(key, ct) is not null) return;
            if (!await _claims.TryClaimAsync(key, buyerId, "cancel-appt", ct))
                throw StudioException.Conflict("the same cancellation is still in progress; it has not failed, ask again shortly");
        }

        try
        {
            await _mb.CallRawAsync((tok, t) => _mb.Client.AppointmentApi.UpdateAppointment(
                new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: t), ct);
        }
        catch (Exception ex) when (StudioMindbody.IsAmbiguous(ex))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var again = await FindOwnAsync(link, bookingId, cts.Token);
                if (again is null || IsCancelled(again))
                {
                    await _claims.CompleteAsync(key, bookingId, null);
                    await _claims.ReleaseByBookingAsync(buyerId, "appt", bookingId);
                    return;
                }
                await _claims.ReleaseAsync(key);
            }
            catch (Exception) { await _claims.MarkUnknownAsync(key); throw StudioException.Conflict("the cancellation is being checked; ask again shortly"); }
            throw _mb.Translate(ex);
        }
        catch (Exception ex)
        {
            await _claims.ReleaseAsync(key);
            throw _mb.Translate(ex);
        }

        await _claims.CompleteAsync(key, bookingId, null);
        await _claims.ReleaseByBookingAsync(buyerId, "appt", bookingId);
    }

    private async Task<Appointment?> FindOwnAsync(StudioClientLink link, long bookingId, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        var r = await _mb.ReadAsync((tok, t) => _mb.Client.AppointmentApi.GetStaffAppointments(
            new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = tok, RequestClientId = link.MindbodyClientId,
                RequestStartDate = StudioMindbody.DateParam(today.AddDays(-1), zone),
                RequestEndDate = StudioMindbody.DateParam(today.AddDays(366), zone),
                RequestLimit = 1000,
            }, cancellationToken: t), ct);
        return r.Appointments?.FirstOrDefault(a => a.Id == bookingId && a.ClientId == link.MindbodyClientId);
    }
}
