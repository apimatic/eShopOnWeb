using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using AppointmentReq = MindbodyPublicApi.Requests.AppointmentApi;
using ClassReq = MindbodyPublicApi.Requests.ClassApi;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";

    /// <summary>What a re-read of the studio found: <c>Known</c> false means the re-read itself could not be completed.</summary>
    private readonly record struct Settled(bool Known, StudioBookingDto? Dto);

    // ------------------------------------------------------------------ feature 3 + 6: book a class

    /// <param name="admin">An operator booking for a shopper: any class still on the timetable, whatever the shopper-facing flags say.</param>
    public async Task<StudioBookingDto> BookClass(string userName, int classId, StudioClientDetails? details, bool admin, StudioBudget b)
    {
        var userKey = UserKey(userName);
        return await Claimed(ClassKind, userKey, classId.ToString(), b,
            execute: async () =>
            {
                var link = await EnsureClient(userKey, userName, details, b);
                var cls = await LoadClass(classId, b.Work)
                    ?? throw StudioException.NotFound("That class is not on the timetable.", "unknown_class");
                await RequireClassOpen(cls, admin, b.Work);
                var response = await _gateway.Call(a => _gateway.Client.ClassApi.AddClientToClass(new ClassReq.AddClientToClassOperationRequest
                {
                    SiteId = a.SiteId,
                    Authorization = a.Token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = link.MindbodyClientId!,
                        ClassId = classId,
                        BookAsDropIn = true,          // a class that belongs to a course must not enrol the shopper in the course
                        SendEmail = false,
                    },
                }, cancellationToken: b.Work), b.Work, write: true);
                var visit = response.Visit;
                if (visit?.Id is null || visit.WaitlistEntryId is not null)
                    throw StudioException.Refused("The studio could not give you a place in that class.", "not_booked");
                return await ClassBookingDto(visit.Id.Value, cls, b.Work);
            },
            reconcile: async () =>
            {
                var link = await GetLink(userKey);
                if (link is not { State: "Done" }) return new Settled(true, null);   // no client, so no booking
                var cls = await LoadClass(classId, b.Settle);
                if (cls is null) return new Settled(false, null);
                var visit = await FindVisit(link.MindbodyClientId!, cls, classId, null, b.Settle);
                return visit?.Id is null ? new Settled(true, null) : new Settled(true, await ClassBookingDto(visit.Id.Value, cls, b.Settle));
            });
    }

    private async Task RequireClassOpen(MindbodyPublicApi.Models.Class c, bool admin, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZone(ct);
        var now = _time.GetUtcNow();
        if (c.IsCanceled == true) throw StudioException.Refused("That class has been cancelled.", "class_cancelled");
        if (c.StartDateTime is null || StudioGateway.LocalToInstant(c.StartDateTime.Value.DateTime, zone) <= now)
            throw StudioException.Refused("That class has already started.", "class_past");
        if (IsFull(c)) throw StudioException.Refused("That class is full.", "class_full");
        if (!admin && !IsBookableByShopper(c, now, zone))
            throw StudioException.Refused("That class is not open for booking.", "class_not_bookable");
    }

    private async Task<MindbodyPublicApi.Models.Class?> LoadClass(int classId, CancellationToken ct)
    {
        var zone = await _gateway.GetSiteZone(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
        var (classes, truncated) = await FetchClasses(classId, today.AddDays(-1), today.AddDays(400), ct);
        var hit = classes.FirstOrDefault(c => c.Id == classId);
        if (hit is null && truncated) throw StudioException.Unavailable("The timetable could not be read completely.", "studio_incomplete");
        return hit;
    }

    private async Task<StudioBookingDto> ClassBookingDto(long visitId, MindbodyPublicApi.Models.Class cls, CancellationToken ct)
    {
        var d = await ToDto(cls, ct);
        return new StudioBookingDto(visitId, ClassKind, d.Id, null, d.LocationId, cls.Staff?.Id, d.StartTime, d.EndTime);
    }

    private async Task<VisitWithWaitlistInfo?> FindVisit(string clientId, MindbodyPublicApi.Models.Class cls, int classId, long? visitId, CancellationToken ct)
    {
        var start = await _gateway.FromWire(cls.StartDateTime!.Value, ct);
        var zone = await _gateway.GetSiteZone(ct);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var (visits, truncated) = await StudioGateway.Walk<VisitWithWaitlistInfo>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.ClientApi.GetClientSchedule(new ClientReq.GetClientScheduleOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestClientId = clientId,
                RequestStartDate = StudioGateway.DateParam(day.AddDays(-1)),
                RequestEndDate = StudioGateway.DateParam(day.AddDays(1)),
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        var hit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && (visitId is null || v.Id == visitId));
        if (hit is null && truncated) throw StudioException.Unavailable("The schedule could not be read completely.", "studio_incomplete");
        return hit;
    }

    // ------------------------------------------------------------------ feature 3: book an appointment

    public async Task<StudioBookingDto> BookAppointment(string userName, StudioAppointmentBookingRequest req, StudioBudget b)
    {
        if (req.SessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (req.LocationId is null) throw StudioException.BadRequest("locationId is required.");
        if (req.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 with offset).");
        var typeId = req.SessionTypeId.Value;
        var locationId = req.LocationId.Value;
        var start = req.StartTime.Value.ToUniversalTime();
        if (start <= _time.GetUtcNow()) throw StudioException.BadRequest("startTime must be in the future.");

        var userKey = UserKey(userName);
        var target = $"{typeId}:{locationId}:{start.UtcTicks}";
        return await Claimed(AppointmentKind, userKey, target, b,
            execute: async () =>
            {
                var type = await RequireAppointmentType(typeId, b.Work);
                var locations = await _gateway.GetLocations(b.Work);
                if (locations.All(l => l.Id != locationId))
                    throw StudioException.NotFound("That is not one of the studio's locations.", "unknown_location");
                var link = await EnsureClient(userKey, userName, req.Client, b);
                var zone = await _gateway.GetSiteZone(b.Work);
                var (staffId, resourceIds) = await FindTrainer(type, locationId, start, req.StaffId, zone, b.Work);
                var local = TimeZoneInfo.ConvertTime(start, zone);
                var response = await _gateway.Call(a => _gateway.Client.AppointmentApi.AddAppointment(new AppointmentReq.AddAppointmentOperationRequest
                {
                    SiteId = a.SiteId,
                    Authorization = a.Token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = link.MindbodyClientId!,
                        LocationId = locationId,
                        SessionTypeId = typeId,
                        StaffId = staffId,
                        // Mindbody reads the time as site wall clock and the SDK writes the instant in UTC: send the wall clock as-is
                        StartDateTime = new DateTimeOffset(local.DateTime, TimeSpan.Zero),
                        ResourceIds = resourceIds,
                        SendEmail = false,
                    },
                }, cancellationToken: b.Work), b.Work, write: true);
                var appt = response.Appointment;
                if (appt?.Id is null) throw StudioException.Refused("The studio did not confirm the appointment.", "not_booked");
                return new StudioBookingDto(appt.Id.Value, AppointmentKind, null, typeId, locationId, appt.StaffId ?? staffId,
                    local, TimeZoneInfo.ConvertTime(start.AddMinutes(type.DefaultTimeLength ?? 0), zone));
            },
            reconcile: async () =>
            {
                var link = await GetLink(userKey);
                if (link is not { State: "Done" }) return new Settled(true, null);
                var type = await RequireAppointmentType(typeId, b.Settle);
                var zone = await _gateway.GetSiteZone(b.Settle);
                var appt = await FindAppointment(link.MindbodyClientId!, typeId, locationId, start, zone, b.Settle);
                if (appt?.Id is null) return new Settled(true, null);
                return new Settled(true, new StudioBookingDto(appt.Id.Value, AppointmentKind, null, typeId, locationId, appt.StaffId,
                    TimeZoneInfo.ConvertTime(start, zone), TimeZoneInfo.ConvertTime(start.AddMinutes(type.DefaultTimeLength ?? 0), zone)));
            });
    }

    /// <summary>A trainer the studio says is bookable at this exact time (never one of the app's own invention).</summary>
    private async Task<(long StaffId, IReadOnlyList<int>? ResourceIds)> FindTrainer(
        SessionType type, int locationId, DateTimeOffset start, long? wantedStaff, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var (items, truncated) = await StudioGateway.Walk<Availability>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.AppointmentApi.GetBookableItems(new AppointmentReq.GetBookableItemsOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestSessionTypeIds = [type.Id!.Value],
                RequestLocationIds = [locationId],
                RequestStartDate = StudioGateway.DateParam(day),
                RequestEndDate = StudioGateway.DateParam(day),
                RequestIncludeResourceAvailability = type.ResourceRequired == true ? true : null,
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        foreach (var a in items)
        {
            if (a.Staff?.Id is not { } staffId || a.StartDateTime is null) continue;
            if (wantedStaff is not null && wantedStaff != staffId) continue;
            // availabilities are site wall-clock times; the last bookable start is BookableEndDateTime
            var from = StudioGateway.LocalToInstant(a.StartDateTime.Value.DateTime, zone);
            var until = StudioGateway.LocalToInstant((a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime, zone);
            if (start < from || start > until) continue;
            if (type.ResourceRequired == true)
            {
                var resource = a.ResourceAvailabilities?.Select(r => r.ResourceId).FirstOrDefault(id => id is not null);
                if (resource is null) continue;
                return (staffId, [resource.Value]);
            }
            return (staffId, null);
        }
        if (truncated) throw StudioException.Unavailable("The trainer availability could not be read completely.", "studio_incomplete");
        throw StudioException.Refused("No trainer is free at that time.", "no_trainer_free");
    }

    private async Task<Appointment?> FindAppointment(string clientId, int typeId, int locationId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var (appts, truncated) = await StudioGateway.Walk<Appointment>(async offset =>
        {
            var r = await _gateway.Call(a => _gateway.Client.AppointmentApi.GetStaffAppointments(new AppointmentReq.GetStaffAppointmentsOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                RequestClientId = clientId,
                RequestStartDate = StudioGateway.DateParam(day),
                RequestEndDate = StudioGateway.DateParam(day),
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        var hit = appts.FirstOrDefault(p => p.SessionTypeId == typeId && p.LocationId == locationId && p.StartDateTime is not null
            && StudioGateway.LocalToInstant(p.StartDateTime.Value.DateTime, zone) == start && !IsCancelled(p.Status));
        if (hit is null && truncated) throw StudioException.Unavailable("The appointments could not be read completely.", "studio_incomplete");
        return hit;
    }

    private static bool IsCancelled(Status? s) => s == Status.Cancelled || s == Status.LateCancelled;

    // ------------------------------------------------------------------ feature 4: cancel

    public async Task CancelBooking(string kind, string userName, long bookingId, StudioBudget b)
    {
        var userKey = UserKey(userName);
        while (true)
        {
            b.Work.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            var row = await Db(db => db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c =>
                c.Kind == kind && c.UserKey == userKey && c.BookingId == bookingId && c.State != "Pending"));
            if (row is null) throw StudioException.NotFound("No such booking.", "unknown_booking");
            var carryUnknown = false;
            if (row.State == "Cancelled") return;
            if (row.State == "Done")
            {
                if (!await Transition(row, "Cancelling", _ => { })) continue;
            }
            else if (IsStale(row.UpdatedUtc, row.Unknown, now))
            {
                carryUnknown = true;
                if (!await Transition(row, "Cancelling", r => r.Unknown = false)) continue;
            }
            else
            {
                await Task.Delay(ClaimPoll, b.Work);
                continue;
            }

            try
            {
                if (carryUnknown)
                {
                    var s = await SafeIsCancelled(kind, row, b.Settle);
                    if (s is true) { await Update(row, r => r.State = "Cancelled"); return; }
                    if (s is null) { await Update(row, r => r.Unknown = true); throw StudioException.Unavailable("The cancellation could not be confirmed yet. Please try again shortly.", "outcome_unknown"); }
                }
                await ExecuteCancel(kind, row, b);
                await Update(row, r => { r.State = "Cancelled"; r.Unknown = false; });
                return;
            }
            catch (StudioUnknownOutcomeException)
            {
                var s = await SafeIsCancelled(kind, row, b.Settle);
                if (s is true) { await Update(row, r => { r.State = "Cancelled"; r.Unknown = false; }); return; }
                if (s is false)
                {
                    await Update(row, r => { r.State = "Done"; r.Unknown = false; });
                    throw StudioException.Unavailable("The booking could not be cancelled. Please try again.", "not_cancelled");
                }
                await Update(row, r => r.Unknown = true);
                throw StudioException.Unavailable("The cancellation could not be confirmed yet. Please try again shortly.", "outcome_unknown");
            }
            catch (StudioException ex) when (ex.Code != "outcome_unknown")
            {
                await Update(row, r => { r.State = "Done"; r.Unknown = false; });
                throw;
            }
            catch (OperationCanceledException)
            {
                await Update(row, r => r.Unknown = true);
                throw;
            }
        }
    }

    private async Task ExecuteCancel(string kind, StudioBookingClaim row, StudioBudget b)
    {
        if (kind == ClassKind)
        {
            var visitId = row.BookingId!.Value;
            await _gateway.Call(a => _gateway.Client.ClassApi.RemoveClientFromClass(new ClassReq.RemoveClientFromClassOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = int.Parse(row.TargetKey),
                    ClientId = row.MindbodyClientId,
                    VisitId = visitId <= int.MaxValue ? (int)visitId : null,
                    SendEmail = false,
                },
            }, cancellationToken: b.Work), b.Work, write: true);
        }
        else
        {
            await _gateway.Call(a => _gateway.Client.AppointmentApi.UpdateAppointment(new AppointmentReq.UpdateAppointmentOperationRequest
            {
                SiteId = a.SiteId,
                Authorization = a.Token,
                Body = new UpdateAppointmentRequest { AppointmentId = row.BookingId!.Value, Execute = "cancel", SendEmail = false },
            }, cancellationToken: b.Work), b.Work, write: true);
        }
    }

    /// <summary>true = cancelled at the studio, false = still booked, null = could not be read.</summary>
    private async Task<bool?> SafeIsCancelled(string kind, StudioBookingClaim row, CancellationToken ct)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<StudioBookingDto>(row.ResultJson!)!;
            var zone = await _gateway.GetSiteZone(ct);
            if (kind == ClassKind)
            {
                var cls = new MindbodyPublicApi.Models.Class { StartDateTime = new DateTimeOffset(dto.StartTime.DateTime, TimeSpan.Zero) };
                return await FindVisit(row.MindbodyClientId!, cls, int.Parse(row.TargetKey), row.BookingId, ct) is null;
            }
            var day = DateOnly.FromDateTime(dto.StartTime.DateTime);
            var (appts, truncated) = await StudioGateway.Walk<Appointment>(async offset =>
            {
                var r = await _gateway.Call(a => _gateway.Client.AppointmentApi.GetStaffAppointments(new AppointmentReq.GetStaffAppointmentsOperationRequest
                {
                    SiteId = a.SiteId,
                    Authorization = a.Token,
                    RequestClientId = row.MindbodyClientId,
                    RequestStartDate = StudioGateway.DateParam(day),
                    RequestEndDate = StudioGateway.DateParam(day),
                    RequestLimit = StudioGateway.PageSize,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            });
            var appt = appts.FirstOrDefault(p => p.Id == row.BookingId);
            if (appt is null) return truncated ? null : true;
            return IsCancelled(appt.Status);
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ claims on bookings

    private Task<bool> Transition(StudioBookingClaim row, string state, Action<StudioBookingClaim> mutate) => Db(async db =>
    {
        var r = await db.StudioBookingClaims.FindAsync(row.Kind, row.UserKey, row.TargetKey);
        if (r is null || r.Version != row.Version) return false;
        mutate(r);
        r.State = state; r.Version++; r.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        try { await db.SaveChangesAsync(); return true; }
        catch (DbUpdateConcurrencyException) { return false; }
    });

    private Task Update(StudioBookingClaim row, Action<StudioBookingClaim> mutate) => Db(async db =>
    {
        var r = await db.StudioBookingClaims.FindAsync(row.Kind, row.UserKey, row.TargetKey);
        if (r is null) return 0;
        mutate(r);
        r.Version++; r.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return 0;
    });

    private Task Release(string kind, string userKey, string target) => Db(async db =>
    {
        var r = await db.StudioBookingClaims.FindAsync(kind, userKey, target);
        if (r is not null && r.State == "Pending") { db.StudioBookingClaims.Remove(r); await db.SaveChangesAsync(); }
        return 0;
    });

    private Task Complete(string kind, string userKey, string target, StudioBookingDto dto, string? clientId) => Db(async db =>
    {
        var r = await db.StudioBookingClaims.FindAsync(kind, userKey, target);
        if (r is null) return 0;
        var link = await db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserKey == userKey);
        r.State = "Done"; r.BookingId = dto.BookingId; r.MindbodyClientId = clientId ?? link?.MindbodyClientId ?? r.MindbodyClientId;
        r.ResultJson = JsonSerializer.Serialize(dto); r.Unknown = false;
        r.Version++; r.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return 0;
    });

    /// <summary>
    /// claim -> Mindbody call -> record the result. Two identical requests are one intent: the second waits for the
    /// first's result and returns it as its own success. A refusal releases the claim; a write whose outcome is unknown
    /// is settled by re-reading the studio, here, before answering.
    /// </summary>
    private async Task<StudioBookingDto> Claimed(string kind, string userKey, string target, StudioBudget b,
        Func<Task<StudioBookingDto>> execute, Func<Task<Settled>> reconcile)
    {
        while (true)
        {
            b.Work.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            var row = await Db(db => db.StudioBookingClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Kind == kind && c.UserKey == userKey && c.TargetKey == target));
            var carryUnknown = false;
            if (row is null)
            {
                var fresh = new StudioBookingClaim { Kind = kind, UserKey = userKey, TargetKey = target, State = "Pending", UpdatedUtc = now.UtcDateTime };
                if (!await TryInsert(fresh)) continue;
            }
            else if (row.State == "Done")
            {
                return JsonSerializer.Deserialize<StudioBookingDto>(row.ResultJson!)!;
            }
            else if (row.State == "Cancelled")
            {
                // a fresh booking of something that was cancelled replaces the old claim
                if (!await Transition(row, "Pending", r => { r.BookingId = null; r.ResultJson = null; r.Unknown = false; })) continue;
            }
            else if (row.State == "Pending" && IsStale(row.UpdatedUtc, row.Unknown, now))
            {
                carryUnknown = true;
                if (!await Transition(row, "Pending", r => r.Unknown = false)) continue;
            }
            else
            {
                await Task.Delay(ClaimPoll, b.Work);   // someone else holds it (or a cancellation is under way)
                continue;
            }

            return await RunClaimed(kind, userKey, target, b, carryUnknown, execute, reconcile);
        }
    }

    private async Task<StudioBookingDto> RunClaimed(string kind, string userKey, string target, StudioBudget b, bool carryUnknown,
        Func<Task<StudioBookingDto>> execute, Func<Task<Settled>> reconcile)
    {
        try
        {
            if (carryUnknown)
            {
                // an earlier owner may have written without recording it: look before writing again
                var s = await SafeReconcile(reconcile);
                if (s is { Known: true, Dto: { } found })
                {
                    await Complete(kind, userKey, target, found, null);
                    return found;
                }
                if (!s.Known) throw await Unknown(kind, userKey, target);
            }
            var dto = await execute();
            await Complete(kind, userKey, target, dto, null);
            return dto;
        }
        catch (StudioUnknownOutcomeException)
        {
            var s = await SafeReconcile(reconcile);
            if (s is { Known: true, Dto: { } found })
            {
                await Complete(kind, userKey, target, found, null);
                return found;
            }
            if (s.Known)
            {
                await Release(kind, userKey, target);
                throw StudioException.Unavailable("The booking did not go through. Please try again.", "not_booked");
            }
            throw await Unknown(kind, userKey, target);
        }
        catch (StudioException ex) when (ex.Code != "outcome_unknown")
        {
            await Release(kind, userKey, target);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkUnknown(kind, userKey, target);
            throw;
        }
    }

    private async Task<StudioException> Unknown(string kind, string userKey, string target)
    {
        await MarkUnknown(kind, userKey, target);
        _logger.LogError("A studio {Kind} booking outcome is unknown; the next request re-reads before writing.", kind);
        return StudioException.Unavailable("We could not confirm the booking yet. Please try again shortly.", "outcome_unknown");
    }

    private Task MarkUnknown(string kind, string userKey, string target) => Db(async db =>
    {
        var r = await db.StudioBookingClaims.FindAsync(kind, userKey, target);
        if (r is not null && r.State == "Pending") { r.Unknown = true; r.Version++; await db.SaveChangesAsync(); }
        return 0;
    });

    private static async Task<Settled> SafeReconcile(Func<Task<Settled>> reconcile)
    {
        try { return await reconcile(); }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException) { return new Settled(false, null); }
    }
}
