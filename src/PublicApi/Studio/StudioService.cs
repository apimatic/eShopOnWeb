using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioService
{
    private const int MaxSpanDays = 31;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;
    private readonly StudioDirectory _directory;
    private readonly StudioClientResolver _clients;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, SiteClock clock, StudioDirectory directory, StudioClientResolver clients,
        CatalogContext db, ILogger<StudioService> logger)
    {
        _gw = gw;
        _clock = clock;
        _directory = directory;
        _clients = clients;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- classes

    public async Task<StudioClassList> ListClassesAsync(string? fromText, string? toText, CancellationToken ct)
    {
        var from = ParseDay(fromText, "from");
        var to = ParseDay(toText, "to");
        var zone = await _clock.ZoneAsync(ct);
        var start = from ?? SiteClock.TodayAt(zone);
        var end = to ?? start.AddDays(7);
        CheckRange(start, end);

        var (classes, total, truncated) = await FetchClassesAsync(start, end, null, staff: false, hideCanceled: true, schedulingWindow: true, ct);
        var now = DateTimeOffset.UtcNow;

        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            var cs = SiteClock.FromSdk(c.StartDateTime.Value, zone);
            var ce = SiteClock.FromSdk(c.EndDateTime.Value, zone);
            var day = DateOnly.FromDateTime(cs.DateTime);
            if (day < start || day > end) continue;
            if (!Attendable(c, cs, now)) continue;
            var spots = c.MaxCapacity is null ? (int?)null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0));
            list.Add(new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, cs, ce, c.Location?.Id, c.Location?.Name,
                c.Staff?.DisplayName ?? c.Staff?.Name, spots, c.IsWaitlistAvailable == true));
        }

        list.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new StudioClassList(start, end, list.Count, truncated, list);
    }

    /// <summary>A class a shopper can attend: public, not cancelled, not started, and with a place or a waitlist.</summary>
    private static bool Attendable(Class c, DateTimeOffset start, DateTimeOffset now)
    {
        if (c.IsCanceled == true || c.Active == false) return false;
        if (start <= now) return false;
        var full = c.MaxCapacity is not null && (c.TotalBooked ?? 0) >= c.MaxCapacity;
        return !full || c.IsWaitlistAvailable == true;
    }

    private Task<(List<Class> Items, int? Total, bool Truncated)> FetchClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? ids, bool staff, bool hideCanceled, bool schedulingWindow, CancellationToken ct)
    {
        // The provider compares dates only and the SDK may shift a date across midnight: ask for a day either side
        // and let the caller filter on the site-local date.
        return StudioPaging.ReadAll(
            (offset, limit) => _gw.Staff((token, t) => _gw.Client.ClassApi.GetClasses(ClassRequest(token, offset, limit), cancellationToken: t), ct),
            r => r.Classes, r => r.PaginationResponse?.TotalResults);

        GetClassesOperationRequest ClassRequest(string token, int offset, int limit) => new()
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestStartDateTime = SiteClock.Day(from.AddDays(-1)),
            RequestEndDateTime = SiteClock.DayEnd(to.AddDays(1)),
            RequestHideCanceledClasses = hideCanceled,
            RequestSchedulingWindow = schedulingWindow,
            RequestClassIds = ids,
            RequestOffset = offset,
            RequestLimit = limit,
        };
    }

    private static DateOnly? ParseDay(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)) return day;
        throw new StudioException(400, "invalid_date", $"'{name}' must be a date like 2026-12-07.");
    }

    private static void CheckRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new StudioException(400, "invalid_range", "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSpanDays)
            throw new StudioException(400, "range_too_long", $"The range may span at most {MaxSpanDays} days.");
    }

    // ---------------------------------------------------------------- session times

    public async Task<StudioSlotList> ListSlotsAsync(int? sessionTypeId, string? fromText, string? toText, CancellationToken ct)
    {
        var from = ParseDay(fromText, "from");
        var to = ParseDay(toText, "to");
        if (sessionTypeId is null) throw new StudioException(400, "session_type_required", "sessionTypeId is required.");
        if (from is null || to is null) throw new StudioException(400, "range_required", "'from' and 'to' dates are required.");
        CheckRange(from.Value, to.Value);

        var zone = await _clock.ZoneAsync(ct);
        var type = await RequireSessionTypeAsync(sessionTypeId.Value, ct);
        var times = await ActiveTimesAsync(type.Id!.Value, ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? type.StaffTimeLength ?? 60);
        var now = DateTimeOffset.UtcNow;

        var slots = new List<StudioSlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var local = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                if (zone.IsInvalidTime(local)) continue;
                var s = SiteClock.AtLocal(local, zone);
                if (s <= now) continue;
                slots.Add(new StudioSlotDto(s, s.Add(length)));
            }
        }

        return new StudioSlotList(type.Id.Value, type.Name, from.Value, to.Value, slots);
    }

    private async Task<SessionType> RequireSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _directory.SessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == id)
            ?? throw new StudioException(404, "unknown_session_type", $"Session type {id} is not one the studio offers for booking.");
    }

    /// <summary>Times of day a session of this type can start, regardless of which trainer is free.</summary>
    private async Task<List<TimeSpan>> ActiveTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var (flat, _, _) = await StudioPaging.ReadAll(
            (offset, limit) => _gw.Staff((token, t) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.ActiveSessionTimes, _ => null);

        var strings = flat;
        var parsed = new SortedSet<TimeSpan>();
        foreach (var s in strings)
        {
            if (TimeSpan.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                parsed.Add(ts);
            else if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
                parsed.Add(dt.TimeOfDay);
        }

        return parsed.ToList();
    }

    // ---------------------------------------------------------------- booking

    public async Task<StudioBookingDto> BookClassAsync(string username, int? classId, bool joinWaitlist, StudioProfile? profile, CancellationToken ct)
    {
        if (classId is null) throw new StudioException(400, "class_required", "classId is required.");
        var clientId = await _clients.EnsureAsync(username, profile, ct);
        return await BookClassForClientAsync(username, clientId, classId.Value, joinWaitlist, admin: false, ct);
    }

    public async Task<StudioBookingDto> AdminBookClassAsync(string? shopperUsername, string? clientId, int? classId, bool joinWaitlist, CancellationToken ct)
    {
        if (classId is null) throw new StudioException(400, "class_required", "classId is required.");
        string owner;
        string client;
        if (!string.IsNullOrWhiteSpace(shopperUsername))
        {
            owner = shopperUsername.Trim();
            client = await _clients.FindAsync(owner, ct)
                ?? throw new StudioException(422, "shopper_not_a_client", $"Shopper '{owner}' has no studio profile yet; they must make their first booking themselves.");
        }
        else if (!string.IsNullOrWhiteSpace(clientId))
        {
            client = clientId.Trim();
            owner = "mb:" + client;
        }
        else
        {
            throw new StudioException(400, "shopper_required", "shopperUsername is required.");
        }

        return await BookClassForClientAsync(owner, client, classId.Value, joinWaitlist, admin: true, ct);
    }

    private Task<StudioBookingDto> BookClassForClientAsync(string owner, string clientId, int classId, bool joinWaitlist, bool admin, CancellationToken ct)
        => RunClaimedAsync(owner, StudioBooking.ClassKind, classId.ToString(), clientId, async () =>
        {
            var zone = await _clock.ZoneAsync(ct);
            var today = SiteClock.TodayAt(zone);
            var (found, _, _) = await FetchClassesAsync(today.AddDays(-1), today.AddDays(admin ? 365 : 60), new[] { classId },
                staff: admin, hideCanceled: false, schedulingWindow: !admin, ct);
            var cls = found.FirstOrDefault(c => c.Id == classId)
                ?? throw new StudioException(404, "class_not_found", $"Class {classId} is not in the timetable.");
            var start = SiteClock.FromSdk(cls.StartDateTime ?? throw new StudioException(404, "class_not_found", "The class has no start time."), zone);
            var end = SiteClock.FromSdk(cls.EndDateTime ?? cls.StartDateTime.Value, zone);

            if (cls.IsCanceled == true) throw new StudioException(409, "class_cancelled", "That class has been cancelled.");
            if (!admin)
            {
                if (cls.Active == false) throw new StudioException(404, "class_not_found", $"Class {classId} is not offered for booking.");
                if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "class_started", "That class has already started.");
            }

            // Already holding a place (an earlier request, the other route, a client that was booked in the studio):
            // that is the outcome the caller wants.
            var held = await FindClassVisitAsync(clientId, classId, start, zone, ct);
            if (held is not null) return ToDto(held, cls, zone, "booked");

            var full = cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity;
            var waitlist = false;
            if (full)
            {
                if (joinWaitlist && cls.IsWaitlistAvailable == true) waitlist = true;
                else
                    throw new StudioException(409, "class_full",
                        cls.IsWaitlistAvailable == true ? "That class is full; set joinWaitlist to join the waitlist." : "That class is full.");
            }

            AddClientToClassVisit? visit;
            try
            {
                var response = await _gw.Staff((token, t) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        Waitlist = waitlist ? true : null,
                        SendEmail = false,
                    },
                }, cancellationToken: t), ct);
                visit = response.Visit;
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                // The write may have landed: settle it by reading the client's schedule before answering.
                var landed = await SettleClassAsync(clientId, classId, start, zone, ex);
                return ToDto(landed, cls, zone, landed.WaitlistInfo is not null ? "waitlisted" : "booked");
            }
            catch (StudioException ex) when (ex.Code == "provider_refused")
            {
                // Refused because the place already exists (another instance won): re-read and adopt it.
                var landed = await FindClassVisitAsync(clientId, classId, start, zone, ct);
                if (landed is null) throw;
                return ToDto(landed, cls, zone, "booked");
            }

            if (visit?.WaitlistEntryId is not null)
                return new StudioBookingDto(visit.WaitlistEntryId.Value, StudioBooking.ClassKind, "waitlisted", classId,
                    null, cls.ClassDescription?.Name, start, end, cls.Location?.Id);
            if (visit?.Id is null)
                throw new StudioException(502, "provider_unreadable", "The studio system gave no booking reference.") { OutcomeUnknown = true, KeepClaim = true };

            return new StudioBookingDto(visit.Id.Value, StudioBooking.ClassKind, "booked", classId, null,
                cls.ClassDescription?.Name, start, end, cls.Location?.Id);
        }, ct);

    private StudioBookingDto ToDto(VisitWithWaitlistInfo v, Class cls, TimeZoneInfo zone, string status)
    {
        var s = v.StartDateTime is null ? (DateTimeOffset?)null : SiteClock.FromSdk(v.StartDateTime.Value, zone);
        var e = v.EndDateTime is null ? (DateTimeOffset?)null : SiteClock.FromSdk(v.EndDateTime.Value, zone);
        return new StudioBookingDto(v.Id ?? 0, StudioBooking.ClassKind, status, cls.Id, null, cls.ClassDescription?.Name,
            s ?? SiteClock.FromSdk(cls.StartDateTime ?? DateTimeOffset.UtcNow, zone), e, cls.Location?.Id);
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (visits, _, _) = await ScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && !IsAppointment(v) && v.LateCancelled != true && v.Id is not null);
    }

    private async Task<VisitWithWaitlistInfo> SettleClassAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone, StudioException original)
    {
        try
        {
            var landed = await FindClassVisitAsync(clientId, classId, start, zone, CancellationToken.None);
            if (landed is not null) return landed;
        }
        catch (StudioException)
        {
            // could not read either: the outcome stays unknown
            throw new StudioException(503, "outcome_unknown", "The booking may or may not have been made; repeat the request to find out.", original) { KeepClaim = true, OutcomeUnknown = true };
        }

        // Nothing found after a failed write: it did not land. Report the outage, release the claim.
        throw new StudioException(503, original.Code, original.Message, original);
    }

    /// <summary>The provider reports 0, not null, as the appointment id of a class visit.</summary>
    private static bool IsAppointment(VisitWithWaitlistInfo v) => v.AppointmentId is > 0;

    private Task<(List<VisitWithWaitlistInfo> Items, int? Total, bool Truncated)> ScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
        => StudioPaging.ReadAll(
            (offset, limit) => _gw.Staff((token, t) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.Day(from),
                RequestEndDate = SiteClock.DayEnd(to),
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.Visits, r => r.PaginationResponse?.TotalResults, maxPages: 10);

    public async Task<StudioBookingDto> BookAppointmentAsync(string username, int? sessionTypeId, int? locationId, DateTimeOffset? startTime,
        long? staffId, StudioProfile? profile, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "session_type_required", "sessionTypeId is required.");
        if (locationId is null) throw new StudioException(400, "location_required", "locationId is required.");
        if (startTime is null) throw new StudioException(400, "start_required", "startTime is required.");

        var zone = await _clock.ZoneAsync(ct);
        var type = await RequireSessionTypeAsync(sessionTypeId.Value, ct);
        var locations = await _directory.LocationsAsync(ct);
        if (!locations.Any(l => l.Id == locationId))
            throw new StudioException(404, "unknown_location", $"Location {locationId} is not one of the studio's locations.");

        var start = SiteClock.ToSite(startTime.Value, zone);
        if (start <= DateTimeOffset.UtcNow) throw new StudioException(409, "time_in_past", "That time has already passed.");
        var grid = await ActiveTimesAsync(type.Id!.Value, ct);
        if (!grid.Contains(start.TimeOfDay))
            throw new StudioException(422, "not_a_session_time", "startTime is not a time a session of that type can start; list them with /api/studio/slots.");
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength ?? type.StaffTimeLength ?? 60);

        var clientId = await _clients.EnsureAsync(username, profile, ct);
        var target = $"{type.Id}:{start.UtcDateTime:yyyyMMddHHmm}";

        return await RunClaimedAsync(username, StudioBooking.AppointmentKind, target, clientId, async () =>
        {
            var held = await FindAppointmentVisitAsync(clientId, start, zone, ct);
            if (held is not null) return AppointmentDto(held.AppointmentId!.Value, type, start, start.Add(length), locationId);

            var staff = await PickTrainerAsync(type.Id.Value, locationId.Value, start, staffId, zone, ct);
            try
            {
                var response = await _gw.Staff((token, t) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId.Value,
                        SessionTypeId = type.Id,
                        StaffId = staff,
                        SendEmail = false,
                        // The provider reads an offset-bearing time as an instant of its own zone and refuses the
                        // slot; it wants the studio's wall-clock time without an offset. The SDK's DateTimeOffset
                        // members always carry one, so the two times go through the request's extension bag.
                        AdditionalProperties = LocalTimes(start, start.Add(length)),
                    },
                }, cancellationToken: t), ct);

                var id = response.Appointment?.Id
                    ?? throw new StudioException(502, "provider_unreadable", "The studio system gave no booking reference.") { OutcomeUnknown = true, KeepClaim = true };
                return AppointmentDto((int)id, type, start, start.Add(length), locationId);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown && !ex.KeepClaim)
            {
                try
                {
                    var landed = await FindAppointmentVisitAsync(clientId, start, zone, CancellationToken.None);
                    if (landed is not null) return AppointmentDto(landed.AppointmentId!.Value, type, start, start.Add(length), locationId);
                }
                catch (StudioException)
                {
                    throw new StudioException(503, "outcome_unknown", "The booking may or may not have been made; repeat the request to find out.", ex) { KeepClaim = true, OutcomeUnknown = true };
                }

                throw new StudioException(503, ex.Code, ex.Message, ex);
            }
            catch (StudioException ex) when (ex.Code == "provider_refused")
            {
                var landed = await FindAppointmentVisitAsync(clientId, start, zone, ct);
                if (landed is null) throw;
                return AppointmentDto(landed.AppointmentId!.Value, type, start, start.Add(length), locationId);
            }
        }, ct);
    }

    private static AdditionalProperties LocalTimes(DateTimeOffset start, DateTimeOffset end)
    {
        var bag = new AdditionalProperties();
        bag.Set("StartDateTime", start.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        bag.Set("EndDateTime", end.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        return bag;
    }

    private static StudioBookingDto AppointmentDto(int id, SessionType type, DateTimeOffset start, DateTimeOffset end, int? locationId)
        => new(id, StudioBooking.AppointmentKind, "booked", null, type.Id, type.Name, start, end, locationId);

    private async Task<VisitWithWaitlistInfo?> FindAppointmentVisitAsync(string clientId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (visits, _, _) = await ScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => IsAppointment(v) && v.LateCancelled != true && v.StartDateTime is not null
            && SiteClock.FromSdk(v.StartDateTime.Value, zone) == start
            && (v.AppointmentStatus is null || !v.AppointmentStatus.Is("Cancelled")));
    }

    /// <summary>The trainer who can take the session at that start: the one asked for, else the lowest id that is free.</summary>
    private async Task<long> PickTrainerAsync(int sessionTypeId, int locationId, DateTimeOffset start, long? wanted, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _, truncated) = await StudioPaging.ReadAll(
            (offset, limit) => _gw.Staff((token, t) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = SiteClock.Day(day),
                RequestEndDate = SiteClock.DayEnd(day),
                RequestIgnoreDefaultSessionLength = true,
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.Availabilities, r => r.PaginationResponse?.TotalResults, maxPages: 10);

        var free = items
            .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null)
            .Where(a =>
            {
                var from = SiteClock.FromSdk(a.StartDateTime!.Value, zone);
                var last = SiteClock.FromSdk(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone);
                return from <= start && start <= last;
            })
            .Select(a => a.Staff!.Id!.Value)
            .Where(id => wanted is null || id == wanted)
            .OrderBy(id => id)
            .ToList();

        if (free.Count > 0) return free[0];
        if (truncated) throw new StudioException(503, "availability_incomplete", "Trainer availability could not be read in full; try again.");
        throw new StudioException(409, "no_trainer_available", wanted is null
            ? "No trainer is free at that time."
            : $"Trainer {wanted} is not free at that time.");
    }

    // ---------------------------------------------------------------- claims

    /// <summary>
    /// claim → work → record the result on the claim. The claim row (primary key user+kind+target) is inserted before
    /// the provider is called; a second request for it waits and answers with the first one's recorded result.
    /// </summary>
    private async Task<StudioBookingDto> RunClaimedAsync(string owner, string kind, string target, string clientId,
        Func<Task<StudioBookingDto>> work, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var lostClaims = 0;
        for (;;)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == owner && b.Kind == kind && b.TargetKey == target, ct);

            if (row is null)
            {
                row = new StudioBooking { Username = owner, Kind = kind, TargetKey = target, ClientId = clientId };
                _db.StudioBookings.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ++lostClaims <= 5)
                {
                    continue; // the second caller: the store refused the claim, read the first caller's row
                }

                return await ExecuteAsync(row, work);
            }

            if (row.State == StudioBooking.Booked && row.ResultJson is not null)
                return JsonSerializer.Deserialize<StudioBookingDto>(row.ResultJson)!;

            var rearm = row.State == StudioBooking.Cancelled
                || (DateTime.UtcNow - row.UpdatedUtc > StaleClaim && row.State != StudioBooking.Booked)
                || (row.State == StudioBooking.Booked && row.ResultJson is null);
            if (rearm)
            {
                row.State = StudioBooking.Booking;
                row.ClientId = clientId;
                row.MindbodyBookingId = null;
                row.ResultJson = null;
                row.UpdatedUtc = DateTime.UtcNow;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    continue;
                }

                return await ExecuteAsync(row, work);
            }

            if (DateTime.UtcNow - started > MaxWait)
                throw new StudioException(409, "in_progress", "An identical request is still being processed; try again shortly.");
            await Task.Delay(250, ct);
        }
    }

    private async Task<StudioBookingDto> ExecuteAsync(StudioBooking row, Func<Task<StudioBookingDto>> work)
    {
        try
        {
            var dto = await work();
            row.State = StudioBooking.Booked;
            row.MindbodyBookingId = dto.BookingId;
            row.StartUtc = dto.StartTime?.UtcDateTime;
            row.ResultJson = JsonSerializer.Serialize(dto);
            row.UpdatedUtc = DateTime.UtcNow;
            row.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio {Kind} booking {BookingId} recorded for {User}", row.Kind, dto.BookingId, row.Username);
            return dto;
        }
        catch (StudioException ex) when (ex.KeepClaim)
        {
            throw; // unsettled: the claim stays and is taken over later, after re-reading the provider
        }
        catch
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var stub = new StudioBooking { Username = row.Username, Kind = row.Kind, TargetKey = row.TargetKey, Version = row.Version };
            _db.StudioBookings.Attach(stub);
            _db.StudioBookings.Remove(stub);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the booking claim {Kind}/{Target}", row.Kind, row.TargetKey);
        }
    }

    // ---------------------------------------------------------------- cancel

    public async Task<StudioCancelDto> CancelAsync(string username, string kind, long bookingId, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var zone = await _clock.ZoneAsync(ct);
        for (;;)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.Username == username && b.Kind == kind && b.MindbodyBookingId == bookingId, ct)
                ?? await AdoptAsync(username, kind, bookingId, zone, ct);

            // Not the caller's booking, or no such booking: the same answer either way.
            if (row is null) throw new StudioException(404, "booking_not_found", $"You have no booking {bookingId}.");

            if (row.State == StudioBooking.Cancelled) return new StudioCancelDto(bookingId, kind, "cancelled");

            if (row.State == StudioBooking.Cancelling || row.State == StudioBooking.Booking)
            {
                if (DateTime.UtcNow - started > MaxWait)
                    throw new StudioException(409, "in_progress", "That booking is being changed; try again shortly.");
                await Task.Delay(250, ct);
                continue;
            }

            // state Booked: claim the cancel with a version-checked update
            var previousVersion = row.Version;
            row.State = StudioBooking.Cancelling;
            row.UpdatedUtc = DateTime.UtcNow;
            row.Version++;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }

            try
            {
                if (row.StartUtc is not null && row.StartUtc <= DateTime.UtcNow)
                    throw new StudioException(409, "already_started", "That booking has already started and can no longer be cancelled.");

                var dto = JsonSerializer.Deserialize<StudioBookingDto>(row.ResultJson ?? "{}");
                if (kind == StudioBooking.ClassKind) await CancelClassAsync(row, dto, ct);
                else await CancelAppointmentAsync(row, bookingId, ct);

                row.State = StudioBooking.Cancelled;
                row.UpdatedUtc = DateTime.UtcNow;
                row.Version++;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Studio {Kind} booking {BookingId} cancelled for {User}", kind, bookingId, username);
                return new StudioCancelDto(bookingId, kind, "cancelled");
            }
            catch (StudioException ex) when (ex.KeepClaim)
            {
                throw;
            }
            catch
            {
                await RevertAsync(row);
                throw;
            }
        }
    }

    private async Task RevertAsync(StudioBooking row)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var current = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.Username == row.Username && b.Kind == row.Kind && b.TargetKey == row.TargetKey, CancellationToken.None);
            if (current is { State: StudioBooking.Cancelling })
            {
                current.State = StudioBooking.Booked;
                current.UpdatedUtc = DateTime.UtcNow;
                current.Version++;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not revert the cancel claim {Kind}/{Target}", row.Kind, row.TargetKey);
        }
    }

    private async Task CancelClassAsync(StudioBooking row, StudioBookingDto? dto, CancellationToken ct)
    {
        var clientId = row.ClientId ?? throw new StudioException(404, "booking_not_found", "The booking has no studio client.");
        var classId = dto?.ClassId ?? int.Parse(row.TargetKey);
        if (dto?.Status == "waitlisted")
        {
            await _gw.Staff((token, t) => _gw.Client.ClassApi.RemoveFromWaitlist2(new RemoveFromWaitlist2Request
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestWaitlistEntryIds = new[] { (int)row.MindbodyBookingId!.Value },
            }, cancellationToken: t), ct);
            return;
        }

        try
        {
            await _gw.Staff((token, t) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId,
                    VisitId = (int?)row.MindbodyBookingId,
                    SendEmail = false,
                },
            }, cancellationToken: t), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Code is "provider_refused" or "not_found")
        {
            // The connection failed, or the provider says there is nothing to remove: read the schedule.
            var zone = await _clock.ZoneAsync(CancellationToken.None);
            var start = row.StartUtc is null ? SiteClock.TodayAt(zone) : DateOnly.FromDateTime(SiteClock.ToSite(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc.Value, DateTimeKind.Utc)), zone).DateTime);
            List<VisitWithWaitlistInfo> visits;
            try
            {
                (visits, _, _) = await ScheduleAsync(clientId, start.AddDays(-1), start.AddDays(1), CancellationToken.None);
            }
            catch (StudioException)
            {
                throw new StudioException(503, "outcome_unknown", "The cancellation may or may not have happened; repeat the request to find out.", ex) { KeepClaim = true, OutcomeUnknown = true };
            }

            if (visits.Any(v => v.Id == row.MindbodyBookingId && v.LateCancelled != true)) throw;
            // gone from the schedule: the cancellation is done
        }
    }

    private async Task CancelAppointmentAsync(StudioBooking row, long appointmentId, CancellationToken ct)
    {
        try
        {
            await _gw.Staff((token, t) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
            }, cancellationToken: t), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Code is "provider_refused")
        {
            Appointment? current;
            try
            {
                var response = await _gw.Staff((token, t) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestAppointmentIds = new[] { (int)appointmentId },
                }, cancellationToken: t), CancellationToken.None);
                current = response.Appointments?.FirstOrDefault(a => a.Id == appointmentId);
            }
            catch (StudioException)
            {
                throw new StudioException(503, "outcome_unknown", "The cancellation may or may not have happened; repeat the request to find out.", ex) { KeepClaim = true, OutcomeUnknown = true };
            }

            // A cancelled appointment disappears from the provider; a lingering one must show a cancelled status.
            if (current is not null && !(current.Status is not null && (current.Status.Is("Cancelled") || current.Status.Is("LateCancelled")))) throw;
        }
    }

    /// <summary>A booking made outside this app's records (or before a restart of the store): adopt it if it is the caller's.</summary>
    private async Task<StudioBooking?> AdoptAsync(string username, string kind, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        var clientId = await _clients.FindAsync(username, ct);
        if (clientId is null) return null;

        var today = SiteClock.TodayAt(zone);
        var (visits, _, _) = await ScheduleAsync(clientId, today.AddDays(-1), today.AddDays(90), ct);
        var visit = kind == StudioBooking.ClassKind
            ? visits.FirstOrDefault(v => v.Id == bookingId && !IsAppointment(v))
            : visits.FirstOrDefault(v => v.AppointmentId == bookingId);
        if (visit is null) return null;

        var key = kind == StudioBooking.ClassKind ? (visit.ClassId?.ToString() ?? $"visit-{bookingId}") : $"appointment-{bookingId}";
        var start = visit.StartDateTime is null ? (DateTimeOffset?)null : SiteClock.FromSdk(visit.StartDateTime.Value, zone);
        var dto = new StudioBookingDto(bookingId, kind, "booked", visit.ClassId, null, visit.Name, start,
            visit.EndDateTime is null ? null : SiteClock.FromSdk(visit.EndDateTime.Value, zone), visit.LocationId);
        var row = new StudioBooking
        {
            Username = username, Kind = kind, TargetKey = key, ClientId = clientId, State = StudioBooking.Booked,
            MindbodyBookingId = bookingId, StartUtc = start?.UtcDateTime, ResultJson = JsonSerializer.Serialize(dto),
        };
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == username && b.Kind == kind && b.TargetKey == key, ct);
        }
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, truncated) = await StudioPaging.ReadAll(
            (offset, limit) => _gw.Staff((token, t) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestOffset = offset,
                RequestLimit = limit,
            }, cancellationToken: t), ct),
            r => r.StaffMembers, r => r.PaginationResponse?.TotalResults, maxPages: 50);

        var list = staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active != false,
            s.ClassTeacher, s.AppointmentInstructor, s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City,
            s.State, s.PostalCode, s.Country)).ToList();
        return new StudioTrainerList(total ?? list.Count, truncated, list);
    }
}
