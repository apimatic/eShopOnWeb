using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioBookingDto(string BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, int? LocationId,
    long? StaffId, DateTimeOffset StartTime, DateTimeOffset EndTime);

/// <summary>
/// Booking and cancelling. Every write follows: claim (a row whose primary key refuses a second caller) ->
/// Mindbody call (never resent by the SDK) -> record the result. A write whose connection failed is settled
/// by re-reading Mindbody, never reported as a plain failure.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private const int PollAttempts = 20;
    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly AppIdentityDbContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioCatalog _catalog;
    private readonly StudioClientService _clients;
    private readonly StudioQueryService _query;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(AppIdentityDbContext db, MindbodyGateway gateway, StudioCatalog catalog,
        StudioClientService clients, StudioQueryService query, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _catalog = catalog;
        _clients = clients;
        _query = query;
        _logger = logger;
    }

    // ---------------------------------------------------------------- classes

    public async Task<StudioBookingDto> BookClassAsync(string userName, int? classId, FirstBookingDetails? details, bool asAdmin, CancellationToken ct)
    {
        if (classId is null)
        {
            throw new StudioException(400, "class_required", "classId is required.");
        }

        // A retried request meets the claim it left behind and gets that answer, before anything is validated
        // (the class now shows the shopper as booked, which would otherwise look like "cannot attend").
        var replay = await TryReplayAsync($"class:{userName}:{classId.Value}", ct);
        if (replay is not null)
        {
            return replay;
        }

        var facts = await _catalog.GetAsync(ct);
        var existingClient = await _clients.FindAsync(userName, ct);
        var cls = await FindClassAsync(facts, classId.Value, existingClient?.MindbodyClientId, ct);
        var times = cls is null ? null : StudioQueryService.ToTimes(facts.Zone, cls);
        if (cls is null || times is null || times.Value.Start <= DateTimeOffset.UtcNow
            || cls.IsCanceled == true || (!asAdmin && !StudioQueryService.IsAttendable(cls)))
        {
            throw new StudioException(asAdmin && cls is null ? 404 : 409, "class_not_bookable",
                asAdmin ? "That class is not in the timetable, is canceled or has already started."
                        : "That class is not one you can attend.");
        }

        var client = await _clients.GetOrCreateAsync(userName, details, ct);
        var template = new StudioBooking
        {
            ClaimKey = $"class:{userName}:{classId.Value}",
            UserName = userName,
            Kind = StudioBooking.KindClass,
            MindbodyClientId = client.MindbodyClientId,
            ClassId = classId.Value,
            LocationId = cls.Location?.Id,
            StaffId = cls.Staff?.Id,
            StartTime = times.Value.Start,
            EndTime = times.Value.End,
        };
        var claim = await ClaimAsync(template, ct);
        if (!claim.Owned)
        {
            return ToDto(claim.Row);
        }

        try
        {
            var response = await _gateway.RunAsync((token, c) => _gateway.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = client.MindbodyClientId, ClassId = classId.Value },
            }, MindbodyGateway.NoRetry, c), true, ct);
            claim.Row.VisitId = response.Visit?.Id;
            await SetStateAsync(claim.Row, StudioBooking.Booked, ct);
            return ToDto(claim.Row);
        }
        catch (MindbodyUnknownOutcomeException)
        {
            return await SettleBookingAfterFailureAsync(claim, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim, ct);
            throw;
        }
    }

    /// <summary>The answer an earlier attempt of the same request left behind, or null when this is a fresh request.</summary>
    private async Task<StudioBookingDto?> TryReplayAsync(string claimKey, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == claimKey, ct);
        if (row is null || row.State == StudioBooking.Cancelled)
        {
            return null;
        }

        var claim = await ClaimAsync(Clone(row), ct); // Booked -> not owned; in progress -> waits; unknown -> settles
        if (!claim.Owned)
        {
            return ToDto(claim.Row);
        }

        await ReleaseAsync(claim, ct); // settled as "never happened": go through the normal path
        return null;
    }

    private async Task<Class?> FindClassAsync(SiteFacts facts, int classId, string? viewingClientId, CancellationToken ct)
    {
        var today = SiteClock.Today(facts.Zone);
        var page = await _query.FetchClassesAsync(facts.Zone, today, today.AddDays(92), viewingClientId, [classId], 2, ct);
        return page.Items.FirstOrDefault(c => c.Id == classId);
    }

    // ----------------------------------------------------------- appointments

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, int? sessionTypeId, int? locationId, string? startTime,
        long? staffId, FirstBookingDetails? details, CancellationToken ct)
    {
        if (sessionTypeId is null || locationId is null || string.IsNullOrWhiteSpace(startTime))
        {
            throw new StudioException(400, "booking_details_required", "sessionTypeId, locationId and startTime are required.");
        }

        var facts = await _catalog.GetAsync(ct);
        var type = _catalog.RequireAppointmentSessionType(facts, sessionTypeId.Value);
        StudioCatalog.RequireLocation(facts, locationId.Value);
        if (type.DefaultLengthMinutes is not > 0)
        {
            throw new StudioException(422, "session_length_unknown", "This session type has no set length and cannot be booked here.");
        }

        var (start, wall) = ParseStart(facts.Zone, startTime!);
        if (start <= DateTimeOffset.UtcNow)
        {
            throw new StudioException(400, "start_in_past", "startTime must be in the future.");
        }

        var replay = await TryReplayAsync($"appt:{userName}:{sessionTypeId.Value}:{locationId.Value}:{start.UtcTicks}", ct);
        if (replay is not null)
        {
            return replay;
        }

        // 1. the start must be on the session type's start-time grid ...
        var grid = await _gateway.RunAsync((token, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId.Value],
            }, cancellationToken: c), false, ct);
        var onGrid = grid.SessionTypeActiveSessionTimes?
            .Where(t => t.SessionTypeId == sessionTypeId.Value)
            .SelectMany(t => t.ActiveSessionTimes ?? [])
            .Select(StudioQueryService.ParseTimeOfDay)
            .Any(t => t is not null && t.Value.Hour == wall.Hour && t.Value.Minute == wall.Minute) == true;
        if (!onGrid)
        {
            throw new StudioException(422, "not_a_session_time", "That is not a time a session of this type can start.");
        }

        // 2. ... and a trainer must be free then.
        var items = await _gateway.ReadPagesAsync(
            (token, limit, offset, c) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId.Value],
                RequestLocationIds = [locationId.Value],
                RequestStartDate = SiteClock.DateStart(facts.Zone, wall.Date),
                RequestEndDate = SiteClock.DateStart(facts.Zone, wall.Date),
                RequestIncludeResourceAvailability = type.ResourceRequired ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Availabilities, r => r.PaginationResponse, 10, ct);
        if (!items.IsComplete)
        {
            throw new StudioException(503, "availability_incomplete", "The studio's availability could not be read completely. Try again.", 10);
        }

        var free = items.Items.FirstOrDefault(a =>
            a.StartDateTime is not null
            && a.Location?.Id == locationId.Value
            && (staffId is null || a.Staff?.Id == staffId)
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime
            && a.Staff?.Id is not null);
        if (free is null)
        {
            throw new StudioException(409, "no_trainer_free", "No trainer is free at that time.");
        }

        IReadOnlyList<int>? resourceIds = null;
        if (type.ResourceRequired)
        {
            var resource = free.ResourceAvailabilities?.FirstOrDefault(r =>
                r.ResourceId is not null && (r.StartDateTime is null || r.StartDateTime.Value.DateTime <= wall));
            if (resource is null)
            {
                throw new StudioException(409, "no_resource_free", "No room or resource is free at that time.");
            }

            resourceIds = [resource.ResourceId!.Value];
        }

        var client = await _clients.GetOrCreateAsync(userName, details, ct);
        var end = SiteClock.ToSite(facts.Zone, start.AddMinutes(type.DefaultLengthMinutes.Value));
        var template = new StudioBooking
        {
            ClaimKey = $"appt:{userName}:{sessionTypeId.Value}:{locationId.Value}:{start.UtcTicks}",
            UserName = userName,
            Kind = StudioBooking.KindAppointment,
            MindbodyClientId = client.MindbodyClientId,
            SessionTypeId = sessionTypeId.Value,
            LocationId = locationId.Value,
            StaffId = free.Staff!.Id,
            StartTime = start,
            EndTime = end,
        };
        var claim = await ClaimAsync(template, ct);
        if (!claim.Owned)
        {
            return ToDto(claim.Row);
        }

        try
        {
            var response = await _gateway.RunAsync((token, c) => _gateway.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = client.MindbodyClientId,
                    LocationId = locationId.Value,
                    SessionTypeId = sessionTypeId.Value,
                    StaffId = free.Staff!.Id,
                    StartDateTime = start,
                    ResourceIds = resourceIds,
                },
            }, MindbodyGateway.NoRetry, c), true, ct);
            claim.Row.AppointmentId = response.Appointment?.Id;
            await SetStateAsync(claim.Row, StudioBooking.Booked, ct);
            return ToDto(claim.Row);
        }
        catch (MindbodyUnknownOutcomeException)
        {
            return await SettleBookingAfterFailureAsync(claim, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim, ct);
            throw;
        }
    }

    /// <summary>A time with an offset is an instant; one without is the studio's wall clock.</summary>
    private static (DateTimeOffset Start, DateTime Wall) ParseStart(TimeZoneInfo zone, string text)
    {
        text = text.Trim();
        if (HasOffset.IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            var site = SiteClock.ToSite(zone, instant);
            return (site, site.DateTime);
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            var site = SiteClock.FromSiteLocal(zone, local)
                ?? throw new StudioException(400, "invalid_start_time", "That local time does not exist (daylight saving change).");
            return (site, local);
        }

        throw new StudioException(400, "invalid_start_time", "startTime must be an ISO-8601 date-time with its UTC offset.");
    }

    // ----------------------------------------------------------------- cancel

    public async Task<StudioBookingDto> CancelAsync(string userName, string kind, string bookingId, CancellationToken ct)
    {
        string? claimKey = (await _db.StudioBookings.AsNoTracking()
            .Where(b => b.BookingId == bookingId && b.UserName == userName && b.Kind == kind)
            .Select(b => b.ClaimKey).FirstOrDefaultAsync(ct));
        if (claimKey is null)
        {
            throw new StudioException(404, "booking_not_found", "There is no such booking of yours.");
        }

        for (int attempt = 0; attempt < PollAttempts; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstAsync(b => b.ClaimKey == claimKey, ct);
            switch (row.State)
            {
                case StudioBooking.Cancelled:
                    return ToDto(row); // a retried DELETE is harmless

                case StudioBooking.Booked:
                    row.State = StudioBooking.Cancelling; // the claim: the version token refuses a second canceller
                    row.Version++;
                    row.UpdatedUtc = DateTimeOffset.UtcNow;
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        continue;
                    }

                    return await CancelAtMindbodyAsync(row, ct);

                default:
                    bool stale = DateTimeOffset.UtcNow - row.UpdatedUtc > StaleAfter;
                    if (row.State is StudioBooking.Unknown or StudioBooking.UnknownCancel || stale)
                    {
                        if (!await SettleAsync(row, ct))
                        {
                            throw new StudioException(503, "outcome_unknown", "The studio system could not be asked about this booking. Try again shortly.", 5);
                        }

                        continue;
                    }

                    await Task.Delay(500, ct);
                    continue;
            }
        }

        throw new StudioException(409, "booking_in_progress", "This booking is being changed. Try again in a moment.", 3);
    }

    private async Task<StudioBookingDto> CancelAtMindbodyAsync(StudioBooking row, CancellationToken ct)
    {
        try
        {
            if (row.Kind == StudioBooking.KindClass)
            {
                await _gateway.RunAsync((token, c) => _gateway.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId },
                }, MindbodyGateway.NoRetry, c), true, ct);
            }
            else
            {
                await _gateway.RunAsync((token, c) => _gateway.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = row.AppointmentId ?? throw new StudioException(409, "appointment_id_unknown", "This booking cannot be canceled automatically; ask the studio."), Execute = "cancel" },
                }, MindbodyGateway.NoRetry, c), true, ct);
            }

            await SetStateAsync(row, StudioBooking.Cancelled, ct);
            return ToDto(row);
        }
        catch (MindbodyUnknownOutcomeException)
        {
            if (await SettleAsync(row, ct))
            {
                if (row.State == StudioBooking.Cancelled)
                {
                    return ToDto(row);
                }

                throw new StudioException(502, "studio_unavailable", "The studio system did not answer. The booking is still in place; try again.", 3);
            }

            await SetStateAsync(row, StudioBooking.UnknownCancel, ct);
            throw new StudioException(503, "outcome_unknown", "The studio system did not answer; the booking may or may not be canceled. Try again shortly.", 5);
        }
        catch (StudioException)
        {
            if (row.State == StudioBooking.Cancelling)
            {
                await SetStateAsync(row, StudioBooking.Booked, ct); // refused: the booking stands
            }

            throw;
        }
    }

    // ---------------------------------------------------------------- claims

    private record Claim(StudioBooking Row, bool Owned, bool Reclaimed);

    private async Task<Claim> ClaimAsync(StudioBooking template, CancellationToken ct)
    {
        for (int attempt = 0; attempt < PollAttempts; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == template.ClaimKey, ct);
            if (row is null)
            {
                _db.StudioBookings.Add(template);
                try
                {
                    await _db.SaveChangesAsync(ct); // the claim: the primary key refuses a second one
                    return new Claim(template, true, false);
                }
                catch (DbUpdateException)
                {
                    template = Clone(template);
                    continue; // somebody claimed first; look at what they left
                }
            }

            switch (row.State)
            {
                case StudioBooking.Booked:
                    return new Claim(row, false, false); // the earlier success, returned again

                case StudioBooking.Cancelled:
                    row.State = StudioBooking.Pending;
                    row.StartTime = template.StartTime;
                    row.EndTime = template.EndTime;
                    row.StaffId = template.StaffId;
                    row.LocationId = template.LocationId;
                    row.MindbodyClientId = template.MindbodyClientId;
                    row.VisitId = null;
                    row.AppointmentId = null;
                    row.Version++;
                    row.UpdatedUtc = DateTimeOffset.UtcNow;
                    try
                    {
                        await _db.SaveChangesAsync(ct); // re-claim; the version token refuses a second taker
                        return new Claim(row, true, true);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        continue;
                    }

                default:
                    bool stale = DateTimeOffset.UtcNow - row.UpdatedUtc > StaleAfter;
                    if (row.State is StudioBooking.Unknown or StudioBooking.UnknownCancel || stale)
                    {
                        if (!await SettleAsync(row, ct))
                        {
                            throw new StudioException(503, "outcome_unknown", "The studio system could not be asked about an earlier attempt. Try again shortly.", 5);
                        }

                        continue;
                    }

                    await Task.Delay(500, ct);
                    continue;
            }
        }

        throw new StudioException(409, "booking_in_progress", "This booking is being processed. Try again in a moment.", 3);
    }

    private static StudioBooking Clone(StudioBooking b) => new()
    {
        ClaimKey = b.ClaimKey, UserName = b.UserName, Kind = b.Kind, MindbodyClientId = b.MindbodyClientId, ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId, LocationId = b.LocationId, StaffId = b.StaffId, StartTime = b.StartTime, EndTime = b.EndTime,
    };

    private async Task ReleaseAsync(Claim claim, CancellationToken ct)
    {
        if (claim.Reclaimed)
        {
            await SetStateAsync(claim.Row, StudioBooking.Cancelled, ct);
        }
        else
        {
            _db.StudioBookings.Remove(claim.Row);
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task<StudioBookingDto> SettleBookingAfterFailureAsync(Claim claim, CancellationToken ct)
    {
        if (await SettleAsync(claim.Row, ct))
        {
            if (claim.Row.State == StudioBooking.Booked)
            {
                return ToDto(claim.Row);
            }

            // confirmed absent: nothing was booked, the claim is free again
            await ReleaseAfterSettleAsync(claim, ct);
            throw new StudioException(502, "studio_unavailable", "The studio system did not answer. Nothing was booked; try again.", 3);
        }

        await SetStateAsync(claim.Row, StudioBooking.Unknown, ct);
        throw new StudioException(503, "outcome_unknown", "The studio system did not answer; the booking may or may not exist. Try again shortly.", 5);
    }

    private async Task ReleaseAfterSettleAsync(Claim claim, CancellationToken ct)
    {
        // SettleAsync left the row in state Cancelled; a brand-new row is removed so the key is fully free.
        if (claim.Reclaimed)
        {
            return;
        }

        _db.StudioBookings.Remove(claim.Row);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Re-reads Mindbody to decide what a write that may have landed did, and records it. False when
    /// Mindbody could not be asked or the answer was incomplete (the outcome stays unknown).
    /// </summary>
    private async Task<bool> SettleAsync(StudioBooking row, CancellationToken ct)
    {
        bool? present;
        try
        {
            present = row.Kind == StudioBooking.KindClass ? await ClassVisitPresentAsync(row, ct) : await AppointmentPresentAsync(row, ct);
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not settle booking {BookingId}", row.BookingId);
            return false;
        }

        if (present is null)
        {
            return false;
        }

        // booking intent: present -> booked, absent -> nothing happened. cancel intent: present -> still booked, absent -> canceled.
        await SetStateAsync(row, present == true ? StudioBooking.Booked : StudioBooking.Cancelled, ct);
        return true;
    }

    private async Task<bool?> ClassVisitPresentAsync(StudioBooking row, CancellationToken ct)
    {
        var facts = await _catalog.GetAsync(ct);
        var day = TimeZoneInfo.ConvertTime(row.StartTime, facts.Zone).Date;
        var visits = await _gateway.RunAsync((token, c) => _gateway.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = SiteClock.DateStart(facts.Zone, day),
            RequestEndDate = SiteClock.DateStart(facts.Zone, day),
            RequestIncludeWaitlistEntries = true,
            RequestLimit = 200,
        }, cancellationToken: c), false, ct, settling: true);
        if (visits.PaginationResponse?.TotalResults > (visits.Visits?.Count ?? 0))
        {
            return null; // incomplete: never conclude "not found" from a partial read
        }

        var visit = visits.Visits?.FirstOrDefault(v => v.ClassId == row.ClassId && v.LateCancelled != true);
        if (visit is not null)
        {
            row.VisitId = visit.Id;
        }

        return visit is not null;
    }

    private async Task<bool?> AppointmentPresentAsync(StudioBooking row, CancellationToken ct)
    {
        var facts = await _catalog.GetAsync(ct);
        var day = TimeZoneInfo.ConvertTime(row.StartTime, facts.Zone).Date;
        var found = await _gateway.RunAsync((token, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClientId = row.MindbodyClientId,
            RequestStartDate = SiteClock.DateStart(facts.Zone, day),
            RequestEndDate = SiteClock.DateStart(facts.Zone, day),
            RequestLimit = 200,
        }, cancellationToken: c), false, ct, settling: true);
        if (found.PaginationResponse?.TotalResults > (found.Appointments?.Count ?? 0))
        {
            return null;
        }

        var wall = TimeZoneInfo.ConvertTime(row.StartTime, facts.Zone).DateTime;
        var match = found.Appointments?.FirstOrDefault(a =>
            a.Status != Status.Cancelled && a.Status != Status.LateCancelled
            && (row.AppointmentId is not null
                ? a.Id == row.AppointmentId
                : a.SessionTypeId == row.SessionTypeId && a.LocationId == row.LocationId && a.StartDateTime?.DateTime == wall));
        if (match is not null)
        {
            row.AppointmentId = match.Id;
        }

        return match is not null;
    }

    private async Task SetStateAsync(StudioBooking row, string state, CancellationToken ct)
    {
        row.State = state;
        row.Version++;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingDto ToDto(StudioBooking b) =>
        new(b.BookingId, b.Kind, b.State == StudioBooking.Cancelled ? "cancelled" : "booked", b.ClassId, b.SessionTypeId,
            b.LocationId, b.StaffId, b.StartTime, b.EndTime);
}
