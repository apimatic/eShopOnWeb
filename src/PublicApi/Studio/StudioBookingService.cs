using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record StudioBookingDto(string Kind, long BookingId, int? ClassId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public sealed record BookingOutcome(StudioBookingDto Booking, bool Created);

/// <summary>
/// Books and cancels. Every write follows one order: claim (a row whose primary key refuses a second claim),
/// then the Mindbody call, then record the result. A write whose outcome is unknown is settled by reading the
/// client's schedule before answering.
/// </summary>
public sealed class StudioBookingService
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly AppIdentityDbContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioReference _reference;
    private readonly StudioScheduleService _schedule;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(AppIdentityDbContext db, MindbodyGateway gateway, SiteClock clock, StudioReference reference,
        StudioScheduleService schedule, StudioClientService clients, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _clock = clock;
        _reference = reference;
        _schedule = schedule;
        _clients = clients;
        _logger = logger;
    }

    private sealed record Item(long BookingId, int? ClassId, DateTimeOffset? Start, DateTimeOffset? End);

    // ---------------------------------------------------------------- classes

    /// <param name="admin">A front-desk booking: any class in the timetable that is still to come, whoever it is open to.</param>
    public async Task<BookingOutcome> BookClassAsync(StudioShopper owner, int classId, StudioClientDetails? details, bool admin, CancellationToken ct)
    {
        var key = $"{owner.Id}|class|{classId}";
        if (await TryReplayAsync(key, ct) is { } replay) return new BookingOutcome(replay, false);

        var site = await _clock.GetAsync(ct);
        var cls = await _schedule.FindClassAsync(classId, null, ct)
                  ?? throw StudioException.NotFound($"Class {classId} is not in the studio's timetable.");
        CheckClass(cls, site, admin);

        var link = await _clients.EnsureClientAsync(owner, details, ct);
        var clientId = link.MindbodyClientId!;

        if (!admin)
        {
            // The same offer the class list makes, now as this client sees it.
            var asClient = await _schedule.FindClassAsync(classId, clientId, ct)
                           ?? throw StudioException.NotFound($"Class {classId} is not in the studio's timetable.");
            CheckClass(asClient, site, admin: false);
            cls = asClient;
        }

        var start = cls.StartDateTime;
        var end = cls.EndDateTime;

        return await ExecuteAsync(key, ClassKind, owner.Id, clientId,
            send: async token =>
            {
                var r = await _gateway.CallAsync("AddClientToClass", t => _gateway.Client.ClassApi.AddClientToClass(
                    new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = t,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                    }, MindbodyGateway.NoRetry, ct), ct);
                var visitId = r.Visit?.Id;
                if (visitId is null) throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);
                return new Item(visitId.Value, classId, start, end);
            },
            find: () => FindClassVisitAsync(clientId, classId, start, end, ct),
            classId, start, end, ct);
    }

    private static void CheckClass(Class cls, SiteTime site, bool admin)
    {
        string? why;
        if (admin)
        {
            why = cls.IsCanceled == true ? "The class is cancelled."
                : cls.StartDateTime is not { } s || s <= site.Now ? "The class has already started."
                : null;
        }
        else
        {
            why = StudioScheduleService.WhyNotAttendable(cls, site.Now);
        }
        if (why is not null) throw StudioException.Unprocessable(why);
    }

    private async Task<Item?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(clientId, start, end, ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && v.LateCancelled != true && !IsCancelled(v));
        return visit is null ? null : new Item(visit.Id!.Value, classId, visit.StartDateTime ?? start, visit.EndDateTime ?? end);
    }

    // ----------------------------------------------------------- appointments

    public async Task<BookingOutcome> BookAppointmentAsync(StudioShopper owner, int sessionTypeId, int locationId, long staffId,
        DateTimeOffset startTime, StudioClientDetails? details, CancellationToken ct)
    {
        var key = $"{owner.Id}|appointment|{sessionTypeId}|{locationId}|{staffId}|{startTime.UtcTicks}";
        if (await TryReplayAsync(key, ct) is { } replay) return new BookingOutcome(replay, false);

        var site = await _clock.GetAsync(ct);
        if (startTime <= site.Now) throw StudioException.Unprocessable("That time has already passed.");

        var type = await _reference.GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var locations = await _reference.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != locationId)) throw StudioException.NotFound($"Location {locationId} is not one of the studio's locations.");

        // Only a time the studio offers for this session type, location and trainer can be booked.
        var day = site.DateOf(startTime);
        var (offers, complete) = await MindbodyGateway.PageAllAsync<Availability>((offset, limit) =>
            _gateway.CallAsync("GetBookableItems", async token =>
            {
                var r = await _gateway.Client.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLocationIds = [locationId],
                    RequestStaffIds = [staffId],
                    RequestStartDate = site.StartOfDay(day),
                    RequestEndDate = site.StartOfDay(day),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
            }, ct), 10);

        var offered = offers.Any(a => a.Staff?.Id == staffId && a.Location?.Id == locationId && Covers(a, startTime, site));
        if (!offered)
        {
            if (!complete) throw new StudioException(503, "The studio's availability could not be read completely. Please try again.");
            throw StudioException.Unprocessable("That session time is not offered for this trainer and location.");
        }

        var clientLink = await _clients.EnsureClientAsync(owner, details, ct);
        var clientId = clientLink.MindbodyClientId!;
        var sentStart = site.ToSite(startTime);
        var expectedEnd = type.DefaultTimeLength is { } m ? sentStart.AddMinutes(m) : (DateTimeOffset?)null;

        return await ExecuteAsync(key, AppointmentKind, owner.Id, clientId,
            send: async token =>
            {
                var r = await _gateway.CallAsync("AddAppointment", t => _gateway.Client.AppointmentApi.AddAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = t,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = locationId,
                            SessionTypeId = sessionTypeId,
                            StaffId = staffId,
                            StartDateTime = sentStart,
                        },
                    }, MindbodyGateway.NoRetry, ct), ct);
                var id = r.Appointment?.Id;
                if (id is null) throw new StudioException(502, "The studio did not confirm the booking.", outcomeUnknown: true);
                return new Item(id.Value, null, r.Appointment!.StartDateTime ?? sentStart, r.Appointment.EndDateTime ?? expectedEnd);
            },
            find: () => FindAppointmentAsync(clientId, staffId, startTime, expectedEnd, ct),
            null, sentStart, expectedEnd, ct);
    }

    /// <summary>Availability times are the site's local times; read them as wall-clock times in the site zone.</summary>
    private static bool Covers(Availability a, DateTimeOffset start, SiteTime site)
    {
        if (a.StartDateTime is not { } s) return false;
        var from = site.Attach(s.DateTime);
        var lastStartWall = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
        var to = lastStartWall is { } w ? site.Attach(w) : null;
        return from is not null && to is not null && from <= start && start <= to;
    }

    private async Task<Item?> FindAppointmentAsync(string clientId, long staffId, DateTimeOffset start, DateTimeOffset? end, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(clientId, start, end, ct);
        var visit = visits.FirstOrDefault(v => v.AppointmentId is not null && v.StaffId == staffId && v.StartDateTime == start
                                               && v.LateCancelled != true && !IsCancelled(v));
        return visit is null ? null : new Item(visit.AppointmentId!.Value, null, visit.StartDateTime, visit.EndDateTime ?? end);
    }

    // ------------------------------------------------------------- cancelling

    /// <summary>Cancels a booking the user owns. Cancelling again is a success.</summary>
    public async Task CancelAsync(string kind, long bookingId, string userId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var booking = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.BookingId == bookingId, ct);
            // Someone else's booking looks the same as no booking.
            if (booking is null || booking.OwnerUserId != userId) throw StudioException.NotFound($"Booking {bookingId} was not found.");
            if (booking.Cancelled) return;

            _db.StudioCancelClaims.Add(new StudioCancelClaim { Kind = kind, BookingId = bookingId });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                if (await SettleCancelAsync(booking, ct)) return;
                continue;
            }

            try
            {
                await SendCancelAsync(booking, ct);
            }
            catch (StudioException ex) when (!ex.OutcomeUnknown)
            {
                await ReleaseCancelClaimAsync(kind, bookingId);
                throw;
            }
            catch (StudioException ex)
            {
                // Unknown outcome: read the schedule before answering.
                Item? still;
                try
                {
                    still = await FindBookingAsync(booking, ct);
                }
                catch (StudioException)
                {
                    throw ex; // unsettled: the claim stays, the next attempt settles it
                }
                if (still is not null)
                {
                    await ReleaseCancelClaimAsync(kind, bookingId);
                    throw;
                }
            }

            await MarkCancelledAsync(booking, ct);
            return;
        }
        throw StudioException.Conflict("The booking is being cancelled. Please try again in a moment.");
    }

    private async Task SendCancelAsync(StudioBooking booking, CancellationToken ct)
    {
        if (booking.Kind == ClassKind)
        {
            await _gateway.CallAsync("RemoveClientFromClass", t => _gateway.Client.ClassApi.RemoveClientFromClass(
                new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = booking.MindbodyClientId,
                        VisitId = checked((int)booking.BookingId),
                    },
                }, MindbodyGateway.NoRetry, ct), ct);
        }
        else
        {
            await _gateway.CallAsync("UpdateAppointment", t => _gateway.Client.AppointmentApi.UpdateAppointment(
                new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = booking.BookingId, Execute = "cancel" },
                }, MindbodyGateway.NoRetry, ct), ct);
        }
    }

    /// <summary>Another request holds the cancel claim: wait for it, else read the schedule. True when the booking is cancelled.</summary>
    private async Task<bool> SettleCancelAsync(StudioBooking booking, CancellationToken ct)
    {
        for (var i = 0; i < 16; i++)
        {
            var b = await _db.StudioBookings.AsNoTracking().FirstAsync(x => x.Kind == booking.Kind && x.BookingId == booking.BookingId, ct);
            if (b.Cancelled) return true;
            await Task.Delay(500, ct);
        }

        var claim = await _db.StudioCancelClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == booking.Kind && c.BookingId == booking.BookingId, ct);
        if (claim is null) return false; // released meanwhile; try again

        if (await FindBookingAsync(booking, ct) is null)
        {
            await MarkCancelledAsync(booking, ct);
            return true;
        }
        if (DateTime.UtcNow - claim.CreatedUtc > StaleClaim)
        {
            await ReleaseCancelClaimAsync(booking.Kind, booking.BookingId); // the cancelling request is gone and the booking stands
            return false;
        }
        throw StudioException.Conflict("The booking is being cancelled. Please try again in a moment.");
    }

    private Task<Item?> FindBookingAsync(StudioBooking b, CancellationToken ct) => b.Kind == ClassKind
        ? FindClassVisitAsync(b.MindbodyClientId, b.ClassId!.Value, b.StartTime, b.EndTime, ct)
        : FindAppointmentByIdAsync(b, ct);

    private async Task<Item?> FindAppointmentByIdAsync(StudioBooking b, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(b.MindbodyClientId, b.StartTime, b.EndTime, ct);
        var v = visits.FirstOrDefault(x => x.AppointmentId == b.BookingId && x.LateCancelled != true && !IsCancelled(x));
        return v is null ? null : new Item(b.BookingId, null, v.StartDateTime, v.EndDateTime);
    }

    private async Task MarkCancelledAsync(StudioBooking booking, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstAsync(b => b.Kind == booking.Kind && b.BookingId == booking.BookingId, ct);
        row.Cancelled = true;
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == row.ClaimKey, ct);
        if (claim is not null) _db.StudioBookingClaims.Remove(claim); // the same place can be booked again
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    private async Task ReleaseCancelClaimAsync(string kind, long bookingId)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioCancelClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.BookingId == bookingId);
        if (claim is null) return;
        _db.StudioCancelClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }

    // ------------------------------------------------- claim, call, record

    private async Task<BookingOutcome> ExecuteAsync(string key, string kind, string ownerId, string clientId,
        Func<string, Task<Item>> send, Func<Task<Item?>> find, int? classId, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // The claim: the key refuses a second claim before Mindbody is called.
            _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = key });
            var claimed = true;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                claimed = false;
            }

            if (claimed)
            {
                Item item;
                try
                {
                    item = await send(string.Empty);
                }
                catch (StudioException ex) when (!ex.OutcomeUnknown)
                {
                    await ReleaseClaimAsync(key); // Mindbody refused: nothing was booked
                    throw;
                }
                catch (StudioException ex)
                {
                    Item? found;
                    try
                    {
                        found = await find();
                    }
                    catch (StudioException)
                    {
                        throw ex; // unsettled: the claim stays pending and the next attempt settles it
                    }
                    if (found is null)
                    {
                        await ReleaseClaimAsync(key); // confirmed: not booked
                        throw;
                    }
                    item = found;
                }
                return new BookingOutcome(await RecordAsync(key, kind, ownerId, clientId, item, classId, start, end, ct), true);
            }

            var existing = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing is null) continue; // released meanwhile
            if (await TryReplayAsync(key, ct) is { } replay) return new BookingOutcome(replay, false);

            // Another request is placing this booking. Wait for it; else read the schedule.
            for (var i = 0; i < 16; i++)
            {
                await Task.Delay(500, ct);
                if (await TryReplayAsync(key, ct) is { } done) return new BookingOutcome(done, false);
                if (!await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c => c.Key == key, ct)) break;
            }
            if (!await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c => c.Key == key, ct)) continue;

            var already = await find();
            if (already is not null)
                return new BookingOutcome(await RecordAsync(key, kind, ownerId, clientId, already, classId, start, end, ct), false);
            if (DateTime.UtcNow - existing.CreatedUtc > StaleClaim)
            {
                await ReleaseClaimAsync(key); // the placing request is gone and nothing was booked
                continue;
            }
            throw StudioException.Conflict("This booking is being placed. Please try again in a moment.");
        }
        throw StudioException.Conflict("This booking is being placed. Please try again in a moment.");
    }

    private async Task<StudioBookingDto?> TryReplayAsync(string key, CancellationToken ct)
    {
        var claim = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key && c.Completed, ct);
        if (claim?.BookingId is null) return null;
        var b = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(x => x.ClaimKey == key && x.BookingId == claim.BookingId && !x.Cancelled, ct);
        return b is null ? null : ToDto(b);
    }

    private async Task<StudioBookingDto> RecordAsync(string key, string kind, string ownerId, string clientId, Item item,
        int? classId, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var booking = new StudioBooking
        {
            Kind = kind,
            BookingId = item.BookingId,
            OwnerUserId = ownerId,
            ClaimKey = key,
            MindbodyClientId = clientId,
            ClassId = item.ClassId ?? classId,
            StartTime = item.Start ?? start,
            EndTime = item.End ?? end,
        };
        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.BookingId == item.BookingId, ct);
        if (existing is null) _db.StudioBookings.Add(booking);
        else booking = existing;

        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null) _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = key, Completed = true, BookingId = item.BookingId });
        else
        {
            claim.Completed = true;
            claim.BookingId = item.BookingId;
        }
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        return ToDto(booking);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key && !c.Completed);
        if (claim is null) return;
        _db.StudioBookingClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }

    private static StudioBookingDto ToDto(StudioBooking b) => new(b.Kind, b.BookingId, b.ClassId, b.StartTime, b.EndTime);

    // ------------------------------------------------------------- schedule

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.AppointmentStatus is { } s && (s.Value == "Cancelled" || s.Value == "LateCancelled");

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTimeOffset? around, DateTimeOffset? end, CancellationToken ct)
    {
        var site = await _clock.GetAsync(ct);
        var from = site.StartOfDay(site.DateOf(around ?? site.Now).AddDays(-1));
        var to = site.StartOfDay(site.DateOf(end ?? around ?? site.Now).AddDays(2));
        var (visits, complete) = await MindbodyGateway.PageAllAsync<VisitWithWaitlistInfo>((offset, limit) =>
            _gateway.CallAsync("GetClientSchedule", async token =>
            {
                var r = await _gateway.Client.ClientApi.GetClientSchedule(new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = from,
                    RequestEndDate = to,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits, r.PaginationResponse?.TotalResults);
            }, ct), 10);

        // A partial read can never prove that a booking is absent.
        if (!complete) throw new StudioException(503, "The client's schedule could not be read completely. Please try again.");
        // visit times are the site's wall-clock times without an offset
        return visits.Select(v => v with { StartDateTime = site.FromWall(v.StartDateTime), EndDateTime = site.FromWall(v.EndDateTime) }).ToList();
    }
}
