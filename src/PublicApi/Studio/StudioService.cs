using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features on top of Mindbody. Every refusal is a <see cref="StudioException"/>.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxClassRangeDays = 92;
    private const int MaxSlotRangeDays = 366;
    private const int MaxClasses = 5000;
    private const int MaxTrainers = 1000;
    private static readonly TimeSpan LateCancelWindow = TimeSpan.FromHours(12);
    private static readonly TimeSpan PendingFreshness = TimeSpan.FromSeconds(60);

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gw, SiteClock clock, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> logger)
    {
        _gw = gw;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ paging

    private static async Task<(List<T> Items, bool Truncated)> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, int maxItems)
    {
        var all = new List<T>();
        var offset = 0;
        while (true)
        {
            var (items, page) = await fetch(offset, PageSize);
            var n = items?.Count ?? 0;
            if (n == 0)
            {
                return (all, false);
            }

            all.AddRange(items!);
            offset += n;
            var done = page?.TotalResults is int total ? offset >= total : n < PageSize;
            if (done)
            {
                return (all, false);
            }

            if (all.Count >= maxItems)
            {
                return (all, true);
            }
        }
    }

    // ------------------------------------------------------------------ classes

    private Task<(List<Class> Items, bool Truncated)> FetchClasses(DateOnly from, DateOnly to, IReadOnlyList<int>? ids,
        bool hideCanceled, CancellationToken ct)
        => Walk<Class>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                // the SDK sends UTC midnights and Mindbody reads them in the studio zone, which can move the day: ask for a
                // day either side and filter by the studio's own date afterwards
                RequestStartDateTime = SiteClock.ToSdkDate(from.AddDays(-1)),
                RequestEndDateTime = SiteClock.ToSdkDate(to.AddDays(2)),
                RequestClassIds = ids,
                RequestHideCanceledClasses = hideCanceled,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Classes, r.PaginationResponse);
        }, MaxClasses);

    private static bool IsFull(Class c)
    {
        if (c.WebCapacity is > 0 && c.WebBooked is not null)
        {
            return c.WebBooked >= c.WebCapacity;
        }

        return c.MaxCapacity is > 0 && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity;
    }

    /// <summary>Classes a shopper can attend: on the timetable, not cancelled, open for booking, not full, not over.</summary>
    private static bool Attendable(Class c, TimeZoneInfo zone, DateTimeOffset now, bool forStaff)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
        {
            return false;
        }

        if (c.IsCanceled == true || IsFull(c))
        {
            return false;
        }

        if (SiteClock.FromSiteWall(c.EndDateTime.Value, zone) <= now)
        {
            return false;
        }

        if (forStaff)
        {
            return true;
        }

        if (c.Active == false || c.IsAvailable == false)
        {
            return false;
        }

        if (c.BookingWindow is { StartDateTime: { } ws, EndDateTime: { } we } &&
            (now < SiteClock.FromSiteWall(ws, zone) || now > SiteClock.FromSiteWall(we, zone)))
        {
            return false;
        }

        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        c.ClassDescription?.Description,
        SiteClock.FromSiteWall(c.StartDateTime!.Value, zone),
        SiteClock.FromSiteWall(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name);

    public async Task<StudioClassListResponse> ListClasses(DateOnly? from, DateOnly? to, string correlationId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
        {
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");
        }

        var (classes, truncated) = await FetchClasses(start, end, null, true, ct);
        var now = DateTimeOffset.UtcNow;
        var list = classes
            .Where(c => Attendable(c, zone, now, false))
            .Select(c => ToDto(c, zone))
            .Where(d => DateOnly.FromDateTime(d.StartTime.DateTime) >= start && DateOnly.FromDateTime(d.StartTime.DateTime) <= end)
            .OrderBy(d => d.StartTime)
            .ToList();
        return new StudioClassListResponse(correlationId, list, list.Count, truncated);
    }

    // ------------------------------------------------------------------ session types and slots

    private async Task<SessionType> RequireAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated) = await Walk<SessionType>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, 5000);

        var type = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
        {
            if (truncated)
            {
                throw new StudioException(503, "The session types could not be read completely; try again shortly.");
            }

            throw new StudioException(404, $"Session type {sessionTypeId} is not a session type of this studio.");
        }

        if (type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
        {
            throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session type.");
        }

        if ((type.DefaultTimeLength ?? type.StaffTimeLength) is not > 0)
        {
            throw new StudioException(409, $"Session type {sessionTypeId} has no session length.");
        }

        return type;
    }

    private static int LengthMinutes(SessionType t) => (t.DefaultTimeLength ?? t.StaffTimeLength)!.Value;

    private async Task<List<TimeOnly>> StartTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.Staff((c, token, t) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = 200,
        }, cancellationToken: t), ct);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes ?? new List<string>();
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var t))
            {
                times.Add(t);
            }
            else if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.None, out var dto))
            {
                times.Add(TimeOnly.FromDateTime(dto.DateTime));
            }
        }

        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<StudioSlotListResponse> ListSlots(int? sessionTypeId, DateOnly? from, DateOnly? to, string correlationId,
        CancellationToken ct)
    {
        if (sessionTypeId is null)
        {
            throw new StudioException(400, "sessionTypeId is required.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? start;
        if (end < start)
        {
            throw new StudioException(400, "'to' must not be before 'from'.");
        }

        if (end.DayNumber - start.DayNumber > MaxSlotRangeDays)
        {
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");
        }

        var type = await RequireAppointmentType(sessionTypeId.Value, ct);
        var times = await StartTimes(type.Id!.Value, ct);
        var length = TimeSpan.FromMinutes(LengthMinutes(type));
        var now = DateTimeOffset.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var wall = day.ToDateTime(t);
                if (zone.IsInvalidTime(wall))
                {
                    continue;
                }

                var startTime = SiteClock.FromWall(wall, zone);
                if (startTime <= now)
                {
                    continue;
                }

                slots.Add(new StudioSlotDto(startTime, startTime + length));
            }
        }

        return new StudioSlotListResponse(correlationId, type.Id.Value, slots, slots.Count);
    }

    // ------------------------------------------------------------------ trainers

    public async Task<StudioTrainerListResponse> ListTrainers(bool includeInactive, string correlationId, CancellationToken ct)
    {
        var (staff, truncated) = await Walk<Staff>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = includeInactive,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.StaffMembers, r.PaginationResponse);
        }, MaxTrainers);

        var list = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active, s.ClassTeacher,
                s.AppointmentInstructor, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
                s.PostalCode, s.Country))
            .ToList();
        return new StudioTrainerListResponse(correlationId, list, list.Count, truncated);
    }

    // ------------------------------------------------------------------ clients

    private async Task<ApplicationUser> RequireUser(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(404, "No such user.");
    }

    public async Task<ApplicationUser> CallerAsync(string? userName)
    {
        if (string.IsNullOrEmpty(userName))
        {
            throw new StudioException(401, "The caller is not signed in.");
        }

        var user = await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user no longer exists.");
    }

    private async Task<string?> FindClientByEmail(string email, CancellationToken ct)
    {
        var (clients, _) = await Walk<ClientWithSuspensionInfo>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Clients, r.PaginationResponse);
        }, 500);
        return clients.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task ValidateNewClient(StudioProfile p, CancellationToken ct)
    {
        var required = await _gw.Staff((c, token, t) => c.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: t), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? new List<string>()).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
        {
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unmet) + ".");
        }

        var (locations, _) = await Walk<Location>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Locations, r.PaginationResponse);
        }, 1000);
        if (locations.All(l => l.Id != p.HomeLocationId))
        {
            throw new StudioException(422, $"Location {p.HomeLocationId} is not a studio location.");
        }

        var referrals = await _gw.Staff((c, token, t) => c.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: t), ct);
        var match = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, p.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new StudioException(422, "referral must be one of: " + string.Join(", ", referrals.ReferralTypes ?? new List<string>()) + ".");
        }

        p.Referral = match;
        p.ReferredBy = null;
    }

    /// <summary>Returns the shopper's Mindbody client id, creating the client once on the first booking.</summary>
    public async Task<string> EnsureClient(ApplicationUser user, StudioProfile? profile, CancellationToken ct, int depth = 0)
    {
        var link = await _db.StudioClientLinks.FindAsync(new object[] { user.Id }, ct);
        if (link is { State: StudioClientLink.LinkedState })
        {
            return link.MindbodyClientId!;
        }

        if ((profile is null || !profile.Any) && link is null && !string.IsNullOrWhiteSpace(user.Email))
        {
            // a studio client may already exist for this email (for example after a restore): adopt it
            var existingId = await FindClientByEmail(user.Email, ct);
            if (existingId is not null)
            {
                var adopted = new StudioClientLink
                {
                    UserId = user.Id,
                    State = StudioClientLink.LinkedState,
                    MindbodyClientId = existingId,
                    UpdatedUtc = DateTime.UtcNow,
                };
                _db.StudioClientLinks.Add(adopted);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
                {
                    _db.Entry(adopted).State = EntityState.Detached;
                }

                return existingId;
            }
        }

        if (profile is null || !profile.Any)
        {
            throw new StudioException(422, "A first booking needs the new-client details: " +
                string.Join(", ", new StudioProfile().Missing()) + ".");
        }

        var missing = profile.Missing();
        if (missing.Count > 0)
        {
            throw new StudioException(422, "Missing new-client details: " + string.Join(", ", missing) + ".");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new StudioException(422, "The shopper has no email address on file.");
        }

        // claim (primary key = user id) before anything reaches Mindbody
        if (link is null)
        {
            link = new StudioClientLink
            {
                UserId = user.Id,
                State = StudioClientLink.PendingState,
                HomeLocationId = profile.HomeLocationId!.Value,
                UpdatedUtc = DateTime.UtcNow,
            };
            _db.StudioClientLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(link).State = EntityState.Detached;
                var existing = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
                if (existing is null)
                {
                    throw;
                }

                if (existing.State == StudioClientLink.LinkedState)
                {
                    return existing.MindbodyClientId!;
                }

                return await WaitForLink(user, profile, ct, depth);
            }
        }
        else if (DateTime.UtcNow - link.UpdatedUtc < PendingFreshness)
        {
            _db.Entry(link).State = EntityState.Detached;
            return await WaitForLink(user, profile, ct, depth);
        }
        else
        {
            link.UpdatedUtc = DateTime.UtcNow;
            link.HomeLocationId = profile.HomeLocationId!.Value;
            await _db.SaveChangesAsync(ct);
        }

        string? clientId;
        try
        {
            clientId = await FindClientByEmail(user.Email, ct);
            if (clientId is null)
            {
                await ValidateNewClient(profile, ct);
                clientId = await AddClient(user.Email, profile, ct);
            }
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // the client may have been created: look for it before deciding
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? found;
            try
            {
                found = await FindClientByEmail(user.Email, settle.Token);
            }
            catch (StudioException)
            {
                _logger.LogWarning("Studio client for {User} may exist; link left pending.", user.Id);
                throw new StudioException(503, "Your studio profile may or may not have been created; try again shortly.", true, ex);
            }

            if (found is null)
            {
                await ReleaseLink(link);
                throw new StudioException(503, "Your studio profile was not created; try again.", inner: ex);
            }

            clientId = found;
        }
        catch (StudioException)
        {
            await ReleaseLink(link);
            throw;
        }

        link.MindbodyClientId = clientId;
        link.State = StudioClientLink.LinkedState;
        link.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return clientId;
    }

    /// <summary>
    /// Another request of the same shopper is creating the client: wait for it, so a retrying app gets its success
    /// instead of a refusal.
    /// </summary>
    private async Task<string> WaitForLink(ApplicationUser user, StudioProfile? profile, CancellationToken ct, int depth)
    {
        for (var i = 0; i < 40 && depth < 3; i++)
        {
            await Task.Delay(500, ct);
            var current = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id, ct);
            if (current is null)
            {
                return await EnsureClient(user, profile, ct, depth + 1);
            }

            if (current.State == StudioClientLink.LinkedState)
            {
                return current.MindbodyClientId!;
            }
        }

        throw new StudioException(409, "Your studio profile is being created; try again shortly.");
    }

    private async Task ReleaseLink(StudioClientLink link)
    {
        _db.StudioClientLinks.Remove(link);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<string> AddClient(string email, StudioProfile p, CancellationToken ct)
    {
        var r = await _gw.Staff((c, token, t) => c.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = p.FirstName!.Trim(),
                LastName = p.LastName!.Trim(),
                Email = email,
                AddressLine1 = p.Street!.Trim(),
                City = p.City!.Trim(),
                State = p.State!.Trim(),
                PostalCode = p.PostalCode!.Trim(),
                BirthDate = SiteClock.ToSdkDate(p.Birth!.Value),
                MobilePhone = p.MobilePhone!.Trim(),
                ReferredBy = p.ReferralSource,
                HomeLocation = new Location { Id = p.HomeLocationId },
            },
        }, cancellationToken: t), ct);

        if (r.Client?.Id is not { Length: > 0 } id)
        {
            var reason = r.Errors?.FirstOrDefault()?.Message;
            throw new StudioException(422, string.IsNullOrWhiteSpace(reason) ? "The studio could not create the client." : reason!);
        }

        return id;
    }

    // ------------------------------------------------------------------ booking claims

    private static string AppointmentKey(int sessionTypeId, DateTime startUtc) => $"{sessionTypeId}:{startUtc.Ticks}";

    private StudioBookingDto ToBookingDto(StudioBooking b, TimeZoneInfo zone, bool already) => new(
        b.Kind, b.BookingId!.Value, b.ClassId, b.SessionTypeId,
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc)), zone),
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc, DateTimeKind.Utc)), zone),
        already);

    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    /// <summary>
    /// Takes the claim for a booking. Returns the claimed row, or a finished booking when the same booking is
    /// already confirmed (a retry of a request that succeeded must look like the original success).
    /// </summary>
    private async Task<(StudioBooking? Claimed, StudioBooking? Done, bool Reconcile)> Claim(StudioBooking candidate, CancellationToken ct, int depth = 0)
    {
        _db.StudioBookings.Add(candidate);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (candidate, null, false);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(candidate).State = EntityState.Detached;
            var existing = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.UserId == candidate.UserId && b.Kind == candidate.Kind && b.TargetKey == candidate.TargetKey, ct);
            if (existing is null)
            {
                throw;
            }

            switch (existing.State)
            {
                case StudioBooking.ConfirmedState:
                    return (null, existing, false);
                case StudioBooking.CancellingState:
                    throw new StudioException(409, "That booking is being cancelled; try again shortly.");
                case StudioBooking.PendingState when DateTime.UtcNow - existing.UpdatedUtc < PendingFreshness:
                    // the same booking is being made right now: wait for its outcome rather than refusing
                    for (var i = 0; i < 40 && depth < 3; i++)
                    {
                        await Task.Delay(500, ct);
                        var current = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(
                            b => b.UserId == candidate.UserId && b.Kind == candidate.Kind && b.TargetKey == candidate.TargetKey, ct);
                        if (current is null || current.State != StudioBooking.PendingState)
                        {
                            _db.Entry(existing).State = EntityState.Detached;
                            return await Claim(Clone(candidate), ct, depth + 1);
                        }
                    }

                    throw new StudioException(409, "That booking is already being made; try again shortly.");
                case StudioBooking.CancelledState:
                    CopyTarget(existing, candidate);
                    await Rearm(existing, ct);
                    return (existing, null, false);
                default: // stale Pending or Unknown: the earlier attempt may have reached Mindbody
                    CopyTarget(existing, candidate);
                    await Rearm(existing, ct);
                    return (existing, null, true);
            }
        }
    }

    private static StudioBooking Clone(StudioBooking b) => new()
    {
        UserId = b.UserId,
        Kind = b.Kind,
        TargetKey = b.TargetKey,
        MindbodyClientId = b.MindbodyClientId,
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        StaffId = b.StaffId,
        LocationId = b.LocationId,
        StartUtc = b.StartUtc,
        EndUtc = b.EndUtc,
        UpdatedUtc = DateTime.UtcNow,
    };

    private static void CopyTarget(StudioBooking to, StudioBooking from)
    {
        to.MindbodyClientId = from.MindbodyClientId;
        to.ClassId = from.ClassId;
        to.SessionTypeId = from.SessionTypeId;
        to.StaffId = from.StaffId;
        to.LocationId = from.LocationId;
        to.StartUtc = from.StartUtc;
        to.EndUtc = from.EndUtc;
        to.BookingId = null;
        to.LateCancelled = false;
    }

    private async Task Rearm(StudioBooking row, CancellationToken ct)
    {
        row.State = StudioBooking.PendingState;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new StudioException(409, "That booking is already being made; try again shortly.");
        }
    }

    private async Task SetState(StudioBooking row, string state, long? bookingId = null, bool? late = null)
    {
        row.State = state;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        if (bookingId is not null) row.BookingId = bookingId;
        if (late is not null) row.LateCancelled = late.Value;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task Release(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ class booking

    public Task<StudioBookingDto> BookClass(ApplicationUser user, int? classId, StudioProfile? profile, bool forStaff, CancellationToken ct)
        => BookClassCore(user, classId, profile, forStaff, ct);

    private async Task<StudioBookingDto> BookClassCore(ApplicationUser user, int? classId, StudioProfile? profile, bool forStaff,
        CancellationToken ct)
    {
        if (classId is null)
        {
            throw new StudioException(400, "classId is required.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (found, truncated) = await FetchClasses(today.AddDays(-1), today.AddDays(MaxClassRangeDays), new[] { classId.Value }, !forStaff, ct);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            throw new StudioException(404, $"Class {classId} is not on the timetable.");
        }

        if (cls.IsCanceled == true)
        {
            throw new StudioException(409, "That class has been cancelled.");
        }

        var now = DateTimeOffset.UtcNow;
        if (!Attendable(cls, zone, now, forStaff))
        {
            throw new StudioException(409, IsFull(cls) ? "That class is full." : "That class is not open for booking.");
        }

        var clientId = await EnsureClient(user, profile, ct);
        var start = SiteClock.FromSiteWall(cls.StartDateTime!.Value, zone);
        var end = SiteClock.FromSiteWall(cls.EndDateTime!.Value, zone);
        var candidate = new StudioBooking
        {
            UserId = user.Id,
            Kind = StudioBooking.ClassKind,
            TargetKey = classId.Value.ToString(),
            MindbodyClientId = clientId,
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StartUtc = start.UtcDateTime,
            EndUtc = end.UtcDateTime,
            UpdatedUtc = DateTime.UtcNow,
        };

        var (row, done, reconcile) = await Claim(candidate, ct);
        if (done is not null)
        {
            return ToBookingDto(done, zone, true);
        }

        if (reconcile)
        {
            var visit = await FindClassVisit(row!, zone, ct);
            if (visit is not null)
            {
                await SetState(row!, StudioBooking.ConfirmedState, visit);
                return ToBookingDto(row!, zone, true);
            }
        }

        try
        {
            var r = await _gw.Staff((c, token, t) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId.Value,
                    SendEmail = true,
                },
            }, cancellationToken: t), ct);

            if (r.Visit?.Id is not long visitId)
            {
                await Release(row!);
                throw new StudioException(409, "The class could not be booked.");
            }

            await SetState(row!, StudioBooking.ConfirmedState, visitId);
            return ToBookingDto(row!, zone, false);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var visit = await Settle(() => FindClassVisit(row!, zone, CancellationToken.None));
            if (visit is not null)
            {
                await SetState(row!, StudioBooking.ConfirmedState, visit);
                return ToBookingDto(row!, zone, false);
            }

            if (visit is null && _lastSettleOk)
            {
                await Release(row!);
                throw new StudioException(ex.StatusCode, "Nothing was booked; it is safe to try again.", inner: ex);
            }

            await SetState(row!, StudioBooking.UnknownState);
            throw new StudioException(ex.StatusCode, "The booking may or may not have been made; try again to find out.", true, ex);
        }
        catch (StudioException) when (row is not null && _db.Entry(row).State != EntityState.Detached && row.State == StudioBooking.PendingState)
        {
            await Release(row);
            throw;
        }
    }

    private bool _lastSettleOk;

    /// <summary>Runs a reconcile read on its own short deadline, remembering whether the read itself worked.</summary>
    private async Task<T?> Settle<T>(Func<Task<T?>> read)
    {
        _lastSettleOk = false;
        try
        {
            var result = await read();
            _lastSettleOk = true;
            return result;
        }
        catch (StudioException)
        {
            return default;
        }
    }

    private async Task<long?> FindClassVisit(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone).DateTime);
        var (visits, _) = await Walk<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = SiteClock.ToSdkDate(date.AddDays(-1)),
                RequestEndDate = SiteClock.ToSdkDate(date.AddDays(2)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Visits, r.PaginationResponse);
        }, 1000);

        var ids = visits.Where(v => v.ClassId == row.ClassId && v.LateCancelled != true && v.Id is not null).Select(v => v.Id!.Value).ToList();
        return row.BookingId is { } known && ids.Contains(known) ? known : (ids.Count > 0 ? ids[0] : null);
    }

    // ------------------------------------------------------------------ appointment booking

    public async Task<StudioBookingDto> BookAppointment(ApplicationUser user, int? sessionTypeId, DateTimeOffset? startTime,
        StudioProfile? profile, CancellationToken ct)
    {
        if (sessionTypeId is null || startTime is null)
        {
            throw new StudioException(400, "sessionTypeId and startTime are required.");
        }

        var zone = await _clock.GetZoneAsync(ct);
        var wallStart = TimeZoneInfo.ConvertTime(startTime.Value, zone);
        var wall = DateTime.SpecifyKind(wallStart.DateTime, DateTimeKind.Unspecified);
        var start = SiteClock.FromWall(wall, zone);
        if (start <= DateTimeOffset.UtcNow)
        {
            throw new StudioException(409, "That session time has already started.");
        }

        var type = await RequireAppointmentType(sessionTypeId.Value, ct);
        var increments = await StartTimes(type.Id!.Value, ct);
        if (!increments.Contains(TimeOnly.FromDateTime(wall)))
        {
            throw new StudioException(409, "That is not a time a session can start.");
        }

        var length = TimeSpan.FromMinutes(LengthMinutes(type));
        var day = DateOnly.FromDateTime(wall);
        var (availabilities, _) = await Walk<Availability>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { type.Id.Value },
                // real instants: Mindbody then answers with real offsets
                RequestStartDate = SiteClock.FromWall(day.ToDateTime(TimeOnly.MinValue), zone),
                RequestEndDate = SiteClock.FromWall(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Availabilities, r.PaginationResponse);
        }, 5000);

        var slot = availabilities.FirstOrDefault(a =>
            a.StartDateTime is { } s && a.Staff?.Id is not null && a.Location?.Id is not null &&
            ((s <= start && start <= (a.BookableEndDateTime ?? a.EndDateTime ?? s)) ||
             (s.DateTime <= wall && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? s).DateTime)));
        if (slot is null)
        {
            throw new StudioException(409, "No trainer is free at that time.");
        }

        _logger.LogInformation("Booking session type {Type} with staff {Staff} at location {Location} starting {Start:o}", type.Id, slot.Staff!.Id, slot.Location!.Id, start);
        var clientId = await EnsureClient(user, profile, ct);
        var candidate = new StudioBooking
        {
            UserId = user.Id,
            Kind = StudioBooking.AppointmentKind,
            TargetKey = AppointmentKey(type.Id.Value, start.UtcDateTime),
            MindbodyClientId = clientId,
            SessionTypeId = type.Id,
            StaffId = slot.Staff!.Id,
            LocationId = slot.Location!.Id,
            StartUtc = start.UtcDateTime,
            EndUtc = (start + length).UtcDateTime,
            UpdatedUtc = DateTime.UtcNow,
        };

        var (row, done, reconcile) = await Claim(candidate, ct);
        if (done is not null)
        {
            return ToBookingDto(done, zone, true);
        }

        if (reconcile)
        {
            var existing = await FindAppointment(row!, zone, ct);
            if (existing is not null)
            {
                await SetState(row!, StudioBooking.ConfirmedState, existing);
                return ToBookingDto(row!, zone, true);
            }
        }

        try
        {
            var r = await _gw.Staff((c, token, t) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = slot.Location.Id!.Value,
                    SessionTypeId = type.Id.Value,
                    StaffId = slot.Staff.Id,
                    // Mindbody reads the UTC value of a body timestamp as the studio's wall clock
                    StartDateTime = SiteClock.ToSdkWall(wall),
                    ApplyPayment = false,
                    SendEmail = true,
                },
            }, cancellationToken: t), ct);

            if (r.Appointment?.Id is not long id)
            {
                await Release(row!);
                throw new StudioException(409, "The session could not be booked.");
            }

            await SetState(row!, StudioBooking.ConfirmedState, id);
            return ToBookingDto(row!, zone, false);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var id = await Settle(() => FindAppointment(row!, zone, CancellationToken.None));
            if (id is not null)
            {
                await SetState(row!, StudioBooking.ConfirmedState, id);
                return ToBookingDto(row!, zone, false);
            }

            if (_lastSettleOk)
            {
                await Release(row!);
                throw new StudioException(ex.StatusCode, "Nothing was booked; it is safe to try again.", inner: ex);
            }

            await SetState(row!, StudioBooking.UnknownState);
            throw new StudioException(ex.StatusCode, "The booking may or may not have been made; try again to find out.", true, ex);
        }
        catch (StudioException) when (row is not null && row.State == StudioBooking.PendingState)
        {
            await Release(row);
            throw;
        }
    }

    private async Task<long?> FindAppointment(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var (appts, _) = await Walk<Appointment>(async (offset, limit) =>
        {
            var r = await _gw.Staff((c, token, t) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = row.MindbodyClientId,
                RequestStartDate = SiteClock.ToSdkDate(date.AddDays(-1)),
                RequestEndDate = SiteClock.ToSdkDate(date.AddDays(2)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Appointments, r.PaginationResponse);
        }, 1000);

        return appts.FirstOrDefault(a => a.Id is not null && a.ClientId == row.MindbodyClientId &&
            a.SessionTypeId == row.SessionTypeId && a.StartDateTime is { } s && (s.UtcDateTime == row.StartUtc || s.DateTime == local.DateTime) &&
            a.Status != MindbodyPublicApi.Models.Enums.Status.Cancelled &&
            a.Status != MindbodyPublicApi.Models.Enums.Status.LateCancelled)?.Id;
    }

    // ------------------------------------------------------------------ cancel

    private async Task<StudioBooking> OwnBooking(ApplicationUser user, string kind, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.UserId == user.Id && b.Kind == kind && b.BookingId == bookingId, ct);
        return row ?? throw new StudioException(404, "No such booking.");
    }

    private async Task<bool> BeginCancel(StudioBooking row, CancellationToken ct)
    {
        if (row.State == StudioBooking.CancelledState)
        {
            return false;
        }

        if (row.State != StudioBooking.ConfirmedState)
        {
            throw new StudioException(409, "That booking is not in a state that can be cancelled.");
        }

        if (row.StartUtc <= DateTime.UtcNow)
        {
            throw new StudioException(409, "That booking has already started.");
        }

        row.State = StudioBooking.CancellingState;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new StudioException(409, "That booking is already being cancelled; try again shortly.");
        }

        return true;
    }

    private static bool IsLate(StudioBooking row) => row.StartUtc - DateTime.UtcNow < LateCancelWindow;

    public async Task<StudioCancelDto> CancelClass(ApplicationUser user, long bookingId, CancellationToken ct)
    {
        var row = await OwnBooking(user, StudioBooking.ClassKind, bookingId, ct);
        if (!await BeginCancel(row, ct))
        {
            return new StudioCancelDto(row.Kind, bookingId, true, row.LateCancelled);
        }

        var zone = await _clock.GetZoneAsync(ct);
        var late = IsLate(row);
        try
        {
            if (await FindClassVisit(row, zone, ct) != bookingId)
            {
                throw new StudioException(404, "No such booking.");
            }

            await _gw.Staff((c, token, t) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.ClassId!.Value,
                    ClientId = row.MindbodyClientId,
                    VisitId = checked((int)bookingId),
                    LateCancel = late,
                    SendEmail = true,
                },
            }, cancellationToken: t), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var visit = await Settle(() => FindClassVisit(row, zone, CancellationToken.None));
            if (_lastSettleOk && visit is not null)
            {
                await SetState(row, StudioBooking.ConfirmedState);
                throw new StudioException(ex.StatusCode, "The booking was not cancelled; it is safe to try again.", inner: ex);
            }

            if (!_lastSettleOk)
            {
                throw new StudioException(ex.StatusCode, "The cancellation may or may not have happened; try again to find out.", true, ex);
            }
        }
        catch (StudioException)
        {
            await SetState(row, StudioBooking.ConfirmedState);
            throw;
        }

        await SetState(row, StudioBooking.CancelledState, late: late);
        return new StudioCancelDto(row.Kind, bookingId, true, late);
    }

    public async Task<StudioCancelDto> CancelAppointment(ApplicationUser user, long bookingId, CancellationToken ct)
    {
        var row = await OwnBooking(user, StudioBooking.AppointmentKind, bookingId, ct);
        if (!await BeginCancel(row, ct))
        {
            return new StudioCancelDto(row.Kind, bookingId, true, row.LateCancelled);
        }

        var zone = await _clock.GetZoneAsync(ct);
        var late = IsLate(row);
        try
        {
            if (await FindAppointment(row, zone, ct) != bookingId)
            {
                throw new StudioException(404, "No such booking.");
            }

            await _gw.Staff((c, token, t) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest
                {
                    AppointmentId = bookingId,
                    Execute = late ? "latecancel" : "cancel",
                    SendEmail = true,
                },
            }, cancellationToken: t), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var still = await Settle(() => FindAppointment(row, zone, CancellationToken.None));
            if (_lastSettleOk && still is not null)
            {
                await SetState(row, StudioBooking.ConfirmedState);
                throw new StudioException(ex.StatusCode, "The booking was not cancelled; it is safe to try again.", inner: ex);
            }

            if (!_lastSettleOk)
            {
                throw new StudioException(ex.StatusCode, "The cancellation may or may not have happened; try again to find out.", true, ex);
            }
        }
        catch (StudioException)
        {
            await SetState(row, StudioBooking.ConfirmedState);
            throw;
        }

        await SetState(row, StudioBooking.CancelledState, late: late);
        return new StudioCancelDto(row.Kind, bookingId, true, late);
    }

    // ------------------------------------------------------------------ admin

    public async Task<StudioBookingDto> BookClassForShopper(string? shopperUserName, int? classId, StudioProfile? profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopperUserName))
        {
            throw new StudioException(400, "shopperUserName is required.");
        }

        var shopper = await RequireUser(shopperUserName);
        return await BookClassCore(shopper, classId, profile, true, ct);
    }
}
