using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features on top of the Mindbody SDK. Every provider call goes through <see cref="MindbodyGateway"/>.</summary>
public sealed class StudioService
{
    private const int MaxRangeDays = 31;
    private const int DefaultAheadDays = 7;
    private const int ClassLookupDays = 120;
    private const int FindWindowDays = 365;
    private const int MaxSlots = 2000;
    private static readonly TimeSpan LateCancelWindow = TimeSpan.FromHours(2);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly SiteContext _site;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient client, MindbodyGateway gateway, SiteContext site, Converge converge,
        UserManager<ApplicationUser> users, TimeProvider time, ILogger<StudioService> logger)
    {
        _client = client;
        _gateway = gateway;
        _site = site;
        _converge = converge;
        _users = users;
        _time = time;
        _logger = logger;
    }

    // ---------------------------------------------------------------- time

    // The studio system labels class and visit times with an offset that is not the studio's: the wall clock is
    // the studio's local time. Appointment lists carry UTC wall-clock times. Every time that leaves this service
    // is rebuilt with the studio's real offset.
    private static DateTimeOffset Local(DateTime wall, TimeZoneInfo tz)
    {
        var w = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(w)) w = w.AddHours(1);
        return new DateTimeOffset(w, tz.GetUtcOffset(w));
    }

    private static DateTimeOffset FromUtcWall(DateTime wall, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Utc)), tz);

    private static DateTimeOffset DateArg(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private DateTimeOffset Now(TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), tz);

    private (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, TimeZoneInfo tz)
    {
        var today = DateOnly.FromDateTime(Now(tz).DateTime);
        var f = from ?? today;
        var t = to ?? (from is null ? today.AddDays(DefaultAheadDays) : f.AddDays(DefaultAheadDays));
        if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");
        return (f, t);
    }

    // ---------------------------------------------------------------- classes

    public Task<ListClassesResponse> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        _gateway.Read(async c =>
        {
            var tz = await _site.TimeZone(c);
            var (f, t) = Range(from, to, tz);
            var now = Now(tz);

            var (classes, truncated, total) = await Paging.Walk<Class>(async offset =>
            {
                var r = await _gateway.Call((site, token, cc) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestStartDateTime = DateArg(f),
                    RequestEndDateTime = DateArg(t.AddDays(1)),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = Paging.PageSize,
                    RequestOffset = offset
                }, cancellationToken: cc), c);
                return (r.Classes ?? [], r.PaginationResponse?.TotalResults);
            }, 10);

            var visible = new List<StudioClassDto>();
            foreach (var k in classes)
            {
                if (k.Id is null || k.StartDateTime is null || k.EndDateTime is null) continue;
                var start = Local(k.StartDateTime.Value.DateTime, tz);
                var end = Local(k.EndDateTime.Value.DateTime, tz);
                var day = DateOnly.FromDateTime(start.DateTime);
                if (day < f || day > t) continue;
                if (start <= now) continue;                       // already under way or past
                if (k.IsCanceled == true || k.Active != true) continue;
                if (k.IsAvailable == false) continue;
                if (IsFull(k)) continue;
                visible.Add(new StudioClassDto(k.Id.Value,
                    k.ClassDescription?.Name,
                    k.ClassDescription?.Description,
                    start, end,
                    k.Location is null ? null : new StudioLocationDto(k.Location.Id, k.Location.Name),
                    k.Staff?.DisplayName ?? k.Staff?.Name,
                    SpotsLeft(k)));
            }

            return new ListClassesResponse(Guid.NewGuid())
            {
                Classes = visible.OrderBy(x => x.StartTime).ToList(),
                IsTruncated = truncated,
                TotalResults = total,
                ReturnedCount = visible.Count
            };
        }, ct);

    private static int? SpotsLeft(Class k)
    {
        if (k.WebCapacity is > 0) return Math.Max(0, k.WebCapacity.Value - (k.WebBooked ?? 0));
        if (k.MaxCapacity is > 0) return Math.Max(0, k.MaxCapacity.Value - (k.TotalBooked ?? 0));
        return null;
    }

    private static bool IsFull(Class k) => SpotsLeft(k) == 0;

    // ---------------------------------------------------------------- session times

    public Task<ListSlotsResponse> ListSlots(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) =>
        _gateway.Read(async c =>
        {
            var tz = await _site.TimeZone(c);
            var (f, t) = Range(from, to, tz);
            var type = await AppointmentType(sessionTypeId, c);
            var minutes = type.DefaultTimeLength
                ?? throw new StudioException(422, "That session type has no length, so its times cannot be listed.");

            var r = await _gateway.Call((site, token, cc) => _client.AppointmentApi.GetActiveSessionTimes(
                new GetActiveSessionTimesOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId]
                }, cancellationToken: cc), c);

            // The per-session-type list is complete; the flat one is paginated.
            var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? r.ActiveSessionTimes ?? [];
            var times = raw
                .Select(s => TimeOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var tt) ? (TimeOnly?)tt : null)
                .Where(x => x.HasValue).Select(x => x!.Value).Distinct().OrderBy(x => x).ToList();

            var slots = new List<StudioSlotDto>();
            var truncated = false;
            for (var day = f; day <= t && !truncated; day = day.AddDays(1))
            {
                foreach (var tod in times)
                {
                    if (slots.Count >= MaxSlots) { truncated = true; break; }
                    var wall = day.ToDateTime(tod);
                    if (tz.IsInvalidTime(wall)) continue;
                    var start = Local(wall, tz);
                    slots.Add(new StudioSlotDto(start, Local(wall.AddMinutes(minutes), tz)));
                }
            }

            return new ListSlotsResponse(Guid.NewGuid())
            {
                SessionTypeId = sessionTypeId,
                Slots = slots,
                IsTruncated = truncated,
                ReturnedCount = slots.Count
            };
        }, ct);

    private async Task<SessionType> AppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var types = await _site.SessionTypes(ct);
        var type = types.FirstOrDefault(x => x.Id == sessionTypeId && x.Type?.Value == "Appointment");
        return type ?? throw StudioException.NotFound($"There is no one-to-one session type {sessionTypeId}.");
    }

    // ---------------------------------------------------------------- the shopper as a studio client

    /// <summary>The studio client id for an eShop user: stable, so the client is created once and found again.</summary>
    public static string ClientIdFor(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant()));
        return "esw" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private async Task<string?> FindClient(string clientId, CancellationToken ct)
    {
        var r = await _gateway.Call((site, token, c) => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = site,
            Authorization = token,
            RequestClientIDs = [clientId],
            RequestIncludeInactive = true
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> EnsureClient(string username, StudioClientDetails? details, CancellationToken ct)
    {
        var clientId = ClientIdFor(username);
        if (await FindClient(clientId, ct) is { } existing) return existing;

        var request = await ValidateNewClient(username, clientId, details, ct);
        return await _converge.Once("client:" + clientId,
            c => FindClient(clientId, c),
            async c =>
            {
                var r = await _gateway.Call((site, token, cc) => _client.ClientApi.AddClient(
                    new AddClientOperationRequest { SiteId = site, Authorization = token, Body = request }, cancellationToken: cc), c);
                // "PartialSuccess" means the client exists but something else was refused: carry on with it.
                return r.Client?.Id
                    ?? throw new StudioException(422, "The studio could not create your client record.");
            }, ct);
    }

    private async Task<AddClientRequest> ValidateNewClient(string username, string clientId, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("client.firstName", d?.FirstName);
        Need("client.lastName", d?.LastName);
        Need("client.addressLine1", d?.AddressLine1);
        Need("client.city", d?.City);
        Need("client.state", d?.State);
        Need("client.postalCode", d?.PostalCode);
        Need("client.mobilePhone", d?.MobilePhone);
        Need("client.referredBy", d?.ReferredBy);
        if (d?.BirthDate is null) missing.Add("client.birthDate");
        if (d?.HomeLocationId is null) missing.Add("client.homeLocationId");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking: the studio needs " + string.Join(", ", missing) + ".");

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (d!.BirthDate!.Value > today || d.BirthDate.Value.Year < 1900)
            throw StudioException.BadRequest("client.birthDate is not a valid date of birth.");

        var locations = await _site.Locations(ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw StudioException.BadRequest("client.homeLocationId must be one of: " +
                string.Join(", ", locations.Select(l => $"{l.Id} ({l.Name})")) + ".");

        var referrals = await _site.ReferralTypes(ct);
        var referral = referrals.FirstOrDefault(x => string.Equals(x, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("client.referredBy must be one of: " + string.Join(", ", referrals) + ".");

        string? email = username.Contains('@') ? username : null;
        if (email is null)
        {
            var user = await _users.FindByNameAsync(username);
            email = user?.Email;
        }

        return new AddClientRequest
        {
            NewId = clientId,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = DateArg(d.BirthDate.Value),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId }
        };
    }

    // ---------------------------------------------------------------- classes: book

    private async Task<Class> FindClass(int classId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(Now(tz).DateTime);
        var r = await _gateway.Call((site, token, c) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = site,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = DateArg(today.AddDays(-1)),
            RequestEndDateTime = DateArg(today.AddDays(ClassLookupDays)),
            RequestLimit = Paging.PageSize
        }, cancellationToken: c), ct);
        return r.Classes?.FirstOrDefault(x => x.Id == classId && x.StartDateTime.HasValue)
               ?? throw StudioException.NotFound($"There is no class {classId} in the timetable.");
    }

    /// <summary>A shopper books a class for themselves.</summary>
    public Task<BookingRecord> BookClass(string username, BookClassRequest request) =>
        _gateway.Write(async c =>
        {
            var tz = await _site.TimeZone(c);
            var k = await FindClass(request.ClassId, tz, c);
            if (k.IsCanceled == true || k.Active != true) throw StudioException.NotFound($"There is no class {request.ClassId} to book.");
            var start = Local(k.StartDateTime!.Value.DateTime, tz);
            if (start <= Now(tz)) throw StudioException.Conflict("That class has already started.");
            if (IsFull(k)) throw StudioException.Conflict("That class is full.");

            var clientId = await EnsureClient(username, request.Client, c);
            return await PlaceInClass(clientId, k, tz, c);
        });

    /// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
    public Task<BookingRecord> AdminBookClass(string shopper, int classId) =>
        _gateway.Write(async c =>
        {
            var tz = await _site.TimeZone(c);
            var k = await FindClass(classId, tz, c);
            if (k.IsCanceled == true) throw StudioException.Conflict("That class is cancelled.");
            if (Local(k.StartDateTime!.Value.DateTime, tz) <= Now(tz)) throw StudioException.Conflict("That class has already started.");

            var clientId = await FindClient(ClientIdFor(shopper), c)
                ?? throw StudioException.NotFound($"'{shopper}' has no studio client yet: they must make a first booking themselves.");
            return await PlaceInClass(clientId, k, tz, c);
        });

    private Task<BookingRecord> PlaceInClass(string clientId, Class k, TimeZoneInfo tz, CancellationToken ct)
    {
        var classId = k.Id!.Value;
        var day = DateOnly.FromDateTime(k.StartDateTime!.Value.DateTime);
        return _converge.Once($"class:{clientId}:{classId}",
            async c => (await Schedule(clientId, day, day.AddDays(1), c, tz)).FirstOrDefault(v => v.ClassId == classId),
            async c =>
            {
                var r = await _gateway.Call((site, token, cc) => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId }
                }, cancellationToken: cc), c);
                var v = r.Visit;
                if (v?.Id is null || v.StartDateTime is null) throw new StudioException(503, "The studio's answer could not be read. Please try again.", true);
                var start = Local(v.StartDateTime.Value.DateTime, tz);
                var end = v.EndDateTime is null ? Local(k.EndDateTime!.Value.DateTime, tz) : Local(v.EndDateTime.Value.DateTime, tz);
                return new BookingRecord(v.Id.Value, classId, null, start, end);
            }, ct);
    }

    private async Task<List<BookingRecord>> Schedule(string clientId, DateOnly from, DateOnly to, CancellationToken ct, TimeZoneInfo tz)
    {
        var (visits, truncated, _) = await Paging.Walk<VisitWithWaitlistInfo>(async offset =>
        {
            var r = await _gateway.Call((site, token, c) => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DateArg(from),
                RequestEndDate = DateArg(to),
                RequestLimit = Paging.PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Visits ?? [], r.PaginationResponse?.TotalResults);
        }, 20);
        if (truncated) throw new StudioException(503, "The studio's booking list could not be read completely. Please try again.", true);

        return visits
            .Where(v => v.Id.HasValue && v.ClassId.HasValue && v.StartDateTime.HasValue
                        && v.AppointmentStatus?.Value is not ("Cancelled" or "LateCancelled") && v.LateCancelled != true)
            .Select(v => new BookingRecord(v.Id!.Value, v.ClassId, null,
                Local(v.StartDateTime!.Value.DateTime, tz),
                Local((v.EndDateTime ?? v.StartDateTime).Value.DateTime, tz)))
            .ToList();
    }

    // ---------------------------------------------------------------- appointments: book

    public Task<BookingRecord> BookAppointment(string username, BookAppointmentRequest request) =>
        _gateway.Write(async c =>
        {
            if (request.StartTime is null) throw StudioException.BadRequest("startTime is required.");
            var tz = await _site.TimeZone(c);
            var type = await AppointmentType(request.SessionTypeId, c);
            var start = TimeZoneInfo.ConvertTime(request.StartTime.Value, tz);
            if (start <= Now(tz)) throw StudioException.Conflict("That time has already passed.");

            var candidates = await Availabilities(request, start, c);
            var clientId = await EnsureClient(username, request.Client, c);
            var day = DateOnly.FromDateTime(start.DateTime);

            // Done before, by any trainer: that is the success (a repeat, or a call that dropped after the provider acted).
            async Task<BookingRecord?> Find(CancellationToken cc) =>
                (await Appointments(clientId, day.AddDays(-1), day.AddDays(1), tz, cc))
                    .FirstOrDefault(a => a.SessionTypeId == request.SessionTypeId && a.Start.UtcDateTime == start.UtcDateTime)?.Record;

            ApiException? refusal = null;
            foreach (var slot in candidates)
            {
                var staffId = slot.Staff!.Id!.Value;
                var locationId = slot.Location!.Id!.Value;
                var key = $"appt:{clientId}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
                var partnerId = "esw" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 12).ToLowerInvariant();
                try
                {
                    return await _converge.Once(key, Find, async cc =>
                    {
                        var r = await _gateway.Call((site, token, ccc) => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = site,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = locationId,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = staffId,
                                StartDateTime = start,
                                PartnerExternalId = partnerId,
                                ApplyPayment = false
                            }
                        }, cancellationToken: ccc), cc);
                        var a = r.Appointment;
                        if (a?.Id is null) throw new StudioException(503, "The studio's answer could not be read. Please try again.", true);
                        var s = a.StartDateTime is null ? start : TimeZoneInfo.ConvertTime(a.StartDateTime.Value, tz);
                        var e = a.EndDateTime is null ? s.AddMinutes(type.DefaultTimeLength ?? 0) : TimeZoneInfo.ConvertTime(a.EndDateTime.Value, tz);
                        return new BookingRecord(a.Id.Value, null, request.SessionTypeId, s, e);
                    }, c);
                }
                catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode is >= 400 and < 500 and not 401 and not 403 and not 429)
                {
                    // This trainer cannot take it (the studio can still refuse an offered time): try the next one.
                    refusal ??= ex;
                }
            }
            throw refusal!;
        });

    /// <summary>
    /// The session start, trainer and location must come from an availability the studio offers.
    /// Returns every trainer free at that start, one per trainer and location, in a stable order.
    /// </summary>
    private async Task<List<Availability>> Availabilities(BookAppointmentRequest request, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _, _) = await Paging.Walk<Availability>(async offset =>
        {
            var r = await _gateway.Call((site, token, c) => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = site,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = DateArg(day),
                RequestEndDate = DateArg(day.AddDays(1)),
                RequestStaffIds = request.StaffId is null ? null : [request.StaffId.Value],
                RequestLocationIds = request.LocationId is null ? null : [request.LocationId.Value],
                RequestLimit = Paging.PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Availabilities ?? [], r.PaginationResponse?.TotalResults);
        }, 5);

        var matches = items
            .Where(a => a.Staff?.Id != null && a.Location?.Id != null && a.StartDateTime != null)
            .Where(a => request.StaffId is null || a.Staff!.Id == request.StaffId)
            .Where(a => request.LocationId is null || a.Location!.Id == request.LocationId)
            .Where(a => a.StartDateTime!.Value <= start && start <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value))
            .GroupBy(a => (a.Staff!.Id, a.Location!.Id))
            .Select(g => g.First())
            .OrderBy(a => a.Staff!.Id)
            .Take(5)
            .ToList();
        return matches.Count > 0 ? matches : throw StudioException.Conflict("No trainer is free at that time for that session.");
    }

    private sealed record AppointmentRow(long Id, int? SessionTypeId, long? StaffId, DateTimeOffset Start, BookingRecord Record);

    private async Task<List<AppointmentRow>> Appointments(string clientId, DateOnly from, DateOnly to, TimeZoneInfo tz, CancellationToken ct)
    {
        var (items, truncated, _) = await Paging.Walk<Appointment>(async offset =>
        {
            var r = await _gateway.Call((site, token, c) => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DateArg(from),
                RequestEndDate = DateArg(to),
                RequestLimit = Paging.PageSize,
                RequestOffset = offset
            }, cancellationToken: c), ct);
            return (r.Appointments ?? [], r.PaginationResponse?.TotalResults);
        }, 20);
        if (truncated) throw new StudioException(503, "The studio's booking list could not be read completely. Please try again.", true);

        return items
            .Where(a => a.Id.HasValue && a.StartDateTime.HasValue
                        && a.ClientId == clientId
                        && a.Status?.Value is not ("Cancelled" or "LateCancelled"))
            .Select(a =>
            {
                // This list carries UTC wall-clock times.
                var s = FromUtcWall(a.StartDateTime!.Value.DateTime, tz);
                var e = a.EndDateTime.HasValue ? FromUtcWall(a.EndDateTime.Value.DateTime, tz) : s;
                return new AppointmentRow(a.Id!.Value, a.SessionTypeId, a.StaffId, s,
                    new BookingRecord(a.Id.Value, null, a.SessionTypeId, s, e));
            })
            .ToList();
    }

    // ---------------------------------------------------------------- cancel

    public Task CancelClassBooking(string username, long bookingId) =>
        _gateway.Write<bool>(async c =>
        {
            var tz = await _site.TimeZone(c);
            var clientId = await FindClient(ClientIdFor(username), c)
                ?? throw StudioException.NotFound("You have no studio bookings.");
            var today = DateOnly.FromDateTime(Now(tz).DateTime);

            async Task<BookingRecord?> Find(CancellationToken cc) =>
                (await Schedule(clientId, today.AddDays(-1), today.AddDays(FindWindowDays), cc, tz)).FirstOrDefault(v => v.Id == bookingId);

            var booking = await Find(c);
            if (booking is null) return true;                      // already gone: the cancel is done
            var late = CheckCancelWindow(booking.Start, Now(tz));

            await CancelAndVerify(Find, async cc =>
                await _gateway.Call((site, token, ccc) => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = (int)booking.Id,
                        LateCancel = late
                    }
                }, cancellationToken: ccc), cc), c);
            return true;
        });

    public Task CancelAppointmentBooking(string username, long bookingId) =>
        _gateway.Write<bool>(async c =>
        {
            var tz = await _site.TimeZone(c);
            var clientId = await FindClient(ClientIdFor(username), c)
                ?? throw StudioException.NotFound("You have no studio bookings.");
            var today = DateOnly.FromDateTime(Now(tz).DateTime);

            async Task<AppointmentRow?> Find(CancellationToken cc) =>
                (await Appointments(clientId, today.AddDays(-1), today.AddDays(FindWindowDays), tz, cc)).FirstOrDefault(a => a.Id == bookingId);

            var booking = await Find(c);
            if (booking is null) return true;
            var late = CheckCancelWindow(booking.Start, Now(tz));

            await CancelAndVerify(Find, async cc =>
                await _gateway.Call((site, token, ccc) => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = late ? "latecancel" : "cancel" }
                }, cancellationToken: ccc), cc), c);
            return true;
        });

    private static bool CheckCancelWindow(DateTimeOffset start, DateTimeOffset now)
    {
        if (start <= now) throw StudioException.Conflict("That booking has already started and can no longer be cancelled.");
        return start - now < LateCancelWindow;
    }

    /// <summary>
    /// The provider's answer to a cancel is not always readable and a call can drop after it acted, so the
    /// outcome is settled by looking at the booking again: gone is the success.
    /// </summary>
    private static async Task CancelAndVerify<TFound>(Func<CancellationToken, Task<TFound?>> find,
        Func<CancellationToken, Task> cancel, CancellationToken ct) where TFound : class
    {
        try
        {
            await cancel(ct);
        }
        catch (Exception ex) when (Converge.IsRefusalOrDrop(ex))
        {
            if (await find(ct) is not null) throw;
        }
    }

    // ---------------------------------------------------------------- trainers

    public Task<ListTrainersResponse> ListTrainers(CancellationToken ct) =>
        _gateway.Read(async c =>
        {
            var (staff, truncated, total) = await Paging.Walk<Staff>(async offset =>
            {
                var r = await _gateway.Call((site, token, cc) => _client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestIncludeInactive = true,
                    RequestLimit = Paging.PageSize,
                    RequestOffset = offset
                }, cancellationToken: cc), c);
                return (r.StaffMembers ?? [], r.PaginationResponse?.TotalResults);
            }, 50);

            return new ListTrainersResponse(Guid.NewGuid())
            {
                Trainers = staff
                    .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
                    .OrderBy(s => s.SortOrder).ThenBy(s => s.LastName).ThenBy(s => s.FirstName)
                    .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName,
                        s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                        s.Address, s.City, s.State, s.PostalCode, s.Country,
                        s.Bio, s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor, s.IsMale))
                    .ToList(),
                IsTruncated = truncated,
                TotalResults = total
            };
        }, ct);
}
