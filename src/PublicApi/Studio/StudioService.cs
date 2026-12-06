using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio bookings on top of Mindbody. Every public method runs under the gateway's total budget.</summary>
public class StudioService
{
    private const string ClassKind = "class";
    private const string AppointmentKind = "appointment";
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxSlotDays = 366;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyGateway _gw;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;
    private readonly TimeProvider _time;

    public StudioService(MindbodyGateway gateway, CatalogContext db, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _gw = gateway;
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ public features

    public Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        Run(async ct =>
        {
            var zone = await _gw.GetSiteZoneAsync(ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
            var f = from ?? today;
            var t = to ?? (from is null ? today.AddDays(7) : f.AddDays(7));
            if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
            if (t.DayNumber - f.DayNumber > 92) throw new StudioException(400, "The range may span at most 93 days.");

            var windowStart = MindbodyGateway.At(f, TimeOnly.MinValue, zone);
            var windowEnd = MindbodyGateway.At(t.AddDays(1), TimeOnly.MinValue, zone);
            var now = _time.GetUtcNow();

            var read = await ReadClassesAsync(f.AddDays(-1), t.AddDays(1), null, zone, ct);
            var items = read.Classes
                .Select(c => (c, start: MindbodyGateway.Localize(c.StartDateTime!.Value, zone), end: MindbodyGateway.Localize(c.EndDateTime ?? c.StartDateTime!.Value, zone)))
                .Where(x => x.start >= windowStart && x.start < windowEnd && IsAttendable(x.c, x.end, now))
                .OrderBy(x => x.start)
                .Select(x => new ClassItem(
                    (int)x.c.Id!.Value,
                    x.c.ClassDescription?.Name,
                    x.start,
                    x.end,
                    x.c.Location?.Id,
                    x.c.Location?.Name,
                    x.c.Staff?.Name ?? x.c.Staff?.DisplayName,
                    (x.c.WebCapacity ?? 0) - (x.c.WebBooked ?? 0)))
                .ToList();
            return new ClassListResponse(f, t, items, read.IsComplete, read.NextOffset);
        }, ct);

    public Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) =>
        Run(async ct =>
        {
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber + 1 > MaxSlotDays)
                throw new StudioException(400, $"The range may span at most {MaxSlotDays} days.");

            var type = await FindSessionTypeAsync(sessionTypeId, ct);
            var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 0;
            if (length == 0)
                throw new StudioException(422, "This session type has no default length, so session end times cannot be worked out.");

            var zone = await _gw.GetSiteZoneAsync(ct);
            var times = await ReadStartGridAsync(sessionTypeId, ct);
            var slots = new List<SlotItem>();
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                foreach (var tod in times)
                {
                    var start = MindbodyGateway.At(d, tod, zone);
                    slots.Add(new SlotItem(start, start.AddMinutes(length)));
                }
            }
            return new SlotListResponse(sessionTypeId, slots, true);
        }, ct);

    public Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct) =>
        Run(async ct =>
        {
            var staff = new List<Staff>();
            var offset = 0;
            var complete = false;
            int? next = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var r = await _gw.CallAsync(tok => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    RequestIncludeInactive = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                var got = r.StaffMembers ?? [];
                staff.AddRange(got);
                offset += got.Count;
                var total = r.PaginationResponse?.TotalResults ?? offset;
                if (got.Count == 0 || offset >= total) { complete = true; break; }
            }
            if (!complete) next = offset;

            var trainers = staff.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true).ToList();
            // without enough viewing permission the studio silently blanks every contact field
            if (trainers.Count > 0 && trainers.All(s => new[] { s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country }.All(string.IsNullOrWhiteSpace)))
                throw new StudioException(424, "The studio's staff account is not allowed to see trainer contact details, so none could be returned.");

            var dto = trainers.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Active, s.AppointmentInstructor, s.ClassTeacher,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country)).ToList();
            return new TrainerListResponse(dto, complete, next);
        }, ct);

    public Task<BookingResponse> BookClassAsync(string user, ClassBookingBody body, CancellationToken ct) =>
        Run(async ct =>
        {
            if (body.ClassId is null or <= 0) throw new StudioException(400, "classId is required.");
            if (body.StartTime is null) throw new StudioException(400, "startTime is required (as returned by the class list).");
            var key = Key(user);
            var zone = await _gw.GetSiteZoneAsync(ct);
            var client = await EnsureClientAsync(key, user, body, ct);

            var cls = await FindClassAsync(body.ClassId.Value, body.StartTime.Value, zone, ct)
                ?? throw new StudioException(404, "That class is not in the timetable for the given start time.");
            var now = _time.GetUtcNow();
            var end = MindbodyGateway.Localize(cls.EndDateTime ?? cls.StartDateTime!.Value, zone);
            if (!IsAttendable(cls, end, now))
                throw new StudioException(409, "That class cannot be booked online (cancelled, over, or no online places left).");

            return await BookClassCoreAsync(key, client, cls, zone, body, ct);
        }, ct);

    public Task<BookingResponse> BookClassForShopperAsync(AdminClassBookingBody body, CancellationToken ct) =>
        Run(async ct =>
        {
            if (string.IsNullOrWhiteSpace(body.Shopper)) throw new StudioException(400, "shopper is required.");
            if (body.ClassId is null or <= 0) throw new StudioException(400, "classId is required.");
            var key = Key(body.Shopper);
            var zone = await _gw.GetSiteZoneAsync(ct);

            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerUserName == key, ct);
            if (row is null || row.State != StudioClientState.Active)
                throw new StudioException(409, "That shopper is not a studio client yet; they must make their first booking themselves.");

            Class? cls;
            if (body.StartTime is { } st)
                cls = await FindClassAsync(body.ClassId.Value, st, zone, ct);
            else
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
                var read = await ReadClassesAsync(today.AddDays(-1), today.AddDays(366), [body.ClassId.Value], zone, ct);
                cls = read.Classes.FirstOrDefault(c => c.Id == body.ClassId.Value);
            }
            if (cls is null || cls.IsCanceled == true)
                throw new StudioException(404, "That class is not in the timetable.");

            return await BookClassCoreAsync(key, row.MindbodyClientId, cls, zone, null, ct);
        }, ct);

    public Task<BookingResponse> BookAppointmentAsync(string user, AppointmentBookingBody body, CancellationToken ct) =>
        Run(async ct =>
        {
            if (body.SessionTypeId is null or <= 0) throw new StudioException(400, "sessionTypeId is required.");
            if (body.LocationId is null or <= 0) throw new StudioException(400, "locationId is required.");
            if (body.StartTime is null) throw new StudioException(400, "startTime is required (ISO-8601 with offset).");
            var key = Key(user);
            var zone = await _gw.GetSiteZoneAsync(ct);

            var type = await FindSessionTypeAsync(body.SessionTypeId.Value, ct);
            if (type.ResourceRequired == true)
                throw new StudioException(422, "This session type needs a resource (room or equipment) and cannot be booked online.");

            var start = TimeZoneInfo.ConvertTime(body.StartTime.Value, zone);
            var grid = await ReadStartGridAsync(body.SessionTypeId.Value, ct);
            if (!grid.Contains(TimeOnly.FromDateTime(start.DateTime)))
                throw new StudioException(400, "That is not a time a session of this type can start.");

            var lengthMinutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
            var client = await EnsureClientAsync(key, user, body, ct);

            // a re-sent request must find its own earlier booking, whichever trainer it was given
            var prefix = $"{body.SessionTypeId}|";
            var suffix = $"|{start.ToUniversalTime():yyyyMMddTHHmmZ}";
            var earlier = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.BuyerUserName == key && b.Kind == AppointmentKind && b.ProviderRef.StartsWith(prefix) && b.ProviderRef.EndsWith(suffix), ct);
            if (earlier is { State: StudioBookingState.Booked })
                return ToResponse(earlier) with { LocationId = body.LocationId };

            long staffId;
            if (earlier is not null)
                staffId = ParseRef(earlier.ProviderRef, 1) ?? body.StaffId ?? 0;
            else
            {
                var avail = await FindAvailabilityAsync(body.SessionTypeId.Value, body.LocationId.Value, body.StaffId, start, lengthMinutes, zone, ct)
                    ?? throw new StudioException(409, "No trainer is free for that session at that time.");
                staffId = avail.Staff?.Id ?? body.StaffId ?? throw new StudioException(409, "No trainer could be found for that session.");
            }
            var end = start.AddMinutes(lengthMinutes);
            var pref = $"{body.SessionTypeId}|{staffId}|{start.ToUniversalTime():yyyyMMddTHHmmZ}";

            var template = new StudioBooking
            {
                BuyerUserName = key, Kind = AppointmentKind, ProviderRef = pref,
                MindbodyClientId = client, StartTime = start, EndTime = end,
            };

            BookingResponse Ok(long id, DateTimeOffset s, DateTimeOffset e) =>
                new(AppointmentKind, id, null, body.SessionTypeId, staffId, body.LocationId, s, e);

            return await BookAsync(template,
                reconcile: async () =>
                {
                    var a = await FindAppointmentAsync(client, body.SessionTypeId.Value, staffId, body.LocationId.Value, start, zone, ct);
                    return a is null ? null : Ok(a.Id!.Value, start, end);
                },
                write: async () =>
                {
                    var r = await _gw.CallAsync(tok => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = client,
                            LocationId = body.LocationId.Value,
                            SessionTypeId = body.SessionTypeId,
                            StaffId = staffId,
                            StartDateTime = MindbodyGateway.Wire(start),
                            EndDateTime = MindbodyGateway.Wire(end),
                            ApplyPayment = false,
                        },
                    }, NoRetry, ct), ct);
                    var appt = r.Appointment ?? throw new StudioException(502, "The studio did not return the appointment.");
                    return Ok(appt.Id ?? throw new StudioException(502, "The studio did not return an appointment id."), start, end);
                },
                repairMissingClient: () => RepairMissingClientAsync(key, client, body, ct),
                ct);
        }, ct);

    public Task CancelClassBookingAsync(string user, long bookingId, CancellationToken ct) =>
        Run<bool>(async ct =>
        {
            var key = Key(user);
            var booking = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.BuyerUserName == key && b.Kind == ClassKind && b.MindbodyBookingId == bookingId, ct);
            var tombstone = await _db.StudioCancellations.AsNoTracking().AnyAsync(c => c.Kind == ClassKind && c.MindbodyBookingId == bookingId, ct);
            if (booking is null)
            {
                // a re-sent cancel of a booking that is already gone is still a success for its owner
                if (tombstone && await _db.StudioCancellations.AsNoTracking().AnyAsync(c => c.Kind == ClassKind && c.MindbodyBookingId == bookingId && c.OwnerUserName == key, ct))
                    return true;
                throw new StudioException(404, "No such booking.");
            }
            var classId = booking.ClassId ?? int.Parse(booking.ProviderRef, CultureInfo.InvariantCulture);
            var clientId = booking.MindbodyClientId!;

            async Task<bool> Gone()
            {
                var v = await FindClassVisitAsync(classId, clientId, ct);
                return v is null;
            }

            await CancelAsync(key, ClassKind, bookingId, booking, alreadyDone: Gone,
                write: async () =>
                {
                    await _gw.CallAsync(tok => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId },
                    }, NoRetry, ct), ct);
                }, ct);
            return true;
        }, ct);

    public Task CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct) =>
        Run<bool>(async ct =>
        {
            var key = Key(user);
            var booking = await _db.StudioBookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.BuyerUserName == key && b.Kind == AppointmentKind && b.MindbodyBookingId == bookingId, ct);
            if (booking is null)
            {
                if (await _db.StudioCancellations.AsNoTracking().AnyAsync(c => c.Kind == AppointmentKind && c.MindbodyBookingId == bookingId && c.OwnerUserName == key, ct))
                    return true;
                throw new StudioException(404, "No such booking.");
            }

            async Task<bool> Cancelled()
            {
                var r = await _gw.CallAsync(tok => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    RequestAppointmentIds = [(int)bookingId],
                }, cancellationToken: ct), ct);
                var a = r.Appointments?.FirstOrDefault(x => x.Id == bookingId);
                return a is not null && IsCancelled(a.Status);
            }

            await CancelAsync(key, AppointmentKind, bookingId, booking, alreadyDone: Cancelled,
                write: async () =>
                {
                    await _gw.CallAsync(tok => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, NoRetry, ct), ct);
                }, ct);
            return true;
        }, ct);

    // ------------------------------------------------------------------ booking / cancel cores

    private Task<BookingResponse> BookClassCoreAsync(string key, string client, Class cls, TimeZoneInfo zone, NewClientDetails? details, CancellationToken ct)
    {
        var classId = (int)cls.Id!.Value;
        var start = MindbodyGateway.Localize(cls.StartDateTime!.Value, zone);
        var end = MindbodyGateway.Localize(cls.EndDateTime ?? cls.StartDateTime!.Value, zone);
        var template = new StudioBooking
        {
            BuyerUserName = key, Kind = ClassKind, ProviderRef = classId.ToString(CultureInfo.InvariantCulture),
            ClassId = classId, MindbodyClientId = client, StartTime = start, EndTime = end,
        };
        BookingResponse Ok(long id) => new(ClassKind, id, classId, null, null, null, start, end);

        return BookAsync(template,
            reconcile: async () =>
            {
                var v = await FindClassVisitAsync(classId, client, ct);
                return v?.Id is { } id ? Ok(id) : null;
            },
            write: async () =>
            {
                var r = await _gw.CallAsync(tok => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new AddClientToClassRequest { ClientId = client, ClassId = classId, RequirePayment = false, Waitlist = false },
                }, NoRetry, ct), ct);
                var visit = r.Visit ?? throw new StudioException(502, "The studio did not return the booking.");
                if (visit.WaitlistEntryId is not null)
                    throw new StudioException(409, "The class is full; you were not given a place.");
                return Ok(visit.Id ?? throw new StudioException(502, "The studio did not return a booking id."));
            },
            repairMissingClient: () => RepairMissingClientAsync(key, client, details, ct),
            ct);
    }

    /// <summary>claim -> studio write -> record. See the plan's DUPLICATE CLAIMS, UNKNOWN OUTCOMES and REFUSAL REMEDIES.</summary>
    private async Task<BookingResponse> BookAsync(
        StudioBooking template,
        Func<Task<BookingResponse?>> reconcile,
        Func<Task<BookingResponse>> write,
        Func<Task<bool>> repairMissingClient,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = await TryClaimBookingAsync(template, ct);
            if (!claim.Claimed)
            {
                var existing = claim.Row;
                if (existing.State == StudioBookingState.Booked)
                    return ToResponse(existing);
                var found = await SafeAsync(reconcile);
                if (found is not null)
                {
                    await MarkBookedAsync(existing.BuyerUserName, existing.Kind, existing.ProviderRef, found.BookingId, ct);
                    return found;
                }
                if (_time.GetUtcNow() - existing.CreatedAt > StaleClaim)
                {
                    // the earlier request died without the booking landing: release its claim and take it again
                    await ReleaseBookingAsync(existing.BuyerUserName, existing.Kind, existing.ProviderRef);
                    continue;
                }
                throw new StudioException(409, "Your booking is still being processed. Please try again in a moment.", 5);
            }

            BookingResponse result;
            try
            {
                try
                {
                    result = await write();
                }
                catch (ApiException ex) when (IsClientRefusal(ex))
                {
                    // the studio lost the client record: make it again, then send the write once more
                    if (!await repairMissingClient()) throw;
                    result = await write();
                }
            }
            catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
            {
                // refusal: if the booking is already in place (re-sent request, double submit) answer with it
                var found = await SafeAsync(reconcile);
                if (found is not null)
                {
                    await MarkBookedAsync(template.BuyerUserName, template.Kind, template.ProviderRef, found.BookingId, ct);
                    return found;
                }
                await ReleaseBookingAsync(template.BuyerUserName, template.Kind, template.ProviderRef);
                throw;
            }
            catch (StudioException)
            {
                await ReleaseBookingAsync(template.BuyerUserName, template.Kind, template.ProviderRef);
                throw;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                // the studio may have acted: settle it here by looking for the booking
                var found = await SafeAsync(reconcile);
                if (found is not null)
                {
                    await MarkBookedAsync(template.BuyerUserName, template.Kind, template.ProviderRef, found.BookingId, ct);
                    return found;
                }
                _logger.LogWarning(ex, "Studio booking outcome unknown; claim kept for {Kind} {Ref}", template.Kind, template.ProviderRef);
                throw new StudioException(503, "The studio did not confirm the booking. Send the request again to find out its outcome.", 5, ex);
            }

            await MarkBookedAsync(template.BuyerUserName, template.Kind, template.ProviderRef, result.BookingId, ct);
            return result;
        }
        throw new StudioException(409, "Your booking is still being processed. Please try again in a moment.", 5);
    }

    private async Task CancelAsync(string key, string kind, long bookingId, StudioBooking booking, Func<Task<bool>> alreadyDone, Func<Task> write, CancellationToken ct)
    {
        var claimed = true;
        try
        {
            _db.StudioCancellations.Add(new StudioCancellation { Kind = kind, MindbodyBookingId = bookingId, OwnerUserName = key, CreatedAt = _time.GetUtcNow() });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            claimed = false;
        }

        if (!claimed)
        {
            // an earlier (or concurrent) cancel exists: answer success only once the studio shows it done
            if (await SafeAsync(async () => (bool?)await alreadyDone()) == true)
            {
                await DeleteBookingRowAsync(key, kind, booking.ProviderRef);
                return;
            }
            throw new StudioException(409, "Your cancellation is still being processed. Please try again in a moment.", 5);
        }

        try
        {
            await write();
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // refused: if the booking is already cancelled the caller got what they asked for
            if (await SafeAsync(async () => (bool?)await alreadyDone()) == true)
            {
                await DeleteBookingRowAsync(key, kind, booking.ProviderRef);
                return;
            }
            await ReleaseCancellationAsync(kind, bookingId);
            throw;
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            if (await SafeAsync(async () => (bool?)await alreadyDone()) == true)
            {
                await DeleteBookingRowAsync(key, kind, booking.ProviderRef);
                return;
            }
            throw new StudioException(503, "The studio did not confirm the cancellation. Send the request again to find out its outcome.", 5, ex);
        }
        catch (StudioException)
        {
            await ReleaseCancellationAsync(kind, bookingId);
            throw;
        }

        await DeleteBookingRowAsync(key, kind, booking.ProviderRef);
    }

    // ------------------------------------------------------------------ client creation

    /// <summary>Returns the studio client id of the shopper, creating the client once from the eShop identity.</summary>
    private async Task<string> EnsureClientAsync(string key, string userName, NewClientDetails details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.BuyerUserName == key, ct);
            if (existing is { State: StudioClientState.Active })
                return existing.MindbodyClientId;

            var newId = NewIdFor(key);
            if (existing is null)
            {
                await ValidateNewClientAsync(details, ct);
                try
                {
                    _db.StudioClients.Add(new StudioClient
                    {
                        BuyerUserName = key, MindbodyClientId = newId, HomeLocationId = details.HomeLocationId!.Value,
                        State = StudioClientState.Creating, CreatedAt = _time.GetUtcNow(),
                    });
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    // someone else (a re-sent request, another instance) claimed it first
                    _db.ChangeTracker.Clear();
                    continue;
                }
            }

            // creation may be in flight or may have died: look for the client first
            var found = await FindClientAsync(newId, ct);
            if (found is not null)
            {
                await ActivateClientAsync(key, found, ct);
                return found;
            }
            if (existing is not null && _time.GetUtcNow() - existing.CreatedAt <= StaleClaim)
                throw new StudioException(409, "Your studio profile is still being created. Please try again in a moment.", 5);
            if (existing is not null)
                await ValidateNewClientAsync(details, ct);

            try
            {
                var email = userName.Contains('@') ? userName : null;
                var r = await _gw.CallAsync(tok => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new AddClientRequest
                    {
                        FirstName = details.FirstName!.Trim(),
                        LastName = details.LastName!.Trim(),
                        NewId = newId,
                        Email = email,
                        AddressLine1 = details.AddressLine1,
                        City = details.City,
                        State = details.State,
                        PostalCode = details.PostalCode,
                        BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = details.MobilePhone,
                        ReferredBy = details.ReferredBy,
                        HomeLocation = new Location { Id = details.HomeLocationId },
                    },
                }, NoRetry, ct), ct);
                var id = r.Client?.Id ?? newId;
                await ActivateClientAsync(key, id, ct);
                return id;
            }
            catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
            {
                // already exists (same id, or same name and email): use the one the studio holds
                var again = await SafeAsync(async () => await FindClientAsync(newId, ct) ?? await FindClientByEmailAsync(userName, ct));
                if (again is not null)
                {
                    await ActivateClientAsync(key, again, ct);
                    return again;
                }
                await ReleaseClientAsync(key);
                throw;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var again = await SafeAsync(() => FindClientAsync(newId, ct));
                if (again is not null)
                {
                    await ActivateClientAsync(key, again, ct);
                    return again;
                }
                throw new StudioException(503, "The studio did not confirm your profile. Send the request again.", 5, ex);
            }
        }
        throw new StudioException(409, "Your studio profile is still being created. Please try again in a moment.", 5);
    }

    private async Task ValidateNewClientAsync(NewClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need(d.FirstName, "firstName"); Need(d.LastName, "lastName");
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        Need(d.AddressLine1, "addressLine1"); Need(d.City, "city"); Need(d.State, "state"); Need(d.PostalCode, "postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        Need(d.MobilePhone, "mobilePhone"); Need(d.ReferredBy, "referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking needs these details to create your studio profile: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "dateOfBirth must be in the past.");

        // the home location must be one the studio offers
        var offset = 0;
        var locationOk = false;
        var listComplete = false;
        for (var page = 0; page < MaxPages && !locationOk; page++)
        {
            var o = offset;
            var r = await _gw.CallAsync(tok => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _gw.SiteId, Authorization = tok, RequestLimit = PageSize, RequestOffset = o }, cancellationToken: ct), ct);
            var got = r.Locations ?? [];
            locationOk = got.Any(l => l.Id == d.HomeLocationId);
            offset += got.Count;
            if (got.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? offset)) { listComplete = true; break; }
        }
        if (!locationOk)
            throw listComplete
                ? new StudioException(400, "homeLocationId is not one of the studio's locations.")
                : new StudioException(422, "The studio's locations could not be fully checked; try again.");

        // how they heard of the studio must be one of the studio's own answers
        var refs = await _gw.CallAsync(tok => _gw.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = _gw.SiteId, Authorization = tok }, cancellationToken: ct), ct);
        var match = (refs.ReferralTypes ?? []).FirstOrDefault(x => string.Equals(x, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", refs.ReferralTypes ?? []) + ".");
        d.ReferredBy = match;
    }

    private async Task<bool> RepairMissingClientAsync(string key, string clientId, NewClientDetails? details, CancellationToken ct)
    {
        // only when the studio no longer knows the client record that we stored
        var known = await SafeAsync(() => FindClientAsync(clientId, ct));
        if (known is not null || details is null || details.FirstName is null) return false;
        var again = await SafeAsync(async () =>
        {
            await ValidateNewClientAsync(details, ct);
            await _gw.CallAsync(tok => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddClientRequest
                {
                    FirstName = details.FirstName!, LastName = details.LastName!, NewId = clientId,
                    AddressLine1 = details.AddressLine1, City = details.City, State = details.State, PostalCode = details.PostalCode,
                    BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = details.MobilePhone, ReferredBy = details.ReferredBy,
                    HomeLocation = new Location { Id = details.HomeLocationId },
                },
            }, NoRetry, ct), ct);
            return (bool?)true;
        });
        return again == true;
    }

    private static string NewIdFor(string key)
    {
        // alphanumeric, unique per eShop user, never inside the range the studio reserves for its own numeric ids
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "E" + Convert.ToHexString(hash, 0, 10);
    }

    private async Task<string?> FindClientAsync(string clientId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(tok => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = _gw.SiteId, Authorization = tok, RequestClientIDs = [clientId] }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> FindClientByEmailAsync(string email, CancellationToken ct)
    {
        if (!email.Contains('@')) return null;
        var r = await _gw.CallAsync(tok => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = _gw.SiteId, Authorization = tok, RequestSearchText = email }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    // ------------------------------------------------------------------ studio reads

    private sealed record ClassRead(List<Class> Classes, bool IsComplete, int? NextOffset);

    /// <summary>Walks the studio's class pages; a cut-short walk is reported in the result.</summary>
    private async Task<ClassRead> ReadClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = MindbodyGateway.At(from, TimeOnly.MinValue, zone);
        var end = MindbodyGateway.At(to, new TimeOnly(23, 59, 59), zone);
        var all = new List<Class>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _gw.CallAsync(tok => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestStartDateTime = MindbodyGateway.Wire(start),
                RequestEndDateTime = MindbodyGateway.Wire(end),
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: ct), ct);
            var got = r.Classes ?? [];
            all.AddRange(got.Where(c => c.Id is not null && c.StartDateTime is not null));
            offset += got.Count;
            if (got.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? offset))
                return new ClassRead(all, true, null);
        }
        return new ClassRead(all, false, offset);
    }

    private async Task<Class?> FindClassAsync(int classId, DateTimeOffset startTime, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startTime, zone).DateTime);
        var read = await ReadClassesAsync(day.AddDays(-1), day.AddDays(1), [classId], zone, ct);
        return read.Classes.FirstOrDefault(c => c.Id == classId);
    }

    /// <summary>The shared visibility rule: what a shopper may see in the list and may book.</summary>
    private static bool IsAttendable(Class c, DateTimeOffset localEnd, DateTimeOffset now) =>
        c.Active == true
        && c.IsCanceled != true
        && (c.WebCapacity ?? 0) > (c.WebBooked ?? 0)
        && localEnd > now;

    private async Task<SessionType> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _gw.CallAsync(tok => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _gw.SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = o }, cancellationToken: ct), ct);
            var got = r.SessionTypes ?? [];
            var hit = got.FirstOrDefault(s => s.Id == id);
            if (hit is not null) return hit;
            offset += got.Count;
            if (got.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? offset))
                throw new StudioException(404, "That session type is not offered.");
        }
        throw new StudioException(422, "The studio's session types could not be fully checked; try again.");
    }

    private async Task<List<TimeOnly>> ReadStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(tok => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        { SiteId = _gw.SiteId, Authorization = tok, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: ct), ct);
        var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)
            ?? throw new StudioException(404, "The studio has no start times for that session type.");
        var times = new List<TimeOnly>();
        foreach (var s in perType.ActiveSessionTimes ?? [])
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(502, "The studio returned a start time that could not be read.");
            times.Add(t);
        }
        times.Sort();
        return times;
    }

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, int locationId, long? staffId, DateTimeOffset start, int lengthMinutes, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateTimeOffset.Parse(start.ToString("yyyy-MM-dd'T'00:00:00zzz", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var r = await _gw.CallAsync(tok => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestStartDate = MindbodyGateway.Wire(day),
                RequestEndDate = MindbodyGateway.Wire(day.AddDays(1)), // later days are filtered out below
                RequestLimit = PageSize,
                RequestOffset = o,
            }, cancellationToken: ct), ct);
            var got = r.Availabilities ?? [];
            foreach (var a in got)
            {
                if (a.StartDateTime is null) continue;
                var s = MindbodyGateway.Localize(a.StartDateTime.Value, zone);
                // the whole session must fit inside the trainer's free block
                var blockEnd = MindbodyGateway.Localize(a.EndDateTime ?? a.BookableEndDateTime ?? a.StartDateTime.Value, zone);
                if (start >= s && start.AddMinutes(lengthMinutes) <= blockEnd) return a;
            }
            offset += got.Count;
            if (got.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? offset)) return null;
        }
        throw new StudioException(422, "The studio's availability could not be fully checked; try again.");
    }

    private async Task<Visit?> FindClassVisitAsync(int classId, string clientId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(tok => _gw.Client.ClassApi.GetClassVisits(new GetClassVisitsOperationRequest
        { SiteId = _gw.SiteId, Authorization = tok, RequestClassId = classId }, cancellationToken: ct), ct);
        return r.Class?.Visits?.FirstOrDefault(v =>
            string.Equals(v.ClientId, clientId, StringComparison.OrdinalIgnoreCase)
            && !(v.AppointmentStatus is { } st && (st.Is("Cancelled") || st.Is("LateCancelled"))));
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, long staffId, int locationId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateTimeOffset.Parse(start.ToString("yyyy-MM-dd'T'00:00:00zzz", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var r = await _gw.CallAsync(tok => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = tok,
            RequestClientId = clientId,
            RequestStartDate = MindbodyGateway.Wire(day),
            RequestEndDate = MindbodyGateway.Wire(day),
            RequestStaffIds = [staffId],
            RequestLocationIds = [locationId],
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct);
        return r.Appointments?.FirstOrDefault(a =>
            a.SessionTypeId == sessionTypeId && a.StartDateTime is { } s
            && MindbodyGateway.Localize(s, zone) == start && !IsCancelled(a.Status));
    }

    private static bool IsCancelled(MindbodyPublicApi.Models.Enums.Status? s) =>
        s is not null && (s.Is("Cancelled") || s.Is("LateCancelled"));

    // ------------------------------------------------------------------ claims (EF store)

    private sealed record Claim(StudioBooking Row, bool Claimed);

    private async Task<Claim> TryClaimBookingAsync(StudioBooking template, CancellationToken ct)
    {
        template.State = StudioBookingState.Booking;
        template.CreatedAt = _time.GetUtcNow();
        try
        {
            _db.StudioBookings.Add(template);
            await _db.SaveChangesAsync(ct);
            return new Claim(template, true);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.BuyerUserName == template.BuyerUserName && b.Kind == template.Kind && b.ProviderRef == template.ProviderRef, ct);
            if (existing is null) throw; // refused for some other reason
            return new Claim(existing, false);
        }
    }

    private async Task MarkBookedAsync(string user, string kind, string pref, long bookingId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BuyerUserName == user && b.Kind == kind && b.ProviderRef == pref, ct);
        if (row is null) return;
        row.State = StudioBookingState.Booked;
        row.MindbodyBookingId = bookingId;
        await _db.SaveChangesAsync(ct);
    }

    private Task ReleaseBookingAsync(string user, string kind, string pref) => DeleteBookingRowAsync(user, kind, pref);

    private async Task DeleteBookingRowAsync(string user, string kind, string pref)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.BuyerUserName == user && b.Kind == kind && b.ProviderRef == pref);
        if (row is null) return;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCancellationAsync(string kind, long bookingId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.Kind == kind && c.MindbodyBookingId == bookingId);
        if (row is null) return;
        _db.StudioCancellations.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ActivateClientAsync(string key, string clientId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerUserName == key, ct);
        if (row is null) return;
        row.MindbodyClientId = clientId;
        row.State = StudioClientState.Active;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClientAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.BuyerUserName == key && c.State == StudioClientState.Creating);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static BookingResponse ToResponse(StudioBooking b) =>
        b.Kind == ClassKind
            ? new BookingResponse(b.Kind, b.MindbodyBookingId ?? 0, b.ClassId, null, null, null, b.StartTime, b.EndTime)
            : new BookingResponse(b.Kind, b.MindbodyBookingId ?? 0, null, (int?)ParseRef(b.ProviderRef, 0), ParseRef(b.ProviderRef, 1), null, b.StartTime, b.EndTime);

    private static long? ParseRef(string pref, int idx)
    {
        var parts = pref.Split('|');
        return parts.Length > idx && long.TryParse(parts[idx], out var v) ? v : null;
    }

    // ------------------------------------------------------------------ failure handling

    // SQL Server refuses a second claim with DbUpdateException; the in-memory store throws ArgumentException
    private static bool IsDuplicateKey(Exception ex) =>
        ex is DbUpdateException || (ex is InvalidOperationException or ArgumentException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private static string Key(string user) => user.Trim().ToLowerInvariant();

    private static bool IsClientRefusal(ApiException ex)
    {
        if ((int)ex.StatusCode is < 400 or >= 500) return false;
        var text = ex is ApiException<RawError> raw ? raw.Error.ReadAsString() : string.Empty;
        return text.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase)
            || text.Contains("InvalidClient", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || ex is ApiException { StatusCode: >= HttpStatusCode.InternalServerError }
        || ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    private static async Task<T?> SafeAsync<T>(Func<Task<T?>> read) where T : class
    {
        try { return await read(); }
        catch (Exception ex) when (ex is SdkException or StudioException) { return null; }
    }

    private static async Task<bool?> SafeAsync(Func<Task<bool?>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is SdkException or StudioException) { return null; }
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        try
        {
            return await _gw.BoundedAsync(work, ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Map(ex);
        }
    }

    /// <summary>One mapping from a studio failure to what the caller sees.</summary>
    private StudioException Map(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var code = (int)api.StatusCode;
                var reason = api is ApiException<RawError> raw ? ReasonOf(raw.Error) : null;
                _logger.LogWarning("Studio refused {Method} {Status}: {Reason}", api.Method, code, reason);
                if (code is 401 or 403)
                    return new StudioException(502, "The studio rejected this service's credentials.", null, ex);
                if (code == 429)
                    return new StudioException(503, "The studio is busy. Please try again shortly.", 5, ex);
                if (code is >= 400 and < 500)
                    return new StudioException(code switch { 400 => 400, 404 => 404, _ => 409 }, reason ?? "The studio refused the request.", null, ex);
                return new StudioException(502, "The studio failed to answer correctly.", null, ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio could not be reached. Please try again.", 5, ex);
            default:
                return new StudioException(502, "The studio could not be used right now.", null, ex);
        }
    }

    private static string? ReasonOf(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.TryGetProperty("Message", out var m))
                return m.GetString();
        }
        catch (JsonException) { }
        return null;
    }
}
