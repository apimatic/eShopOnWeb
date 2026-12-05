using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public partial class StudioService
{
    private const int HorizonDays = 365;

    // ---- studio reads used to validate and to settle ----------------------------------------------

    private async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        var (classes, partial) = await ReadAll<Class>(async (limit, offset) =>
        {
            var r = await Call(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                RequestClassIds = [classId],
                RequestStartDateTime = DateParam(today.AddDays(-1)),
                RequestEndDateTime = DateParam(today.AddDays(HorizonDays)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, ct), ct);
            return (r.Classes, r.PaginationResponse);
        }, ct);
        var found = classes.FirstOrDefault(c => c.Id == classId);
        if (found is null && partial)
        {
            throw new StudioException(503, "The class could not be verified right now.");
        }

        return found;
    }

    private async Task<List<Visit>> ClientVisitsAsync(string clientId, DateTime from, DateTime to, CancellationToken ct)
    {
        var (visits, partial) = await ReadAll<Visit>(async (limit, offset) =>
        {
            var r = await Call(t => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = DateParam(from),
                RequestEndDate = DateParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, ct), ct);
            return (r.Visits, r.PaginationResponse);
        }, ct);
        if (partial)
        {
            throw new StudioException(503, "The booking could not be verified right now.");
        }

        return visits;
    }

    private async Task<List<Appointment>> ClientAppointmentsAsync(string clientId, DateTime from, DateTime to, CancellationToken ct)
    {
        var (items, partial) = await ReadAll<Appointment>(async (limit, offset) =>
        {
            var r = await Call(t => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = DateParam(from),
                RequestEndDate = DateParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, ct), ct);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        if (partial)
        {
            throw new StudioException(503, "The booking could not be verified right now.");
        }

        return items;
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is not null && (a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled);

    // ---- class bookings ---------------------------------------------------------------------------

    public Task<StudioBookingResponse> BookClassAsync(string user, ClassBookingRequestBody body, CancellationToken caller) =>
        BookClassCoreAsync(user, body.ClassId, body, adminForUser: false, caller);

    public async Task<StudioBookingResponse> AdminBookClassAsync(AdminClassBookingRequestBody body, CancellationToken caller)
    {
        if (string.IsNullOrWhiteSpace(body.UserName))
        {
            throw new StudioException(400, "'userName' is required.");
        }

        return await BookClassCoreAsync(body.UserName!.Trim(), body.ClassId, new StudioProfile(), adminForUser: true, caller);
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(
        string user, int? classId, StudioProfile profile, bool adminForUser, CancellationToken caller)
    {
        if (classId is null)
        {
            throw new StudioException(400, "'classId' is required.");
        }

        using var cts = Begin(caller);
        var ct = cts.Token;
        var id = classId.Value;

        var cls = await FindClassAsync(id, ct);
        if (cls is null)
        {
            throw new StudioException(404, "That class is not in the studio's timetable.");
        }

        var zone = await SiteOffsetAsync(ct);
        var classDay = cls.StartDateTime!.Value.DateTime.Date;
        var start = At(zone, cls.StartDateTime.Value.DateTime);
        var end = cls.EndDateTime.HasValue ? At(zone, cls.EndDateTime.Value.DateTime) : (DateTimeOffset?)null;
        string? clientId = null;

        async Task<string?> ClientIdAsync() => clientId ??= (await FindLinkAsync(user))?.ClientId;

        async Task<long?> FindAsync()
        {
            var cid = await ClientIdAsync();
            if (cid is null)
            {
                return null;
            }

            var visits = await ClientVisitsAsync(cid, classDay, classDay, ct);
            return visits.FirstOrDefault(v => v.ClassId == id && v.LateCancelled != true && v.Id.HasValue)?.Id;
        }

        // A repeated request finds its claim first; the checks below only run for a booking not yet made.
        var (bookingId, already) = await ClaimedWriteAsync(
            $"class:{user}:{id}", user, "class",
            async () =>
            {
                var now = await SiteNowAsync(ct);
                if (adminForUser)
                {
                    if (cls.IsCanceled == true || cls.StartDateTime.Value.DateTime <= now)
                    {
                        throw new StudioException(409, "That class has been cancelled or has already started.");
                    }
                }
                else if (!Attendable(cls, now))
                {
                    throw new StudioException(409, "That class is not open for booking.");
                }

                var link = adminForUser
                    ? await FindLinkAsync(user)
                      ?? throw new StudioException(422, "That shopper has no studio profile yet; they must make their first booking themselves.")
                    : await EnsureLinkAsync(user, profile, ct);
                clientId = link.ClientId!;

                var r = await Call(t => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = id },
                }, NoRetry, ct), ct);
                if (r.Visit?.Id is null)
                {
                    throw new StudioException(502, "The studio did not confirm the booking.", true);
                }

                return r.Visit.Id.Value;
            },
            FindAsync,
            async existingId =>
            {
                var cid = await ClientIdAsync();
                return cid is not null && (await ClientVisitsAsync(cid, classDay, classDay, ct))
                    .Any(v => v.Id == existingId && v.LateCancelled != true);
            });

        _logger.LogInformation("Class {ClassId} booked as {BookingId} (already: {Already})", id, bookingId, already);
        return new StudioBookingResponse(bookingId, "class", already, start, end);
    }

    // ---- appointment bookings ---------------------------------------------------------------------

    public async Task<StudioBookingResponse> BookAppointmentAsync(string user, AppointmentBookingRequestBody body, CancellationToken caller)
    {
        if (body.SessionTypeId is null || body.StartTime is null)
        {
            throw new StudioException(400, "'sessionTypeId' and 'startTime' are required.");
        }

        using var cts = Begin(caller);
        var ct = cts.Token;
        var typeId = body.SessionTypeId.Value;
        var startInstant = body.StartTime.Value;
        if (startInstant <= DateTimeOffset.UtcNow)
        {
            throw new StudioException(400, "'startTime' must be in the future.");
        }

        var zone = await SiteOffsetAsync(ct);
        var local = startInstant.UtcDateTime + zone(startInstant.UtcDateTime);
        var day = local.Date;
        string? clientId = null;
        MindbodyPublicApi.Models.SessionType? type = null;

        async Task<string?> ClientIdAsync() => clientId ??= (await FindLinkAsync(user))?.ClientId;

        async Task<long?> FindAsync()
        {
            var cid = await ClientIdAsync();
            if (cid is null)
            {
                return null;
            }

            var list = await ClientAppointmentsAsync(cid, day, day, ct);
            return list.FirstOrDefault(a => a.Id.HasValue && !IsCancelled(a) && a.SessionTypeId == typeId
                                            && a.StartDateTime.HasValue && a.StartDateTime.Value.DateTime == local)?.Id;
        }

        // A repeated request finds its claim first; the checks below only run for a booking not yet made.
        var (bookingId, already) = await ClaimedWriteAsync(
            $"appt:{user}:{typeId}:{startInstant.UtcTicks}", user, "appt",
            async () =>
            {
                type = (await SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == typeId)
                       ?? throw new StudioException(404, "The studio does not offer that session type.");

                var (items, partial) = await ReadAll<Availability>(async (limit, offset) =>
                {
                    var r = await Call(t => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
                    {
                        SiteId = Site,
                        Authorization = t,
                        RequestSessionTypeIds = [typeId],
                        RequestStartDate = DateParam(day),
                        RequestEndDate = DateParam(day),
                        RequestStaffIds = body.StaffId.HasValue ? [body.StaffId.Value] : null,
                        RequestLocationIds = body.LocationId.HasValue ? [body.LocationId.Value] : null,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, null, ct), ct);
                    return (r.Availabilities, r.PaginationResponse);
                }, ct);

                // Availability times are the site local clock readings.
                var chosen = items.FirstOrDefault(a =>
                    a.StartDateTime.HasValue && a.Staff?.Id is not null && a.Location?.Id is not null
                    && a.StartDateTime.Value.DateTime.Date == day
                    && a.StartDateTime.Value.DateTime <= local
                    && (a.BookableEndDateTime is null
                        || a.BookableEndDateTime.Value.DateTime.TimeOfDay >= local.TimeOfDay));
                if (chosen is null)
                {
                    throw partial
                        ? new StudioException(503, "The time could not be verified right now.")
                        : new StudioException(409, "No trainer is available to start that session at that time.");
                }

                // a session can only start on one of the start increments of the studio
                var (active, activePartial) = await ActiveTimesAsync(typeId, ct);
                if (!active.Contains(local.TimeOfDay))
                {
                    throw activePartial
                        ? new StudioException(503, "The time could not be verified right now.")
                        : new StudioException(409, "A session of that type cannot start at that time.");
                }

                var staffId = chosen.Staff!.Id!.Value;
                var locationId = chosen.Location!.Id!.Value;
                var link = await EnsureLinkAsync(user, body, ct);
                clientId = link.ClientId!;

                var r = await Call(t => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = typeId,
                        StaffId = staffId,
                        // the site local clock reading, labelled the way the SDK sends every date-time
                        StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc)),
                    },
                }, NoRetry, ct), ct);
                if (r.Appointment?.Id is null)
                {
                    throw new StudioException(502, "The studio did not confirm the booking.", true);
                }

                return r.Appointment.Id.Value;
            },
            FindAsync,
            async existingId =>
            {
                var cid = await ClientIdAsync();
                return cid is not null && (await ClientAppointmentsAsync(cid, day, day, ct))
                    .Any(a => a.Id == existingId && !IsCancelled(a));
            });

        int? length = type?.DefaultTimeLength is > 0 ? type.DefaultTimeLength : null;
        _logger.LogInformation("Appointment booked as {BookingId} (already: {Already})", bookingId, already);
        return new StudioBookingResponse(bookingId, "appointment", already, At(zone, local),
            length.HasValue ? At(zone, local.AddMinutes(length.Value)) : null);
    }

    // ---- cancellations ---------------------------------------------------------------------------

    public async Task<StudioCancelResponse> CancelClassAsync(string user, long bookingId, CancellationToken caller)
    {
        using var cts = Begin(caller);
        var ct = cts.Token;
        var key = $"cancel-class:{bookingId}";
        var link = await FindLinkAsync(user);
        if (link is null)
        {
            throw new StudioException(404, "Booking not found.");
        }

        var clientId = link.ClientId!;
        var today = DateTime.UtcNow.Date;

        async Task<Visit?> FindVisitAsync() =>
            (await ClientVisitsAsync(clientId, today.AddDays(-1), today.AddDays(HorizonDays), ct))
                .FirstOrDefault(v => v.Id == bookingId && v.ClassId.HasValue && v.LateCancelled != true);

        var visit = await FindVisitAsync();
        if (visit is null)
        {
            // a repeated cancel that already went through is answered with success, anything else is not theirs
            var done = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key && c.UserName == user && c.Done, CancellationToken.None);
            if (done is not null)
            {
                return new StudioCancelResponse(bookingId, true);
            }

            if (await _db.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == key && c.UserName == user, CancellationToken.None))
            {
                await ClaimedCancelAsync(key, user, "class", bookingId, async () => false, () => Task.CompletedTask);
                return new StudioCancelResponse(bookingId, true);
            }

            throw new StudioException(404, "Booking not found.");
        }

        var classId = visit.ClassId!.Value;
        await ClaimedCancelAsync(key, user, "class", bookingId,
            async () => await FindVisitAsync() is not null,
            async () =>
            {
                await Call(t => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId },
                }, NoRetry, ct), ct);
            });
        return new StudioCancelResponse(bookingId, true);
    }

    public async Task<StudioCancelResponse> CancelAppointmentAsync(string user, long bookingId, CancellationToken caller)
    {
        using var cts = Begin(caller);
        var ct = cts.Token;
        var key = $"cancel-appt:{bookingId}";
        var link = await FindLinkAsync(user);
        if (link is null)
        {
            throw new StudioException(404, "Booking not found.");
        }

        var clientId = link.ClientId!;
        var today = DateTime.UtcNow.Date;

        async Task<Appointment?> FindAppointmentAsync() =>
            (await ClientAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(HorizonDays), ct))
                .FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId && !IsCancelled(a));

        var appointment = await FindAppointmentAsync();
        if (appointment is null)
        {
            if (await _db.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == key && c.UserName == user, CancellationToken.None))
            {
                await ClaimedCancelAsync(key, user, "appt", bookingId, async () => false, () => Task.CompletedTask);
                return new StudioCancelResponse(bookingId, true);
            }

            throw new StudioException(404, "Booking not found.");
        }

        await ClaimedCancelAsync(key, user, "appt", bookingId,
            async () => await FindAppointmentAsync() is not null,
            async () =>
            {
                await Call(t => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, NoRetry, ct), ct);
            });
        return new StudioCancelResponse(bookingId, true);
    }
}
