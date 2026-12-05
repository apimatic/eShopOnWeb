using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioService
{
    private const int MaxClassPages = 10;
    private const int MaxStaffPages = 20;
    private const int MaxRereadPages = 5;
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(60);

    private readonly MindbodyGateway _gw;
    private readonly StudioSiteCache _site;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioSiteCache site, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _gw = gateway;
        _site = site;
        _db = db;
        _users = users;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The store refusing a second claim: a primary-key violation (DbUpdateException on a relational store; the
    /// in-memory store used for development and tests raises a plain duplicate-key exception).
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) =>
        ex is DbUpdateException ||
        (ex is ArgumentException or InvalidOperationException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase));

    private static string Key(string userName) => userName.Trim().ToUpperInvariant();

    // ---------------------------------------------------------------- feature 1

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            var site = await _site.GetAsync(token);
            var today = SiteToday(site);
            var start = from ?? today;
            var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
            if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber > 31) throw new StudioException(400, "A class list can cover at most 32 days.");

            var result = await ReadClasses(site, start, end, schedulingWindow: true, classId: null, MaxClassPages, token);
            var now = _time.GetUtcNow();
            var list = result.Items
                .Where(c => IsAttendable(c, site, now))
                .Select(c => ToDto(c, site))
                .Where(c => c is not null)
                .OrderBy(c => c!.StartTime.UtcDateTime).ThenBy(c => c!.Id)
                .Select(c => c!)
                .ToList();
            return new StudioClassListResponse(list, result.Partial, result.Total);
        }, ct);

    private async Task<PagedResult<Class>> ReadClasses(SiteContext site, DateOnly start, DateOnly end, bool schedulingWindow,
        int? classId, int maxPages, CancellationToken ct) =>
        await _gw.ReadPagesAsync<Class>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetClasses", (token, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = DayParam(start),
                RequestEndDateTime = DayParam(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClassIds = classId is null ? null : [classId.Value],
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, maxPages, ct);

    // Only the date of these is compared by Mindbody.
    // AddAppointment reads the UTC clock reading of the instant as the site's wall-clock time,
    // so the site-local time is sent with a zero offset (verified against the sandbox).
    private static DateTimeOffset MindbodyWall(DateTimeOffset siteTime) => new(siteTime.DateTime, TimeSpan.Zero);

    private static DateTimeOffset DayParam(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    // Availability and visit dates are read in the site's time zone, so bound the day with the site's own offset.
    private static DateTimeOffset SiteDayStart(DateOnly day, SiteContext site) =>
        StudioTime.FromWall(day.ToDateTime(TimeOnly.MinValue), site.TimeZone) ?? DayParam(day);

    private static DateTimeOffset SiteDayEnd(DateOnly day, SiteContext site) =>
        StudioTime.FromWall(day.ToDateTime(new TimeOnly(23, 59, 59)), site.TimeZone) ?? DayParam(day);

    private DateOnly SiteToday(SiteContext site) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), site.TimeZone).DateTime);

    private static bool IsAttendable(Class c, SiteContext site, DateTimeOffset now)
    {
        if (c.Id is null || c.IsCanceled == true || c.Active == false) return false;
        var schedule = c.ClassDescription?.Program?.ScheduleType;
        if (schedule is not null && schedule != ScheduleType.Class) return false;
        if (c.ClassDescription?.Active == false) return false;
        if (c.WebCapacity is { } web && (web <= 0 || (c.WebBooked ?? 0) >= web)) return false;
        if (c.MaxCapacity is { } max && max > 0 && (c.TotalBooked ?? 0) >= max) return false;
        var start = ClassStart(c, site);
        return start is not null && start.Value > now;
    }

    // Mindbody sends class times as site-local wall-clock time without an offset.
    private static DateTimeOffset? ClassStart(Class c, SiteContext site) =>
        c.StartDateTime is { } s ? StudioTime.FromWallClock(s, site.TimeZone) : null;

    private static StudioClassDto? ToDto(Class c, SiteContext site)
    {
        var start = ClassStart(c, site);
        var end = c.EndDateTime is { } e ? StudioTime.FromWallClock(e, site.TimeZone) : null;
        if (start is null || end is null) return null;
        int? left = c.WebCapacity is { } w ? Math.Max(0, w - (c.WebBooked ?? 0)) : null;
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name ?? "Class", start.Value, end.Value,
            c.Location?.Id, c.Location?.Name, trainer, left);
    }

    // ---------------------------------------------------------------- feature 2

    public Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber > 365) throw new StudioException(400, "Session times can cover at most 366 days.");
            var site = await _site.GetAsync(token);
            if (!site.AppointmentSessionTypes.TryGetValue(sessionTypeId, out var sessionType))
                throw new StudioException(404, $"Session type {sessionTypeId} is not offered for booking.");

            var times = await ActiveSessionTimes(sessionTypeId, token);
            var length = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
            if (length is null or <= 0)
                throw new StudioException(409, $"Session type {sessionTypeId} has no length, so its times cannot be listed.");

            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var time in times)
                {
                    var start = StudioTime.FromWall(day.ToDateTime(time), site.TimeZone);
                    if (start is null) continue; // that wall-clock time does not exist on a daylight-saving day
                    slots.Add(new StudioSlotDto(start.Value, start.Value.AddMinutes(length.Value)));
                }
            }
            return new StudioSlotListResponse(sessionTypeId, slots);
        }, ct);

    private async Task<List<TimeOnly>> ActiveSessionTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync("GetActiveSessionTimes", (token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestScheduleType = RequestScheduleType.Appointment,
            }, null, c), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var t)) times.Add(t);
            else if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt.DateTime));
            else _logger.LogWarning("Unreadable Mindbody session time '{Value}'", s);
        }
        return times.ToList();
    }

    // ---------------------------------------------------------------- feature 3: clients

    private async Task<string> EnsureClientAsync(string userName, FirstBookingDetails? details, SiteContext site, CancellationToken ct)
    {
        var key = Key(userName);
        var row = await _db.StudioClients.FindAsync([key], ct);
        if (row is { State: StudioClient.ActiveState }) return row.MindbodyClientId!;

        if (row is not null)
        {
            // A claim left by a request that died, or one still in flight.
            if (_time.GetUtcNow() - row.CreatedAt < PendingGrace)
                return await WaitForClient(key, ct);
            if (await TryAdoptExistingClient(row, ct)) return row.MindbodyClientId!;
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(ct);
            throw new MindbodyUnknownOutcomeException("Your studio profile could not be confirmed; please try again.");
        }

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        var plan = ValidateFirstBooking(userName, email, details, site);

        row = new StudioClient
        {
            ClientKey = key, State = StudioClient.PendingState, Email = plan.Email,
            FirstName = plan.FirstName, LastName = plan.LastName, CreatedAt = _time.GetUtcNow(),
        };
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception dup) when (IsDuplicateKey(dup))
        {
            _db.Entry(row).State = EntityState.Detached;
            return await WaitForClient(key, ct);
        }

        string? clientId = null;
        try
        {
            var created = await _gw.CallAsync("AddClient", (token, c) => _gw.Client.ClientApi.AddClient(
                new AddClientOperationRequest { SiteId = _gw.SiteId, Authorization = token, Body = plan.Body }, MindbodyGateway.NoRetry, c), ct);
            clientId = created.Client?.Id;
        }
        catch (MindbodyRefusedException ex) when (ex.ProviderStatus is 400 or 409)
        {
            // The studio may already know this person (same name and e-mail): adopt that client.
            if (await TryAdoptExistingClient(row, ct)) return row.MindbodyClientId!;
            await ReleaseClient(row, ct);
            throw;
        }
        catch (MindbodyRefusedException)
        {
            await ReleaseClient(row, ct);
            throw;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            // The client may exist already: look for it before reporting anything.
            if (await TryAdoptExistingClient(row, ct)) return row.MindbodyClientId!;
            await ReleaseClient(row, ct);
            throw;
        }

        if (string.IsNullOrEmpty(clientId))
        {
            if (await TryAdoptExistingClient(row, ct)) return row.MindbodyClientId!;
            await ReleaseClient(row, ct);
            throw new MindbodyUnknownOutcomeException("The studio did not confirm the new profile; please try again.");
        }

        row.MindbodyClientId = clientId;
        row.State = StudioClient.ActiveState;
        await _db.SaveChangesAsync(ct);
        return clientId;
    }

    /// <summary>
    /// Another request is creating this client right now: wait for it (a repeat must still end in success),
    /// and give up with a 409 only if it does not finish.
    /// </summary>
    private async Task<string> WaitForClient(string key, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientKey == key, ct);
            if (row is { State: StudioClient.ActiveState }) return row.MindbodyClientId!;
            if (row is null) throw new MindbodyUnknownOutcomeException("Your studio profile could not be created; please try again.");
            await Task.Delay(250, ct);
        }
        throw new StudioException(409, "Your studio profile is being created; try again in a moment.");
    }

    private async Task ReleaseClient(StudioClient row, CancellationToken ct)
    {
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Looks the client up by first name, last name and e-mail; true when found and recorded.</summary>
    private async Task<bool> TryAdoptExistingClient(StudioClient row, CancellationToken ct)
    {
        var r = await _gw.CallAsync("GetClientDuplicates", (token, c) => _gw.Client.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                RequestFirstName = row.FirstName, RequestLastName = row.LastName, RequestEmail = row.Email,
            }, null, c), ct);
        var found = r.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id) &&
            string.Equals(d.Email, row.Email, StringComparison.OrdinalIgnoreCase));
        if (found is null) return false;
        row.MindbodyClientId = found.Id;
        row.State = StudioClient.ActiveState;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private record FirstBookingPlan(string Email, string FirstName, string LastName, AddClientRequest Body);

    private static FirstBookingPlan ValidateFirstBooking(string userName, string? email, FirstBookingDetails? d, SiteContext site)
    {
        if (d is null)
            throw new StudioException(422, "This is your first studio booking: send your details in 'client' " +
                "(homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy).");

        var missing = new List<string>();
        void Need(string? value, string name) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        if (d.BirthDate is null) missing.Add("birthDate");
        Need(d.MobilePhone, "mobilePhone");
        Need(d.ReferredBy, "referredBy");
        if (string.IsNullOrWhiteSpace(email)) missing.Add("an e-mail address on your account");
        if (missing.Count > 0)
            throw new StudioException(400, $"Missing client details: {string.Join(", ", missing)}.");

        if (!site.LocationIds.Contains(d.HomeLocationId!.Value))
            throw new StudioException(400, $"Location {d.HomeLocationId} is not a studio location.");
        var referral = site.ReferralTypes.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, $"'{d.ReferredBy}' is not one of the studio's referral types: {string.Join(", ", site.ReferralTypes)}.");
        if (d.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be in the past.");

        var local = email!.Contains('@') ? email[..email.IndexOf('@')] : email;
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? (local.Length > 0 ? local : userName) : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();

        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = site.RequiredClientFields.Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, $"The studio requires client details this app cannot collect: {string.Join(", ", unmet)}.");

        var body = new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = DayParam(d.BirthDate.Value),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId.Value },
        };
        return new FirstBookingPlan(email, first, last, body);
    }

    // ---------------------------------------------------------------- feature 3: classes

    public Task<(StudioBookingResponse Booking, bool Created)> BookClassAsync(string userName, ClassBookingRequestBody request, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            var site = await _site.GetAsync(token);
            var cls = await FindClass(site, request.ClassId, shopper: true, token);
            var now = _time.GetUtcNow();
            if (!IsAttendable(cls, site, now))
                throw new StudioException(409, $"Class {request.ClassId} cannot be booked online (it is full, has started or is not open for sign-up).");
            var clientId = await EnsureClientAsync(userName, request.Client, site, token);
            return await BookClassCore(Key(userName), clientId, cls, site, token);
        }, ct);

    public Task<(StudioBookingResponse Booking, bool Created)> BookClassForShopperAsync(string shopper, int classId, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            if (string.IsNullOrWhiteSpace(shopper)) throw new StudioException(400, "'shopper' is required.");
            var key = Key(shopper);
            var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientKey == key, token);
            if (client is not { State: StudioClient.ActiveState })
                throw new StudioException(422, $"'{shopper}' is not a studio client yet; the shopper's first booking creates the profile.");
            var site = await _site.GetAsync(token);
            var cls = await FindClass(site, classId, shopper: false, token);
            return await BookClassCore(key, client.MindbodyClientId!, cls, site, token);
        }, ct);

    private async Task<Class> FindClass(SiteContext site, int classId, bool shopper, CancellationToken ct)
    {
        var today = SiteToday(site);
        // Shoppers book what the list offers; the front desk may book anything on the timetable.
        var start = shopper ? today : today.AddDays(-1);
        var result = await ReadClasses(site, start, today.AddDays(shopper ? 32 : 365), schedulingWindow: shopper, classId, 2, ct);
        var cls = result.Items.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
            throw new StudioException(404, $"Class {classId} was not found in the timetable.");
        return cls;
    }

    private async Task<(StudioBookingResponse, bool)> BookClassCore(string clientKey, string mindbodyClientId, Class cls,
        SiteContext site, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = ClassStart(cls, site) ?? throw new StudioException(409, "The class has no usable start time.");
        var end = (cls.EndDateTime is { } e ? StudioTime.FromWallClock(e, site.TimeZone) : null) ?? start;
        var claim = await ClaimBooking(clientKey, StudioBooking.ClassKind, classId.ToString(), mindbodyClientId, ct,
            b => { b.ClassId = classId; b.LocationId = cls.Location?.Id; b.StartTime = start; b.EndTime = end; });
        if (claim.Existing is not null) return (ToResponse(claim.Existing), false);
        var booking = claim.Claimed!;

        try
        {
            var added = await _gw.CallAsync("AddClientToClass", (token, c) => _gw.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = mindbodyClientId, ClassId = classId },
                }, MindbodyGateway.NoRetry, c), ct);
            if (added.Visit?.WaitlistEntryId is not null)
            {
                await ReleaseBooking(booking, ct);
                throw new StudioException(409, "The class is full; you were not booked.");
            }
            booking.MindbodyId = added.Visit?.Id;
        }
        catch (MindbodyRefusedException)
        {
            await ReleaseBooking(booking, ct);
            throw;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            if (!await SettleClassBooking(booking, site, ct))
            {
                await ReleaseBooking(booking, ct);
                throw;
            }
        }

        booking.State = StudioBooking.BookedState;
        await _db.SaveChangesAsync(ct);
        return (ToResponse(booking), true);
    }

    private record Claim(StudioBooking? Claimed, StudioBooking? Existing);

    /// <summary>
    /// Writes the booking claim (the composite primary key) before Mindbody is called. A second caller for the
    /// same client and target is refused by the key and gets the first one's booking back.
    /// </summary>
    private async Task<Claim> ClaimBooking(string clientKey, string kind, string targetKey, string mindbodyClientId,
        CancellationToken ct, Action<StudioBooking> fill)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var latest = await _db.StudioBookings
                .Where(b => b.ClientKey == clientKey && b.Kind == kind && b.TargetKey == targetKey)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);

            if (latest is { State: StudioBooking.BookedState }) return new Claim(null, latest);
            if (latest is { State: StudioBooking.PendingState or StudioBooking.UnknownState })
            {
                if (latest.State == StudioBooking.PendingState && _time.GetUtcNow() - latest.CreatedAt < PendingGrace)
                {
                    // the same booking is in flight: wait for it, a repeat must end in the same success
                    var done = await WaitForBooking(latest, ct);
                    if (done is not null) return new Claim(null, done);
                    throw new StudioException(409, "This booking is already being processed; try again in a moment.");
                }
                // left behind by a request that died: settle it against Mindbody first
                var site = await _site.GetAsync(ct);
                var settled = kind == StudioBooking.ClassKind
                    ? await SettleClassBooking(latest, site, ct)
                    : await SettleAppointmentBooking(latest, site, ct);
                if (settled)
                {
                    latest.State = StudioBooking.BookedState;
                    await _db.SaveChangesAsync(ct);
                    return new Claim(null, latest);
                }
                await ReleaseBooking(latest, ct);
                continue;
            }

            var booking = new StudioBooking
            {
                ClientKey = clientKey, Kind = kind, TargetKey = targetKey,
                Generation = (latest?.Generation ?? 0) + 1,
                BookingId = Guid.NewGuid(), State = StudioBooking.PendingState,
                MindbodyClientId = mindbodyClientId, CreatedAt = _time.GetUtcNow(),
            };
            fill(booking);
            _db.StudioBookings.Add(booking);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(booking, null);
            }
            catch (Exception dup) when (IsDuplicateKey(dup))
            {
                // someone claimed the same generation first: look again
                _db.Entry(booking).State = EntityState.Detached;
            }
        }
        throw new StudioException(409, "This booking is already being processed; try again in a moment.");
    }

    private async Task<StudioBooking?> WaitForBooking(StudioBooking pending, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(250, ct);
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.BookingId == pending.BookingId, ct);
            if (row is null) return null; // released: the first attempt failed
            if (row.State == StudioBooking.BookedState) return row;
        }
        return null;
    }

    private async Task ReleaseBooking(StudioBooking booking, CancellationToken ct)
    {
        _db.StudioBookings.Remove(booking);
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingResponse ToResponse(StudioBooking b) => new(b.BookingId,
        b.Kind == StudioBooking.ClassKind ? "class" : "appointment", b.StartTime, b.EndTime,
        b.Kind == StudioBooking.ClassKind ? b.ClassId : null,
        b.Kind == StudioBooking.AppointmentKind ? b.SessionTypeId : null, "booked");

    private static bool IsCancelledVisit(Visit v) =>
        v.LateCancelled == true || v.AppointmentStatus?.Value is "Cancelled" or "LateCancelled";

    private async Task<List<Visit>?> VisitsOnDay(string mindbodyClientId, DateTimeOffset start, SiteContext site, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        try
        {
            var result = await _gw.ReadPagesAsync<Visit>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync("GetClientVisits", (token, c) => _gw.Client.ClientApi.GetClientVisits(
                    new GetClientVisitsOperationRequest
                    {
                        SiteId = _gw.SiteId, Authorization = token, RequestClientId = mindbodyClientId,
                        RequestStartDate = SiteDayStart(day, site), RequestEndDate = SiteDayEnd(day, site),
                        RequestLimit = limit, RequestOffset = offset,
                    }, null, c), ct);
                return (r.Visits, r.PaginationResponse?.TotalResults);
            }, MaxRereadPages, ct);
            return result.Partial ? null : result.Items;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read the client's visits to settle a write");
            return null;
        }
    }

    /// <summary>After a failed AddClientToClass: true when Mindbody holds the booking (recorded on <paramref name="b"/>).</summary>
    private async Task<bool> SettleClassBooking(StudioBooking b, SiteContext site, CancellationToken ct)
    {
        var visits = await VisitsOnDay(b.MindbodyClientId, b.StartTime, site, ct);
        if (visits is null)
        {
            b.State = StudioBooking.UnknownState;
            await _db.SaveChangesAsync(ct);
            return false;
        }
        var visit = visits.FirstOrDefault(v => v.ClassId == b.ClassId && !IsCancelledVisit(v));
        if (visit is null) return false;
        b.MindbodyId = visit.Id;
        return true;
    }

    // ---------------------------------------------------------------- feature 3: appointments

    public Task<(StudioBookingResponse Booking, bool Created)> BookAppointmentAsync(string userName,
        AppointmentBookingRequestBody request, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            var site = await _site.GetAsync(token);
            if (!site.AppointmentSessionTypes.TryGetValue(request.SessionTypeId, out var sessionType))
                throw new StudioException(404, $"Session type {request.SessionTypeId} is not offered for booking.");
            if (!site.LocationIds.Contains(request.LocationId))
                throw new StudioException(404, $"Location {request.LocationId} is not a studio location.");

            var start = TimeZoneInfo.ConvertTime(request.StartTime, site.TimeZone);
            var wall = start.DateTime;
            var times = await ActiveSessionTimes(request.SessionTypeId, token);
            if (!times.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(409, "That is not a time a session of this type can start.");
            var length = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
            if (length is null or <= 0)
                throw new StudioException(409, "This session type has no length and cannot be booked.");

            var staffId = await FindTrainer(site, request, start, token);
            var clientId = await EnsureClientAsync(userName, request.Client, site, token);
            var end = start.AddMinutes(length.Value);
            var target = $"{request.SessionTypeId}:{start.UtcTicks}";
            var claim = await ClaimBooking(Key(userName), StudioBooking.AppointmentKind, target, clientId, token, b =>
            {
                b.SessionTypeId = request.SessionTypeId; b.LocationId = request.LocationId;
                b.StaffId = staffId; b.StartTime = start; b.EndTime = end;
            });
            if (claim.Existing is not null) return (ToResponse(claim.Existing), false);
            var booking = claim.Claimed!;

            try
            {
                var added = await _gw.CallAsync("AddAppointment", (t, c) => _gw.Client.AppointmentApi.AddAppointment(
                    new AddAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId, Authorization = t,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId, LocationId = request.LocationId, SessionTypeId = request.SessionTypeId,
                            StaffId = staffId, StartDateTime = MindbodyWall(start), EndDateTime = MindbodyWall(end),
                        },
                    }, MindbodyGateway.NoRetry, c), token);
                booking.MindbodyId = added.Appointment?.Id;
            }
            catch (MindbodyRefusedException)
            {
                await ReleaseBooking(booking, token);
                throw;
            }
            catch (MindbodyUnknownOutcomeException)
            {
                if (!await SettleAppointmentBooking(booking, site, token))
                {
                    await ReleaseBooking(booking, token);
                    throw;
                }
            }

            booking.State = StudioBooking.BookedState;
            await _db.SaveChangesAsync(token);
            return (ToResponse(booking), true);
        }, ct);

    /// <summary>Picks a trainer who is free at that start time (checked against Mindbody's bookable items).</summary>
    private async Task<long> FindTrainer(SiteContext site, AppointmentBookingRequestBody request, DateTimeOffset start, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var result = await _gw.ReadPagesAsync<Availability>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetBookableItems", (token, c) => _gw.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token,
                    RequestSessionTypeIds = [request.SessionTypeId],
                    RequestLocationIds = [request.LocationId],
                    RequestStaffIds = request.StaffId is null ? null : [request.StaffId.Value],
                    RequestStartDate = SiteDayStart(day, site), RequestEndDate = SiteDayEnd(day, site),
                    RequestLimit = limit, RequestOffset = offset,
                }, null, c), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, MaxRereadPages, ct);

        var wall = start.DateTime;
        foreach (var a in result.Items)
        {
            if (a.Staff?.Id is not { } staff || a.StartDateTime is not { } s) continue;
            if (request.StaffId is not null && request.StaffId != staff) continue;
            var latest = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
            if (s.DateTime <= wall && latest is not null && wall <= latest) return staff;
        }
        if (result.Partial)
            throw new StudioException(503, "Trainer availability could not be fully checked right now; try again.");
        throw new StudioException(409, request.StaffId is null
            ? "No trainer is free at that time."
            : "That trainer is not free at that time.");
    }

    private async Task<bool> SettleAppointmentBooking(StudioBooking b, SiteContext site, CancellationToken ct)
    {
        try
        {
            var day = DateOnly.FromDateTime(b.StartTime.DateTime);
            var result = await _gw.ReadPagesAsync<Appointment>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync("GetStaffAppointments", (token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(
                    new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _gw.SiteId, Authorization = token, RequestClientId = b.MindbodyClientId,
                        RequestStartDate = SiteDayStart(day, site), RequestEndDate = SiteDayEnd(day, site),
                        RequestLimit = limit, RequestOffset = offset,
                    }, null, c), ct);
                return (r.Appointments, r.PaginationResponse?.TotalResults);
            }, MaxRereadPages, ct);
            if (result.Partial) throw new StudioException(503, "partial");
            var found = result.Items.FirstOrDefault(a =>
                a.SessionTypeId == b.SessionTypeId && a.StartDateTime?.DateTime == b.StartTime.DateTime
                && (b.StaffId is null || a.StaffId == b.StaffId)
                && a.Status?.Value is not ("Cancelled" or "LateCancelled"));
            if (found is null) return false;
            b.MindbodyId = found.Id;
            return true;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read appointments to settle a write");
            b.State = StudioBooking.UnknownState;
            await _db.SaveChangesAsync(ct);
            return false;
        }
    }

    // ---------------------------------------------------------------- feature 4: cancel

    public Task CancelClassBookingAsync(string userName, Guid bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.ClassKind, ct);

    public Task CancelAppointmentBookingAsync(string userName, Guid bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.AppointmentKind, ct);

    private Task<bool> CancelAsync(string userName, Guid bookingId, string kind, CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            var key = Key(userName);
            // Ownership is checked against our own records: another shopper's booking is just "not found".
            var booking = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.BookingId == bookingId && b.Kind == kind && b.ClientKey == key, token);
            if (booking is null) throw new StudioException(404, "Booking not found.");
            if (booking.State == StudioBooking.CancelledState) return true;
            if (booking.State != StudioBooking.BookedState)
                throw new StudioException(409, "This booking is not confirmed yet.");

            var claim = new StudioBookingCancellation { BookingId = bookingId, CreatedAt = _time.GetUtcNow() };
            _db.StudioBookingCancellations.Add(claim);
            try
            {
                await _db.SaveChangesAsync(token);
            }
            catch (Exception dup) when (IsDuplicateKey(dup))
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.StudioBookingCancellations.FirstOrDefaultAsync(c => c.BookingId == bookingId, token);
                if (existing is { State: StudioBookingCancellation.DoneState })
                {
                    booking.State = StudioBooking.CancelledState;
                    await _db.SaveChangesAsync(token);
                    return true;
                }
                if (existing is null || _time.GetUtcNow() - existing.CreatedAt < PendingGrace)
                {
                    // the same cancel is in flight: wait for it, a repeat must end in the same success
                    for (var i = 0; i < 40; i++)
                    {
                        await Task.Delay(250, token);
                        var again = await _db.StudioBookingCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.BookingId == bookingId, token);
                        if (again is { State: StudioBookingCancellation.DoneState })
                        {
                            booking = await _db.StudioBookings.FirstAsync(b => b.BookingId == bookingId, token);
                            await _db.Entry(booking).ReloadAsync(token);
                            return true;
                        }
                        if (again is null) break; // released: the first cancel failed
                    }
                    throw new StudioException(409, "This booking is already being cancelled; try again in a moment.");
                }
                // a cancel that died part-way: settle it, then carry on from the stale claim
                _db.StudioBookingCancellations.Remove(existing);
                await _db.SaveChangesAsync(token);
                var site0 = await _site.GetAsync(token);
                if (await IsGoneAtMindbody(booking, site0, token)) return await FinishCancel(booking, token);
                _db.StudioBookingCancellations.Add(claim = new StudioBookingCancellation { BookingId = bookingId, CreatedAt = _time.GetUtcNow() });
                try { await _db.SaveChangesAsync(token); }
                catch (Exception dup2) when (IsDuplicateKey(dup2)) { throw new StudioException(409, "This booking is already being cancelled; try again in a moment."); }
            }

            var site = await _site.GetAsync(token);
            try
            {
                if (kind == StudioBooking.ClassKind) await RemoveFromClass(booking, token);
                else await CancelAppointmentAtMindbody(booking, token);
            }
            catch (MindbodyRefusedException)
            {
                await ReleaseCancellation(claim, token);
                throw;
            }
            catch (MindbodyUnknownOutcomeException)
            {
                bool gone;
                try { gone = await IsGoneAtMindbody(booking, site, token); }
                catch (StudioException) { throw; } // still unknown: the claim stays and the next request settles it
                if (!gone)
                {
                    await ReleaseCancellation(claim, token);
                    throw;
                }
            }
            return await FinishCancel(booking, token);
        }, ct);

    private async Task<bool> FinishCancel(StudioBooking booking, CancellationToken ct)
    {
        booking.State = StudioBooking.CancelledState;
        var claim = await _db.StudioBookingCancellations.FindAsync([booking.BookingId], ct);
        if (claim is not null) claim.State = StudioBookingCancellation.DoneState;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private async Task ReleaseCancellation(StudioBookingCancellation claim, CancellationToken ct)
    {
        _db.StudioBookingCancellations.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }

    private Task RemoveFromClass(StudioBooking b, CancellationToken ct) =>
        _gw.CallAsync("RemoveClientFromClass", (token, c) => _gw.Client.ClassApi.RemoveClientFromClass(
            new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = b.ClassId, ClientId = b.MindbodyClientId,
                    VisitId = b.MindbodyId is { } v and <= int.MaxValue ? (int)v : null,
                },
            }, MindbodyGateway.NoRetry, c), ct);

    private Task CancelAppointmentAtMindbody(StudioBooking b, CancellationToken ct)
    {
        if (b.MindbodyId is null) throw new StudioException(409, "This booking has no studio appointment to cancel.");
        return _gw.CallAsync("UpdateAppointment", (token, c) => _gw.Client.AppointmentApi.UpdateAppointment(
            new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = b.MindbodyId.Value, Execute = "cancel" },
            }, MindbodyGateway.NoRetry, c), ct);
    }

    /// <summary>Re-reads Mindbody after a cancel whose answer was lost: true when the booking is cancelled there.</summary>
    private async Task<bool> IsGoneAtMindbody(StudioBooking b, SiteContext site, CancellationToken ct)
    {
        if (b.Kind == StudioBooking.ClassKind)
        {
            var visits = await VisitsOnDay(b.MindbodyClientId, b.StartTime, site, ct)
                         ?? throw new MindbodyUnknownOutcomeException("The cancellation could not be confirmed; try again.");
            var visit = visits.FirstOrDefault(v => v.ClassId == b.ClassId && (b.MindbodyId is null || v.Id == b.MindbodyId));
            return visit is null || IsCancelledVisit(visit);
        }

        var day = DateOnly.FromDateTime(b.StartTime.DateTime);
        var r = await _gw.CallAsync("GetStaffAppointments", (token, c) => _gw.Client.AppointmentApi.GetStaffAppointments(
            new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = b.MindbodyClientId,
                RequestStartDate = SiteDayStart(day, site), RequestEndDate = SiteDayEnd(day, site),
            }, null, c), ct);
        // A cancelled appointment drops out of the client's schedule, so absent means cancelled.
        var appt = r.Appointments?.FirstOrDefault(a => a.Id == b.MindbodyId);
        return appt is null || appt.Status?.Value is "Cancelled" or "LateCancelled";
    }

    // ---------------------------------------------------------------- feature 5

    public Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct) =>
        _gw.BoundedAsync(async token =>
        {
            var result = await _gw.ReadPagesAsync<Staff>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync("GetStaff", (t, c) => _gw.Client.StaffApi.GetStaff(
                    new GetStaffOperationRequest
                    {
                        SiteId = _gw.SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
                    }, null, c), token);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }, MaxStaffPages, token);

            var trainers = result.Items
                .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
                .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone,
                    s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.Country, s.PostalCode, s.Bio,
                    s.ClassTeacher, s.AppointmentInstructor))
                .ToList();
            return new StudioTrainerListResponse(trainers, result.Partial, result.Total);
        }, ct);
}
