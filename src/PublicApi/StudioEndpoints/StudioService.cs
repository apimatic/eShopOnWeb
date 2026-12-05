using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features: every Mindbody call goes through <see cref="MindbodyGateway"/>.</summary>
public class StudioService
{
    private const int MaxRangeDays = 366;

    private readonly MindbodyGateway _gw;
    private readonly StudioSiteFacts _facts;
    private readonly StudioLocks _locks;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, StudioSiteFacts facts, StudioLocks locks, CatalogContext db, ILogger<StudioService> logger)
    {
        _gw = gw;
        _facts = facts;
        _locks = locks;
        _db = db;
        _logger = logger;
    }

    private string SiteId => _gw.SiteId;

    // ------------------------------------------------------------------ classes

    public async Task<StudioClassesDto> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var tz = await _facts.GetTimeZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        var (fromDate, toDate) = ParseRange(from, to, today, today.AddDays(7));

        var classes = await _gw.ReadAllAsync<Class>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestStartDateTime = StudioSiteFacts.DateParam(fromDate, tz),
                RequestEndDateTime = StudioSiteFacts.DateParam(toDate, tz),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var now = DateTimeOffset.UtcNow;
        var list = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var cl in classes)
        {
            if (!IsAttendable(cl, tz, now, out var start, out var end)) continue;
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < fromDate || day > toDate) continue;
            list.Add((start, ToClassDto(cl, start, end)));
        }
        return new StudioClassesDto(list.DistinctBy(x => x.Dto.ClassId).OrderBy(x => x.Start).Select(x => x.Dto).ToList());
    }

    private static bool IsAttendable(Class cl, TimeZoneInfo tz, DateTimeOffset now, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (cl.Id is null || cl.StartDateTime is null || cl.EndDateTime is null) return false;
        start = StudioSiteFacts.FromSiteWallClock(cl.StartDateTime.Value, tz);
        end = StudioSiteFacts.FromSiteWallClock(cl.EndDateTime.Value, tz);
        if (cl.IsCanceled == true) return false;
        if (cl.Active == false) return false;
        if (cl.IsAvailable == false) return false;
        if (start <= now) return false;
        if (cl.MaxCapacity is { } max && cl.TotalBooked is { } booked && booked >= max) return false;
        if (cl.WebCapacity is { } web && (web <= 0 || (cl.WebBooked ?? 0) >= web)) return false;
        return true;
    }

    private static StudioClassDto ToClassDto(Class cl, DateTimeOffset start, DateTimeOffset end)
    {
        int? left = cl.WebCapacity is { } w ? Math.Max(0, w - (cl.WebBooked ?? 0)) : null;
        return new StudioClassDto(cl.Id!.Value, cl.ClassDescription?.Name, cl.ClassDescription?.Description, start, end,
            cl.Location?.Id, cl.Location?.Name, cl.Staff?.Id, cl.Staff?.DisplayName ?? cl.Staff?.Name, left);
    }

    private async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var tz = await _facts.GetTimeZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        var found = await _gw.ReadAllAsync<Class>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClassIds = [classId],
                RequestStartDateTime = StudioSiteFacts.DateParam(today.AddDays(-1), tz),
                RequestEndDateTime = StudioSiteFacts.DateParam(today.AddDays(400), tz),
                RequestSchedulingWindow = false,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);
        return found.FirstOrDefault(c => c.Id == classId);
    }

    // ------------------------------------------------------------------ slots

    public async Task<StudioSlotsDto> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        var tz = await _facts.GetTimeZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw StudioException.BadRequest("from and to dates (yyyy-MM-dd) are required.");
        var (fromDate, toDate) = ParseRange(from, to, today, today);

        var type = await GetBookableSessionTypeAsync(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? 0;
        if (length <= 0) throw StudioException.Unprocessable("The session type has no length configured.");

        var times = await GetSessionTimesAsync(sessionTypeId.Value, ct);
        var slots = new List<StudioSlotDto>();
        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = DateTime.SpecifyKind(day.ToDateTime(t), DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(wall)) continue;
                var start = new DateTimeOffset(wall, tz.GetUtcOffset(wall));
                slots.Add(new StudioSlotDto(start, start.AddMinutes(length)));
            }
        }
        return new StudioSlotsDto(sessionTypeId.Value, type.Name, slots);
    }

    private async Task<SessionType> GetBookableSessionTypeAsync(int id, CancellationToken ct)
    {
        var types = await _facts.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id);
        if (type is null || type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.NotFound($"Session type {id} is not a bookable one-to-one session type.");
        return type;
    }

    private async Task<List<TimeOnly>> GetSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: c), ct);
        // The per-type list is the complete set (never paged); the top-level list is paged and not used.
        var set = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (set is null)
            throw StudioException.Unprocessable("The studio has no session times for that session type.");
        var result = new List<TimeOnly>();
        foreach (var s in set)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t)) result.Add(t);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ------------------------------------------------------------------ studio client

    private static string NormaliseEmail(string? userName)
    {
        var email = userName?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || !email.Contains('@'))
            throw StudioException.BadRequest("Your account has no e-mail address, which the studio needs to identify you.");
        return email;
    }

    /// <summary>Finds the studio client for an e-mail, creating it once when details are given.</summary>
    private async Task<string> ResolveClientAsync(string email, StudioClientDetails? details, bool allowCreate, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("client:" + email, ct);

        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Email == email, ct);
        if (row is { Status: StudioClientStatus.Active, MindbodyClientId: not null }) return row.MindbodyClientId;

        var created = false;
        if (row is null)
        {
            // Claim first: the primary key refuses a second claim from another instance.
            row = new StudioClient { Email = email };
            _db.StudioClients.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                created = true;
            }
            catch (DbUpdateException)
            {
                _db.Entry(row).State = EntityState.Detached;
                row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Email == email, ct);
                if (row is { Status: StudioClientStatus.Active, MindbodyClientId: not null }) return row.MindbodyClientId;
                throw StudioException.Conflict("Your studio profile is being created; try again in a moment.");
            }
        }

        try
        {
            var matches = await FindClientsByEmailAsync(email, ct);
            string clientId;
            if (matches.Count > 1)
                throw StudioException.Conflict("More than one studio client uses your e-mail address; please contact the studio.");
            if (matches.Count == 1)
            {
                if (matches[0].Active == false)
                    throw StudioException.Unprocessable("Your studio profile is inactive; please contact the studio.");
                clientId = matches[0].Id!;
            }
            else
            {
                if (!allowCreate || details is null)
                    throw StudioException.Unprocessable("The shopper has no studio client record.");
                clientId = await CreateClientAsync(email, details, ct);
            }
            row.MindbodyClientId = clientId;
            row.Status = StudioClientStatus.Active;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client {ClientId} linked ({Created})", clientId, created ? "claim new" : "claim reused");
            return clientId;
        }
        catch
        {
            // Release the claim when the client was not created, so the next attempt can start over.
            if (row.Status != StudioClientStatus.Active)
            {
                try
                {
                    _db.StudioClients.Remove(row);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    _db.ChangeTracker.Clear();
                }
            }
            throw;
        }
    }

    private async Task<List<ClientWithSuspensionInfo>> FindClientsByEmailAsync(string email, CancellationToken ct)
    {
        var all = await _gw.ReadAllAsync<ClientWithSuspensionInfo>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Clients, r.PaginationResponse);
        }, ct);
        return all.Where(c => string.Equals(c.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Id)).ToList();
    }

    private async Task<string> CreateClientAsync(string email, StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > DateOnly.FromDateTime(DateTime.UtcNow) || birth.Year < 1900)
            throw StudioException.BadRequest("birthDate must be a past date formatted yyyy-MM-dd.");

        var locations = await _facts.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _facts.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var required = await _facts.GetRequiredClientFieldsAsync(ct);
        var known = new[] { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" };
        var unmet = required.Where(f => !known.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unmet.Count > 0)
            throw StudioException.Unprocessable("The studio requires more client details than this app can collect: " + string.Join(", ", unmet) + ".");

        var local = email[..email.IndexOf('@')];
        var body = new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = UtcMidnight(birth),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId },
        };

        try
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = body,
            }, cancellationToken: c), ct, write: true);
            if (string.IsNullOrEmpty(r.Client?.Id))
                throw new StudioOutcomeUnknownException(HttpStatusCode.BadGateway, "The studio did not confirm the new client.", new InvalidOperationException("AddClient returned no client id"));
            return r.Client.Id;
        }
        catch (StudioOutcomeUnknownException ex)
        {
            // The client may have been created: look it up by e-mail instead of reporting a failure.
            var found = await FindClientsByEmailAsync(email, CancellationToken.None);
            if (found.Count == 1) return found[0].Id!;
            throw new StudioException(ex.Status, "The studio could not create your profile; please try again.", ex);
        }
    }

    // ------------------------------------------------------------------ class booking

    public Task<(StudioBookingDto Booking, bool Created)> BookClassAsync(string? userName, BookClassBody body, CancellationToken ct)
    {
        if (body.ClassId is null) throw StudioException.BadRequest("classId is required.");
        return BookClassCoreAsync(NormaliseEmail(userName), body.ClassId.Value, body, admin: false, ct);
    }

    public Task<(StudioBookingDto Booking, bool Created)> AdminBookClassAsync(AdminBookClassBody body, CancellationToken ct)
    {
        if (body.ClassId is null) throw StudioException.BadRequest("classId is required.");
        var email = NormaliseEmail(body.ShopperEmail ?? body.Shopper);
        return BookClassCoreAsync(email, body.ClassId.Value, body, admin: true, ct);
    }

    private async Task<(StudioBookingDto, bool)> BookClassCoreAsync(string email, int classId, StudioClientDetails details, bool admin, CancellationToken ct)
    {
        var clientId = await ResolveClientAsync(email, details, allowCreate: !admin || details.AnyProvided, ct);
        var key = $"class:{email}:{classId}";
        using var _ = await _locks.AcquireAsync(key, ct);

        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);
        if (existing is { Status: StudioBookingStatus.Completed or StudioBookingStatus.Cancelling })
            return (ToBookingDto(existing), false);

        var tz = await _facts.GetTimeZoneAsync(ct);
        var cl = await FindClassAsync(classId, ct)
                 ?? throw StudioException.NotFound($"Class {classId} was not found in the timetable.");
        if (cl.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (!IsAttendable(cl, tz, DateTimeOffset.UtcNow, out var start, out var end))
        {
            if (!admin) throw StudioException.Conflict("That class is not open for booking (it is full, not bookable online or already started).");
            start = cl.StartDateTime is { } s0 ? StudioSiteFacts.FromSiteWallClock(s0, tz) : default;
            end = cl.EndDateTime is { } e0 ? StudioSiteFacts.FromSiteWallClock(e0, tz) : default;
        }

        var claim = await ClaimAsync(existing, key, "class", email, clientId, classId, start, end, ct);

        // Already on the client's studio schedule (an earlier attempt that never heard back, or a booking this app lost
        // track of): hand that booking back instead of booking twice.
        {
            var visit = await FindClassVisitAsync(clientId, classId, start, ct);
            if (visit?.Id is { } vid) return (await CompleteAsync(claim, vid, ct), false);
        }

        try
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false, SendEmail = false },
            }, cancellationToken: c), ct, write: true);
            var id = r.Visit?.Id ?? throw new StudioOutcomeUnknownException(HttpStatusCode.BadGateway,
                "The studio did not confirm the booking.", new InvalidOperationException("AddClientToClass returned no visit id"));
            var dto = await CompleteAsync(claim, id, ct);
            _logger.LogInformation("Class {ClassId} booked for studio client {ClientId} as {BookingId}", classId, clientId, id);
            return (dto, true);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            var visit = await FindClassVisitAsync(clientId, classId, start, CancellationToken.None);
            if (visit?.Id is { } vid) return (await CompleteAsync(claim, vid, ct), true);
            await ReleaseAsync(claim, existing);
            throw new StudioException(ex.Status, "The studio did not confirm the booking; nothing was booked, please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim, existing);
            throw;
        }
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, CancellationToken ct,
        bool throwOnReadFailure = false, long? visitId = null)
    {
        try
        {
            var visits = await ReadScheduleAsync(clientId, start.AddDays(-1), start.AddDays(1), ct);
            return visits.FirstOrDefault(v => v.ClassId == classId && (visitId is null || v.Id == visitId) && v.LateCancelled != true
                                              && v.AppointmentStatus?.Is("Cancelled") != true);
        }
        catch (StudioException ex) when (!throwOnReadFailure)
        {
            _logger.LogWarning(ex, "Could not re-read the client schedule while settling a class booking");
            return null;
        }
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var tz = await _facts.GetTimeZoneAsync(ct);
        var fromDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, tz).DateTime);
        var toDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, tz).DateTime);
        return await _gw.ReadAllAsync<VisitWithWaitlistInfo>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioSiteFacts.DateParam(fromDay, tz),
                RequestEndDate = StudioSiteFacts.DateParam(toDay, tz),
                RequestIncludeWaitlistEntries = false,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Visits, r.PaginationResponse);
        }, ct);
    }

    // ------------------------------------------------------------------ appointment booking

    public async Task<(StudioBookingDto Booking, bool Created)> BookAppointmentAsync(string? userName, BookAppointmentBody body, CancellationToken ct)
    {
        if (body.SessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (body.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 date-time with UTC offset).");
        var email = NormaliseEmail(userName);
        var typeId = body.SessionTypeId.Value;
        var start = body.StartTime.Value;

        var clientId = await ResolveClientAsync(email, body, allowCreate: true, ct);
        var key = $"appt:{email}:{typeId}:{start.UtcDateTime:yyyyMMddHHmm}";
        using var _ = await _locks.AcquireAsync(key, ct);

        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);
        if (existing is { Status: StudioBookingStatus.Completed or StudioBookingStatus.Cancelling })
            return (ToBookingDto(existing), false);

        var tz = await _facts.GetTimeZoneAsync(ct);
        var type = await GetBookableSessionTypeAsync(typeId, ct);
        var length = type.DefaultTimeLength ?? 0;
        if (length <= 0) throw StudioException.Unprocessable("The session type has no length configured.");
        if (start <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("startTime must be in the future.");

        // The start must be one of the session type's start times...
        var wall = TimeZoneInfo.ConvertTime(start, tz);
        var times = await GetSessionTimesAsync(typeId, ct);
        if (!times.Contains(TimeOnly.FromDateTime(wall.DateTime)) || wall.Second != 0)
            throw StudioException.BadRequest("startTime is not one of the session start times for that session type.");

        // ...and fall inside a trainer's bookable availability.
        var day = DateOnly.FromDateTime(wall.DateTime);
        var availabilities = await _gw.ReadAllAsync<Availability>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestSessionTypeIds = [typeId],
                RequestStartDate = StudioSiteFacts.DateParam(day, tz),
                RequestEndDate = StudioSiteFacts.DateParam(day, tz),
                RequestIncludeResourceAvailability = type.ResourceRequired == true ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

        var match = availabilities.FirstOrDefault(a =>
            a.StartDateTime is not null && a.BookableEndDateTime is not null &&
            (body.StaffId is null || a.Staff?.Id == body.StaffId) &&
            a.StartDateTime.Value <= start && start <= a.BookableEndDateTime.Value);
        if (match?.Staff?.Id is null || match.Location?.Id is null)
            throw StudioException.Conflict("No trainer is available to start that session at that time.");

        List<int>? resources = null;
        if (type.ResourceRequired == true)
        {
            var res = match.ResourceAvailabilities?.Select(r => r.ResourceId).FirstOrDefault(i => i is not null);
            if (res is null) throw StudioException.Conflict("No room is available for that session at that time.");
            resources = [res.Value];
        }

        var claim = await ClaimAsync(existing, key, "appointment", email, clientId, typeId, start, start.AddMinutes(length), ct);

        {
            var found = await FindAppointmentAsync(clientId, typeId, start, day, tz, ct);
            if (found?.Id is { } fid) return (await CompleteAsync(claim, fid, ct), false);
        }

        try
        {
            var r = await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = match.Location.Id.Value,
                    SessionTypeId = typeId,
                    StaffId = match.Staff.Id,
                    // Mindbody takes the site's wall clock and ignores the offset, so send the wall clock as UTC.
                    StartDateTime = StudioSiteFacts.ToSiteWallClockAsUtc(start, tz),
                    ApplyPayment = false,
                    SendEmail = false,
                    ResourceIds = resources,
                },
            }, cancellationToken: c), ct, write: true);
            var id = r.Appointment?.Id ?? throw new StudioOutcomeUnknownException(HttpStatusCode.BadGateway,
                "The studio did not confirm the booking.", new InvalidOperationException("AddAppointment returned no appointment id"));
            var dto = await CompleteAsync(claim, id, ct);
            _logger.LogInformation("Appointment booked for studio client {ClientId} as {BookingId}", clientId, id);
            return (dto, true);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            var found = await FindAppointmentAsync(clientId, typeId, start, day, tz, CancellationToken.None);
            if (found?.Id is { } fid) return (await CompleteAsync(claim, fid, ct), true);
            await ReleaseAsync(claim, existing);
            throw new StudioException(ex.Status, "The studio did not confirm the booking; nothing was booked, please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim, existing);
            throw;
        }
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int typeId, DateTimeOffset start, DateOnly day, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            var list = await _gw.ReadAllAsync<Appointment>(async (token, limit, offset, c) =>
            {
                var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = StudioSiteFacts.DateParam(day, tz),
                    RequestEndDate = StudioSiteFacts.DateParam(day, tz),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: c);
                return (r.Appointments, r.PaginationResponse);
            }, ct);
            return list.FirstOrDefault(a => a.SessionTypeId == typeId && a.StartDateTime is not null &&
                                            StudioSiteFacts.FromSiteWallClock(a.StartDateTime.Value, tz) == start &&
                                            a.Status?.Is("Cancelled") != true && a.Status?.Is("LateCancelled") != true);
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read appointments while settling a booking");
            return null;
        }
    }

    // ------------------------------------------------------------------ cancel

    public async Task<StudioCancelDto> CancelClassBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var email = NormaliseEmail(userName);
        var (row, clientId) = await FindOwnedBookingAsync(email, "class", bookingId, ct);
        using var _ = await _locks.AcquireAsync(row.Key, ct);
        await _db.Entry(row).ReloadAsync(ct);
        if (row.Status == StudioBookingStatus.Cancelled) return new StudioCancelDto(bookingId, "Cancelled");

        var start = row.StartTime ?? DateTimeOffset.UtcNow;
        var previous = row.Status;
        row.Status = StudioBookingStatus.Cancelling;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        try
        {
            // No longer on the studio schedule: an earlier attempt already cancelled it (its answer was lost).
            var present = await FindClassVisitAsync(clientId, row.MindbodyClassId, start, ct, throwOnReadFailure: true, visitId: bookingId);
            if (present is not null) await RemoveFromClassAsync(clientId, row.MindbodyClassId, bookingId, start, ct);
        }
        catch (StudioException)
        {
            // Nothing confirmed: the booking stays in place and the shopper can try again.
            row.Status = previous;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        row.Status = StudioBookingStatus.Cancelled;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new StudioCancelDto(bookingId, "Cancelled");
    }

    private async Task RemoveFromClassAsync(string clientId, int classId, long bookingId, DateTimeOffset start, CancellationToken ct)
    {
        try
        {
            await _gw.CallAsync((token, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = (int)bookingId, SendEmail = false },
            }, cancellationToken: c), ct, write: true);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            // The connection failed (or the answer could not be read) after Mindbody may have acted: re-read the schedule.
            var still = await FindClassVisitAsync(clientId, classId, start, CancellationToken.None, throwOnReadFailure: true, visitId: bookingId);
            if (still is not null)
                throw new StudioException(ex.Status, "The studio did not confirm the cancellation; the booking is still in place, please try again.", ex);
        }
    }

    public async Task<StudioCancelDto> CancelAppointmentBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var email = NormaliseEmail(userName);
        var (row, clientId) = await FindOwnedBookingAsync(email, "appointment", bookingId, ct);
        using var _ = await _locks.AcquireAsync(row.Key, ct);
        await _db.Entry(row).ReloadAsync(ct);
        if (row.Status == StudioBookingStatus.Cancelled) return new StudioCancelDto(bookingId, "Cancelled");

        var tz = await _facts.GetTimeZoneAsync(ct);
        var start = row.StartTime ?? DateTimeOffset.UtcNow;
        var previous = row.Status;
        row.Status = StudioBookingStatus.Cancelling;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        try
        {
            // A cancelled appointment drops out of the studio's list, so "not there" after a complete read means cancelled.
            var current = await FindAppointmentByIdAsync(clientId, bookingId, start, tz, ct);
            if (current is not null && !IsCancelled(current))
                await CancelAppointmentAtStudioAsync(clientId, bookingId, start, tz, ct);
        }
        catch (StudioException)
        {
            row.Status = previous;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        row.Status = StudioBookingStatus.Cancelled;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new StudioCancelDto(bookingId, "Cancelled");
    }

    private static bool IsCancelled(Appointment a) => a.Status?.Is("Cancelled") == true || a.Status?.Is("LateCancelled") == true;

    private async Task CancelAppointmentAtStudioAsync(string clientId, long bookingId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            await _gw.CallAsync((token, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
            }, cancellationToken: c), ct, write: true);
        }
        catch (StudioOutcomeUnknownException ex)
        {
            var found = await FindAppointmentByIdAsync(clientId, bookingId, start, tz, CancellationToken.None);
            if (found is not null && !IsCancelled(found))
                throw new StudioException(ex.Status, "The studio did not confirm the cancellation; please try again.", ex);
        }
    }

    /// <summary>Reads one appointment of a client; a failed read is an error, never "not there".</summary>
    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, long bookingId, DateTimeOffset start, TimeZoneInfo tz, CancellationToken ct)
    {
        var fromDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, tz).DateTime).AddDays(-1);
        var toDay = fromDay.AddDays(2);
        var list = await _gw.ReadAllAsync<Appointment>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioSiteFacts.DateParam(fromDay, tz),
                RequestEndDate = StudioSiteFacts.DateParam(toDay, tz),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        return list.FirstOrDefault(a => a.Id == bookingId);
    }

    /// <summary>The booking must belong to the caller: recorded by this app for the caller's e-mail, or, for a booking
    /// made elsewhere, present on the caller's own studio schedule. Anything else is "not found" (no existence leak).</summary>
    private async Task<(StudioBooking Row, string ClientId)> FindOwnedBookingAsync(string email, string kind, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.BookingId == bookingId && b.Owner == email, ct);
        if (row is not null) return (row, row.MindbodyClientId);

        string clientId;
        try
        {
            clientId = await ResolveClientAsync(email, null, allowCreate: false, ct);
        }
        catch (StudioException ex) when ((int)ex.Status == 422)
        {
            throw StudioException.NotFound("Booking not found.");
        }

        var tz = await _facts.GetTimeZoneAsync(ct);
        var today = DateTimeOffset.UtcNow;
        var visits = await ReadScheduleAsync(clientId, today.AddDays(-1), today.AddDays(400), ct);
        if (kind == "class")
        {
            var v = visits.FirstOrDefault(x => x.Id == bookingId && x.ClassId is not null);
            if (v is null) throw StudioException.NotFound("Booking not found.");
            var adopted = new StudioBooking
            {
                Key = $"class:{email}:{v.ClassId}", Kind = "class", Owner = email, MindbodyClientId = clientId, MindbodyClassId = v.ClassId!.Value,
                BookingId = bookingId, Status = StudioBookingStatus.Completed,
                StartTime = v.StartDateTime is { } s ? StudioSiteFacts.FromSiteWallClock(s, tz) : null,
            };
            return (await AdoptAsync(adopted, ct), clientId);
        }
        else
        {
            var v = visits.FirstOrDefault(x => x.AppointmentId == bookingId);
            if (v is null) throw StudioException.NotFound("Booking not found.");
            var start = v.StartDateTime is { } s ? StudioSiteFacts.FromSiteWallClock(s, tz) : DateTimeOffset.UtcNow;
            var adopted = new StudioBooking
            {
                Key = $"appt:{email}:adopted:{bookingId}", Kind = "appointment", Owner = email, MindbodyClientId = clientId,
                BookingId = bookingId, Status = StudioBookingStatus.Completed, StartTime = start,
            };
            return (await AdoptAsync(adopted, ct), clientId);
        }
    }

    private async Task<StudioBooking> AdoptAsync(StudioBooking booking, CancellationToken ct)
    {
        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == booking.Key, ct);
        if (existing is not null) return existing;
        _db.StudioBookings.Add(booking);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(booking).State = EntityState.Detached;
            return await _db.StudioBookings.FirstAsync(b => b.Key == booking.Key, ct);
        }
        return booking;
    }

    // ------------------------------------------------------------------ trainers

    public async Task<StudioTrainersDto> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gw.ReadAllAsync<Staff>(async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);
        return new StudioTrainersDto(staff.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address,
            s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher, s.AppointmentInstructor, s.Bio, s.ImageUrl)).ToList());
    }

    // ------------------------------------------------------------------ claims & helpers

    private async Task<StudioBooking> ClaimAsync(StudioBooking? existing, string key, string kind, string email, string clientId, int id,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (existing is not null)
        {
            // Re-booking after a cancellation (or settling a Pending claim): the same key is reused.
            existing.Status = StudioBookingStatus.Pending;
            existing.BookingId = null;
            existing.MindbodyClientId = clientId;
            existing.StartTime = start;
            existing.EndTime = end;
            existing.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return existing;
        }

        var claim = new StudioBooking
        {
            Key = key, Kind = kind, Owner = email, MindbodyClientId = clientId, MindbodyClassId = id, StartTime = start, EndTime = end,
            Status = StudioBookingStatus.Pending,
        };
        _db.StudioBookings.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw StudioException.Conflict("This booking is already being processed; try again in a moment.");
        }
        return claim;
    }

    private async Task<StudioBookingDto> CompleteAsync(StudioBooking claim, long bookingId, CancellationToken ct)
    {
        claim.BookingId = bookingId;
        claim.Status = StudioBookingStatus.Completed;
        claim.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToBookingDto(claim);
    }

    /// <summary>The provider refused: hand the claim back so the shopper can try again.</summary>
    private async Task ReleaseAsync(StudioBooking claim, StudioBooking? existedBefore)
    {
        try
        {
            if (existedBefore is null) _db.StudioBookings.Remove(claim);
            else claim.Status = StudioBookingStatus.Cancelled;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogError(ex, "Could not release booking claim {Key}", claim.Key);
            _db.ChangeTracker.Clear();
        }
    }

    private static StudioBookingDto ToBookingDto(StudioBooking b) => new(
        b.Kind, b.BookingId ?? 0, b.Kind == "class" ? b.MindbodyClassId : null, b.Kind == "appointment" ? b.MindbodyClassId : null,
        b.Status is StudioBookingStatus.Completed or StudioBookingStatus.Cancelling ? "Booked" : b.Status, b.StartTime, b.EndTime, b.MindbodyClientId);

    private static DateTimeOffset UtcMidnight(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static (DateOnly From, DateOnly To) ParseRange(string? from, string? to, DateOnly defaultFrom, DateOnly defaultTo)
    {
        DateOnly Parse(string? text, DateOnly fallback, string name)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
            throw StudioException.BadRequest($"{name} must be a date formatted yyyy-MM-dd.");
        }

        var f = Parse(from, defaultFrom, "from");
        // A lone `from` means that day only; a lone `to` starts today.
        var t = Parse(to, string.IsNullOrWhiteSpace(from) ? defaultTo : f, "to");
        if (string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to)) f = defaultFrom;
        if (t < f) throw StudioException.BadRequest("to must not be before from.");
        if (t.DayNumber - f.DayNumber + 1 > MaxRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");
        return (f, t);
    }
}
