using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using Mb = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio features on top of Mindbody (through the SDK) and the app database. Every Mindbody call goes through
/// <see cref="Call{T}"/>: staff token, total time budget, one re-issue on a rejected token, one error ladder.
/// Writes follow claim (app DB) -> SDK call -> record; an unknown outcome is settled by re-reading Mindbody.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxSlotDays = 366;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan InFlightWait = TimeSpan.FromSeconds(10);

    private readonly MindbodyPublicApiClient _mb;
    private readonly StaffTokenProvider _tokens;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient mb, StaffTokenProvider tokens, SiteClock clock, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _tokens = tokens;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private string Site => _tokens.SiteId;

    /// <summary>The store refused a second claim on the same primary key (relational: DbUpdateException; in-memory: ArgumentException).</summary>
    private static bool IsClaimRefused(Exception ex) => ex is DbUpdateException or ArgumentException;

    // ------------------------------------------------------------------ Mindbody call plumbing

    private async Task<T> Call<T>(Func<string, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await _tokens.GetAsync(cts.Token);
                try
                {
                    return await call(token, cts.Token);
                }
                catch (ApiException ex) when (attempt == 0 && (int)ex.StatusCode is 401 or 403)
                {
                    _tokens.Invalidate(token); // the token may have been revoked or expired: issue a new one once
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio service did not answer in time.", null, write);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw MindbodyErrors.Translate(ex, write, _logger);
        }
    }

    private async Task<(List<T> Items, int? Total, bool Partial)> ReadAll<T>(
        Func<string, int, CancellationToken, Task<(IReadOnlyList<T>? Items, Mb.PaginationResponse? Page)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        int? total = null;
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var current = offset;
            var (items, pagination) = await Call((tok, c) => page(tok, current, c), false, ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = pagination?.TotalResults ?? total;
            offset += count;
            if (count == 0 || (total is not null ? offset >= total : count < PageSize))
                return (all, total, false);
        }
        return (all, total, true); // stopped at the page cap with more available
    }

    // ------------------------------------------------------------------ F1: classes

    public async Task<ClassListResponse> ListClassesAsync(string user, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = TimeZoneInfo.ConvertTime(_clock.UtcNow, zone).Date;
        var start = (from ?? today).Date;
        var end = (to ?? (from is null ? today.AddDays(7) : start.AddDays(7))).Date;
        if (end < start) throw new StudioException(400, "'from' must not be after 'to'.");

        var clientId = (await FindLinkAsync(user, ct))?.MindbodyClientId;
        var windowStart = SiteClock.LocalToWire(start, zone);
        var windowEnd = SiteClock.LocalToWire(end.AddDays(1), zone);
        var now = _clock.UtcNow;

        // Mindbody compares class dates only, so ask for a day more on each side and trim by instant below.
        var (classes, total, partial) = await ReadAll<Mb.Class>(async (tok, offset, c) =>
        {
            var r = await _mb.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestStartDateTime = SiteClock.LocalToWire(start.AddDays(-1), zone),
                RequestEndDateTime = SiteClock.LocalToWire(end.AddDays(1), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var result = new List<(DateTimeOffset Start, ClassDto Dto)>();
        foreach (var c in classes)
        {
            if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
            if (!Attendable(c)) continue;
            var s = SiteClock.ToInstant(c.StartDateTime.Value, zone);
            var e = SiteClock.ToInstant(c.EndDateTime.Value, zone);
            if (e <= now || s < windowStart || s >= windowEnd) continue;
            result.Add((s, ToDto(c, s, e, zone)));
        }
        var ordered = result.OrderBy(r => r.Start).ThenBy(r => r.Dto.Id).Select(r => r.Dto).ToList();
        return new ClassListResponse(ordered, total ?? classes.Count, partial);
    }

    private static bool Attendable(Mb.Class c)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) return false;
        if (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity) return false;
        return true;
    }

    private static ClassDto ToDto(Mb.Class c, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone) => new(
        c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
        SiteClock.Format(start, zone), SiteClock.Format(end, zone),
        c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, c.MaxCapacity, c.TotalBooked);

    // ------------------------------------------------------------------ F2: session times

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateTime from, DateTime to, CancellationToken ct)
    {
        if (to.Date < from.Date) throw new StudioException(400, "'from' must not be after 'to'.");
        if ((to.Date - from.Date).TotalDays > MaxSlotDays) throw new StudioException(400, $"The range may not exceed {MaxSlotDays} days.");
        var zone = await _clock.GetZoneAsync(ct);
        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var (times, partial) = await GetActiveTimesAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        var now = _clock.UtcNow;

        var slots = new List<SlotDto>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = SiteClock.LocalToWire(day + t, zone);
                if (start <= now) continue;
                slots.Add(new SlotDto(sessionTypeId, SiteClock.Format(start, zone), SiteClock.Format(start + length, zone)));
            }
        }
        return new SlotListResponse(sessionTypeId, slots, partial);
    }

    private async Task<Mb.SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, _, _) = await ReadAll<Mb.SessionType>(async (tok, offset, c) =>
        {
            var r = await _mb.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        var found = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (found is null) throw new StudioException(404, $"The studio has no session type {sessionTypeId}.");
        if (found.Type is not null && !found.Type.Is("Appointment"))
            throw new StudioException(422, $"Session type {sessionTypeId} is not a one-to-one session type.");
        return found;
    }

    private async Task<(List<TimeSpan> Times, bool Partial)> GetActiveTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var (raw, _, partial) = await ReadAll<string>(async (tok, offset, c) =>
        {
            var r = await _mb.AppointmentApi.GetActiveSessionTimes(
                new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
                {
                    SiteId = Site,
                    Authorization = tok,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, cancellationToken: c);
            var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
            return (perType ?? r.ActiveSessionTimes, r.PaginationResponse);
        }, ct);

        var times = new SortedSet<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(dt.TimeOfDay);
            else
            {
                _logger.LogError("Unreadable Mindbody session time '{Value}'.", s);
                throw new StudioException(502, "The studio service returned a session time that could not be read.");
            }
        }
        return (times.ToList(), partial);
    }

    // ------------------------------------------------------------------ client link (create once from the eShop identity)

    private async Task<StudioClientLink?> FindLinkAsync(string user, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == user, ct);
        return link is { Status: StudioClientLink.Linked } ? link : null;
    }

    /// <summary>The Mindbody client id of the shopper, creating the client once (with the first booking's details).</summary>
    public async Task<string> EnsureClientAsync(string user, FirstBookingDetails? details, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == user, ct);
            if (link is { Status: StudioClientLink.Linked }) return link.MindbodyClientId!;

            if (link is null)
            {
                if (details is null || !details.AnyProvided || details.Missing() is { Count: > 0 })
                {
                    var missing = details is null ? new FirstBookingDetails().Missing() : details.Missing();
                    throw new StudioException(422,
                        "This is your first studio booking: please also provide " + string.Join(", ", missing) + ".");
                }
                await ValidateAgainstSiteAsync(details, ct);

                var identity = await ResolveIdentityAsync(user, details);
                var claim = new StudioClientLink
                {
                    UserName = user, Status = StudioClientLink.Pending, FirstName = identity.First, LastName = identity.Last,
                    Email = identity.Email,
                };
                _db.StudioClientLinks.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct); // the claim: the primary key refuses a second creator
                }
                catch (Exception ex) when (IsClaimRefused(ex))
                {
                    _db.ChangeTracker.Clear();
                    await Task.Delay(200, ct);
                    continue; // somebody else holds the claim: wait for them below
                }

                return await CreateClientAsync(claim, identity, details, ct);
            }

            // A claim exists but is not linked yet: wait for the holder, or settle it when it is stale.
            var waited = DateTime.UtcNow + InFlightWait;
            while (DateTime.UtcNow < waited)
            {
                await Task.Delay(500, ct);
                _db.ChangeTracker.Clear();
                var again = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == user, ct);
                if (again is null) break;
                if (again.Status == StudioClientLink.Linked) return again.MindbodyClientId!;
            }
            var current = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == user, ct);
            if (current is null) continue;
            if (current.Status == StudioClientLink.Linked) return current.MindbodyClientId!;
            if (DateTime.UtcNow - current.CreatedUtc > StaleClaim)
            {
                var found = await FindDuplicateAsync(current.FirstName, current.LastName, current.Email, ct);
                if (found is not null)
                {
                    current.MindbodyClientId = found;
                    current.Status = StudioClientLink.Linked;
                    await SaveSettledAsync(ct);
                    return found;
                }
                _db.StudioClientLinks.Remove(current); // nothing was created: free the claim and start again
                await SaveSettledAsync(ct);
                continue;
            }
            throw new StudioException(409, "Your studio profile is being set up, please retry in a moment.");
        }
        throw new StudioException(409, "Your studio profile is being set up, please retry in a moment.");
    }

    private async Task SaveSettledAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear(); // another caller settled it first
        }
    }

    private async Task<(string First, string Last, string? Email)> ResolveIdentityAsync(string user, FirstBookingDetails details)
    {
        var email = (await _users.FindByNameAsync(user))?.Email ?? (user.Contains('@') ? user : null);
        var first = details.FirstName?.Trim();
        var last = details.LastName?.Trim();
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
        {
            // The identity carries no name: derive one from the account (mail local part, split on . _ - +).
            var local = (email ?? user).Split('@')[0];
            var parts = local.Split(['.', '_', '-', '+', ' '], StringSplitOptions.RemoveEmptyEntries);
            string Cap(string s) => char.ToUpper(s[0], CultureInfo.InvariantCulture) + s[1..];
            if (string.IsNullOrEmpty(first)) first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
            if (string.IsNullOrEmpty(last)) last = parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Cap)) : "Shopper";
        }
        return (first!, last!, email);
    }

    private async Task ValidateAgainstSiteAsync(FirstBookingDetails d, CancellationToken ct)
    {
        var (locations, _, _) = await ReadAll<Mb.Location>(async (tok, offset, c) =>
        {
            var r = await _mb.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        if (!locations.Any(l => l.Id == d.Location))
            throw new StudioException(422, $"Home location {d.Location} is not one of the studio's locations "
                + $"({string.Join(", ", locations.Select(l => l.Id + " " + l.Name))}).");

        var referral = await Call((tok, c) => _mb.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = tok }, cancellationToken: c), false, ct);
        var valid = referral.ReferralTypes ?? [];
        var match = valid.FirstOrDefault(v => string.Equals(v, d.Referral, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(422, $"'{d.Referral}' is not a way of hearing about the studio. Choose one of: {string.Join(", ", valid)}.");
        d.ReferralSource = match;
    }

    private async Task<string> CreateClientAsync(StudioClientLink claim, (string First, string Last, string? Email) identity,
        FirstBookingDetails details, CancellationToken ct)
    {
        try
        {
            var existing = await FindDuplicateAsync(identity.First, identity.Last, identity.Email, ct);
            string? clientId = existing;
            if (clientId is null)
            {
                var response = await Call((tok, c) => _mb.ClientApi.AddClient(new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = Site,
                    Authorization = tok,
                    Body = new Mb.AddClientRequest
                    {
                        FirstName = identity.First,
                        LastName = identity.Last,
                        Email = identity.Email,
                        AddressLine1 = details.Street,
                        City = details.City,
                        State = details.State,
                        PostalCode = details.Postal,
                        BirthDate = new DateTimeOffset(details.ParseBirthDate()!.Value, TimeSpan.Zero),
                        MobilePhone = details.Mobile,
                        ReferredBy = details.ReferralSource,
                        HomeLocation = new Mb.Location { Id = details.Location },
                    },
                }, cancellationToken: c), true, ct);
                clientId = response.Client?.Id;
                if (string.IsNullOrEmpty(clientId))
                    throw new StudioException(502, "The studio did not return the new client.", null, true);
            }

            claim.MindbodyClientId = clientId;
            claim.Status = StudioClientLink.Linked;
            _db.StudioClientLinks.Update(claim);
            await _db.SaveChangesAsync(ct);
            return clientId;
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: look the client up by the rule's duplicate key before reporting anything.
            string? found = null;
            var reread = false;
            try
            {
                found = await FindDuplicateAsync(identity.First, identity.Last, identity.Email, CancellationToken.None);
                reread = true;
            }
            catch (StudioException) { /* still unknown */ }

            if (found is not null)
            {
                claim.MindbodyClientId = found;
                claim.Status = StudioClientLink.Linked;
                _db.StudioClientLinks.Update(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
                return found;
            }
            if (reread) await ReleaseLinkAsync(claim);
            throw new StudioException(reread ? ex.Status : 503,
                reread ? ex.Message : "The outcome of creating your studio profile is being confirmed, please retry in a moment.", ex);
        }
        catch (StudioException)
        {
            await ReleaseLinkAsync(claim); // refused: free the claim
            throw;
        }
    }

    private async Task ReleaseLinkAsync(StudioClientLink claim)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == claim.UserName && l.Status == StudioClientLink.Pending);
        if (row is not null)
        {
            _db.StudioClientLinks.Remove(row);
            await SaveSettledAsync(CancellationToken.None);
        }
    }

    private async Task<string?> FindDuplicateAsync(string? first, string? last, string? email, CancellationToken ct)
    {
        var (dups, _, _) = await ReadAll<Mb.ClientDuplicate>(async (tok, offset, c) =>
        {
            var r = await _mb.ClientApi.GetClientDuplicates(new MindbodyPublicApi.Requests.ClientApi.GetClientDuplicatesOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestFirstName = first, RequestLastName = last, RequestEmail = email,
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.ClientDuplicates, r.PaginationResponse);
        }, ct);
        return dups.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id)
            && string.Equals(d.FirstName, first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.LastName, last, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    // ------------------------------------------------------------------ F3b / F6: book a class

    private async Task<Mb.Class> GetClassAsync(int classId, bool shopperView, string? clientId, CancellationToken ct)
    {
        // Mindbody looks classes up by date (today only when no dates are sent), so ask for a wide window.
        var zone = await _clock.GetZoneAsync(ct);
        var today = TimeZoneInfo.ConvertTime(_clock.UtcNow, zone).Date;
        var r = await Call((tok, c) => _mb.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
        {
            SiteId = Site,
            Authorization = tok,
            RequestClassIds = [classId],
            RequestStartDateTime = SiteClock.LocalToWire(today.AddDays(-1), zone),
            RequestEndDateTime = SiteClock.LocalToWire(today.AddDays(400), zone),
            RequestHideCanceledClasses = shopperView ? true : null,
            RequestSchedulingWindow = shopperView ? true : null,
            RequestClientId = shopperView ? clientId : null,
            RequestLimit = PageSize,
        }, cancellationToken: c), false, ct);
        var cls = r.Classes?.FirstOrDefault(x => x.Id == classId);
        if (cls is null || cls.StartDateTime is null || cls.EndDateTime is null)
            throw new StudioException(404, $"Class {classId} is not in the timetable" + (shopperView ? " for shoppers." : "."));
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        return cls;
    }

    /// <summary>Books <paramref name="owner"/> into a class. <paramref name="shopperRules"/> = false is the front-desk path.</summary>
    public async Task<(BookingDto Booking, bool Created)> BookClassAsync(string owner, int classId, FirstBookingDetails? details,
        bool shopperRules, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        string clientId;
        if (shopperRules)
            clientId = await EnsureClientAsync(owner, details, ct);
        else
            clientId = (await FindLinkAsync(owner, ct))?.MindbodyClientId
                ?? throw new StudioException(422, $"'{owner}' has no studio profile yet: they must make a first booking themselves.");

        // Before the write: the class must be one this caller may book.
        var existing = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Owner == owner && b.Kind == StudioBooking.ClassKind && b.Key == classId.ToString(CultureInfo.InvariantCulture), ct);
        if (existing is { Status: StudioBooking.Booked })
            return (ToDto(existing, zone), false); // the app retried: the first try already succeeded

        var cls = await GetClassAsync(classId, shopperRules, clientId, ct);
        var start = SiteClock.ToInstant(cls.StartDateTime!.Value, zone);
        var end = SiteClock.ToInstant(cls.EndDateTime!.Value, zone);
        if (shopperRules)
        {
            if (!Attendable(cls) || end <= _clock.UtcNow)
                throw new StudioException(409, "That class cannot be booked (it is full, closed or already over).");
        }

        var key = classId.ToString(CultureInfo.InvariantCulture);
        var template = new StudioBooking
        {
            Owner = owner, Kind = StudioBooking.ClassKind, Key = key, MindbodyClientId = clientId, ClassId = classId,
            StartUtc = start.UtcDateTime, EndUtc = end.UtcDateTime,
        };
        var claim = await ClaimBookingAsync(template, () => FindClassVisitAsync(clientId, classId, start, zone, ct), ct);
        if (claim.Existing is not null) return (ToDto(claim.Existing, zone), false);
        var row = claim.Row!;

        try
        {
            var response = await Call((tok, c) => _mb.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false, RequirePayment = false },
            }, cancellationToken: c), true, ct);
            var visit = response.Visit;
            if (visit?.Id is null)
                throw new StudioException(502, "The studio did not confirm the booking.", null, true);
            if (visit.WaitlistEntryId is not null)
                throw new StudioException(409, "That class is full.");
            return (await SettleBookedAsync(row, visit.Id, zone), true);
        }
        catch (StudioException ex)
        {
            return (await SettleFailedBookingAsync(row, ex, zone,
                () => FindClassVisitAsync(clientId, classId, start, zone, CancellationToken.None)), false);
        }
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTime(start, zone).Date;
        var (visits, _, _) = await ReadAll<Mb.VisitWithWaitlistInfo>(async (tok, offset, c) =>
        {
            var r = await _mb.ClientApi.GetClientSchedule(new MindbodyPublicApi.Requests.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.LocalToWire(day.AddDays(-1), zone),
                RequestEndDate = SiteClock.LocalToWire(day.AddDays(2), zone),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Visits, r.PaginationResponse);
        }, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true
            && !(v.AppointmentStatus is not null && v.AppointmentStatus.Is("Cancelled")))?.Id;
    }

    // ------------------------------------------------------------------ F3c: book a one-to-one session

    public async Task<(BookingDto Booking, bool Created)> BookAppointmentAsync(string owner, int sessionTypeId, DateTimeOffset requested,
        long? staffId, FirstBookingDetails? details, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var clientId = await EnsureClientAsync(owner, details, ct);

        var local = TimeZoneInfo.ConvertTime(requested, zone);
        var start = SiteClock.LocalToWire(local.DateTime, zone);
        var key = sessionTypeId.ToString(CultureInfo.InvariantCulture) + ":" + start.UtcDateTime.ToString("yyyyMMddTHHmm", CultureInfo.InvariantCulture);

        var existing = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Owner == owner && b.Kind == StudioBooking.AppointmentKind && b.Key == key, ct);
        if (existing is { Status: StudioBooking.Booked })
            return (ToDto(existing, zone), false);

        if (start <= _clock.UtcNow) throw new StudioException(422, "That session time is in the past.");
        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var (activeTimes, _) = await GetActiveTimesAsync(sessionTypeId, ct);
        if (!activeTimes.Contains(local.DateTime.TimeOfDay))
            throw new StudioException(422, "That is not a time a session can start at.");

        // Before the write: a trainer must be free at that time (and at the shopper's chosen trainer, when given).
        var (availabilities, _, availPartial) = await ReadAll<Mb.Availability>(async (tok, offset, c) =>
        {
            var r = await _mb.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = SiteClock.LocalToWire(local.Date, zone),
                RequestEndDate = SiteClock.LocalToWire(local.Date, zone),
                RequestStaffIds = staffId is null ? null : [(int)staffId.Value],
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength.Value : 60);
        // Every trainer whose free window holds the time, one availability per trainer.
        var candidates = availabilities.Where(a =>
                a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null
                && (staffId is null || a.Staff.Id == staffId)
                && SiteClock.ToInstant(a.StartDateTime.Value, zone) <= start
                && start <= (a.BookableEndDateTime is { } be
                    ? SiteClock.ToInstant(be, zone)
                    : SiteClock.ToInstant(a.EndDateTime ?? a.StartDateTime.Value, zone) - length))
            .GroupBy(a => a.Staff!.Id).Select(g => g.First()).ToList();
        if (candidates.Count == 0)
        {
            if (availPartial) throw new StudioException(503, "Availability could not be fully read, please retry.");
            throw new StudioException(409, "No trainer is free at that time.");
        }

        var end = start + length;
        var template = new StudioBooking
        {
            Owner = owner, Kind = StudioBooking.AppointmentKind, Key = key, MindbodyClientId = clientId,
            SessionTypeId = sessionTypeId, StaffId = candidates[0].Staff!.Id, StartUtc = start.UtcDateTime, EndUtc = end.UtcDateTime,
        };
        var claim = await ClaimBookingAsync(template, () => FindAppointmentAsync(clientId, sessionTypeId, start, zone, null, ct), ct);
        if (claim.Existing is not null) return (ToDto(claim.Existing, zone), false);
        var row = claim.Row!;

        try
        {
            for (var i = 0; ; i++)
            {
                var chosen = candidates[i];
                try
                {
                    var response = await Call((tok, c) => _mb.AppointmentApi.AddAppointment(
                        new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                        {
                            SiteId = Site,
                            Authorization = tok,
                            Body = new Mb.AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = chosen.Location!.Id!.Value,
                                SessionTypeId = sessionTypeId,
                                StaffId = chosen.Staff!.Id,
                                StartDateTime = start,
                            },
                        }, cancellationToken: c), true, ct);
                    if (response.Appointment?.Id is null)
                        throw new StudioException(502, "The studio did not confirm the booking.", null, true);
                    row.StaffId = chosen.Staff.Id;
                    return (await SettleBookedAsync(row, response.Appointment.Id, zone), true);
                }
                // A refusal (not an unknown outcome) of one trainer: when the shopper did not name one, try the next.
                catch (StudioException refused) when (!refused.OutcomeUnknown && refused.Status is 409 or 422
                    && staffId is null && i + 1 < candidates.Count)
                {
                    _logger.LogInformation("Trainer {Staff} refused the booking ({Reason}); trying the next one.", chosen.Staff!.Id, refused.Message);
                }
            }
        }
        catch (StudioException ex)
        {
            return (await SettleFailedBookingAsync(row, ex, zone,
                () => FindAppointmentAsync(clientId, sessionTypeId, start, zone, null, CancellationToken.None)), false);
        }
    }

    private async Task<long?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, TimeZoneInfo zone,
        long? appointmentId, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTime(start, zone).Date;
        var (appointments, _, _) = await ReadAll<Mb.Appointment>(async (tok, offset, c) =>
        {
            var r = await _mb.AppointmentApi.GetStaffAppointments(
                new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = Site,
                    Authorization = tok,
                    RequestClientId = clientId,
                    RequestStartDate = SiteClock.LocalToWire(day, zone),
                    RequestEndDate = SiteClock.LocalToWire(day.AddDays(1), zone),
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        return appointments.FirstOrDefault(a => a.Id is not null && a.StartDateTime is not null
            && a.SessionTypeId == sessionTypeId
            && SiteClock.ToInstant(a.StartDateTime.Value, zone) == start
            && !(a.Status is not null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"))))?.Id;
    }

    // ------------------------------------------------------------------ claim / settle helpers

    private sealed record Claim(StudioBooking? Row, StudioBooking? Existing);

    /// <summary>
    /// Claims (owner, kind, key) before Mindbody is called. The primary key refuses the second claimant; the loser
    /// reads the row: Booked -> the earlier result is returned as a success, in flight -> wait, stale -> settle.
    /// </summary>
    private async Task<Claim> ClaimBookingAsync(StudioBooking template, Func<Task<long?>> findAtMindbody, CancellationToken ct)
    {
        for (var round = 0; round < 4; round++)
        {
            _db.ChangeTracker.Clear();
            var row = Copy(template);
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(row, null);
            }
            catch (Exception ex) when (IsClaimRefused(ex))
            {
                _db.ChangeTracker.Clear();
            }

            var deadline = DateTime.UtcNow + InFlightWait;
            while (true)
            {
                var existing = await _db.StudioBookings.FirstOrDefaultAsync(b =>
                    b.Owner == template.Owner && b.Kind == template.Kind && b.Key == template.Key, ct);
                if (existing is null) break; // released by the other caller: claim again
                if (existing.Status == StudioBooking.Booked) return new Claim(null, existing);
                if (existing.Status == StudioBooking.Cancelled)
                {
                    // Re-booking after a cancel: reuse the row (guarded by the Status concurrency token).
                    existing.Status = StudioBooking.Pending;
                    existing.MindbodyId = null;
                    existing.StaffId = template.StaffId;
                    existing.StartUtc = template.StartUtc;
                    existing.EndUtc = template.EndUtc;
                    existing.MindbodyClientId = template.MindbodyClientId;
                    existing.UpdatedUtc = DateTime.UtcNow;
                    try
                    {
                        await _db.SaveChangesAsync(ct);
                        return new Claim(existing, null);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.ChangeTracker.Clear();
                        continue; // another caller reclaimed it first
                    }
                }
                if (DateTime.UtcNow - existing.UpdatedUtc > StaleClaim)
                {
                    // Pending/Cancelling for too long: the earlier caller died or never learned the outcome. Re-read Mindbody.
                    var id = await findAtMindbody();
                    if (id is not null && existing.Status == StudioBooking.Pending)
                    {
                        existing.MindbodyId = id;
                        existing.Status = StudioBooking.Booked;
                        existing.UpdatedUtc = DateTime.UtcNow;
                        await SaveSettledAsync(ct);
                        return new Claim(null, existing);
                    }
                    if (existing.Status == StudioBooking.Pending)
                    {
                        _db.StudioBookings.Remove(existing);
                        await SaveSettledAsync(ct);
                        break;
                    }
                    throw new StudioException(409, "Another request for this booking is being processed, please retry.");
                }
                if (DateTime.UtcNow > deadline)
                    throw new StudioException(409, "Another request for this booking is being processed, please retry.");
                await Task.Delay(500, ct);
                _db.ChangeTracker.Clear();
            }
        }
        throw new StudioException(409, "Another request for this booking is being processed, please retry.");
    }

    private static StudioBooking Copy(StudioBooking t) => new()
    {
        Owner = t.Owner, Kind = t.Kind, Key = t.Key, Status = StudioBooking.Pending, MindbodyClientId = t.MindbodyClientId,
        ClassId = t.ClassId, SessionTypeId = t.SessionTypeId, StaffId = t.StaffId, StartUtc = t.StartUtc, EndUtc = t.EndUtc,
        UpdatedUtc = DateTime.UtcNow,
    };

    private async Task<BookingDto> SettleBookedAsync(StudioBooking row, long? mindbodyId, TimeZoneInfo zone)
    {
        row.MindbodyId = mindbodyId;
        row.Status = StudioBooking.Booked;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(row, zone);
    }

    /// <summary>
    /// A booking write did not succeed. Re-read Mindbody first (the write may have landed, or the client may
    /// already be booked): found -> success; refused or not found -> release the claim; still unknown -> keep it.
    /// </summary>
    private async Task<BookingDto> SettleFailedBookingAsync(StudioBooking row, StudioException failure, TimeZoneInfo zone,
        Func<Task<long?>> findAtMindbody)
    {
        long? found = null;
        var reread = false;
        if (failure.Status != 404 && failure.Status != 500)
        {
            try
            {
                found = await findAtMindbody();
                reread = true;
            }
            catch (StudioException) { /* the re-read failed too: unknown */ }
        }

        if (found is not null)
        {
            _logger.LogInformation("Booking {Kind}/{Key} for {Owner} was found at Mindbody after a failed answer.", row.Kind, row.Key, row.Owner);
            return await SettleBookedAsync(row, found, zone);
        }

        if (failure.OutcomeUnknown && !reread)
        {
            _logger.LogError("Booking {Kind}/{Key} for {Owner}: outcome unknown, claim kept Pending.", row.Kind, row.Key, row.Owner);
            throw new StudioException(503, "The outcome of your booking is being confirmed, please retry in a moment.", failure);
        }

        await ReleaseBookingAsync(row); // refused (or nothing was found): a retry may try again
        throw failure;
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        _db.ChangeTracker.Clear();
        var current = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.Owner == row.Owner && b.Kind == row.Kind && b.Key == row.Key && b.Status == StudioBooking.Pending);
        if (current is null) return;
        _db.StudioBookings.Remove(current);
        await SaveSettledAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ F4: cancel

    public Task<CancelledBookingDto> CancelClassBookingAsync(string owner, long bookingId, CancellationToken ct)
        => CancelAsync(owner, StudioBooking.ClassKind, bookingId, ct);

    public Task<CancelledBookingDto> CancelAppointmentBookingAsync(string owner, long bookingId, CancellationToken ct)
        => CancelAsync(owner, StudioBooking.AppointmentKind, bookingId, ct);

    private async Task<CancelledBookingDto> CancelAsync(string owner, string kind, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Owner == owner && b.Kind == kind && b.MindbodyId == bookingId, ct);
        if (row is null) throw new StudioException(404, "You have no such booking."); // never reveals other people's bookings
        var done = new CancelledBookingDto(bookingId, kind, "cancelled");
        if (row.Status == StudioBooking.Cancelled) return done; // a repeated cancel is a success

        var zone = await _clock.GetZoneAsync(ct);
        if (row.Status == StudioBooking.Booked)
        {
            row.Status = StudioBooking.Cancelling; // guarded by the Status concurrency token
            row.UpdatedUtc = DateTime.UtcNow;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.ChangeTracker.Clear();
                var again = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Owner == owner && b.Kind == kind && b.MindbodyId == bookingId, ct);
                if (again is { Status: StudioBooking.Cancelled }) return done;
                throw new StudioException(409, "Another request for this booking is being processed, please retry.");
            }
        }

        try
        {
            if (kind == StudioBooking.ClassKind)
            {
                await Call((tok, c) => _mb.ClassApi.RemoveClientFromClass(
                    new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                    {
                        SiteId = Site,
                        Authorization = tok,
                        Body = new Mb.RemoveClientFromClassRequest
                        {
                            ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, VisitId = (int)bookingId,
                        },
                    }, cancellationToken: c), true, ct);
            }
            else
            {
                await Call((tok, c) => _mb.AppointmentApi.UpdateAppointment(
                    new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                    {
                        SiteId = Site,
                        Authorization = tok,
                        Body = new Mb.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, cancellationToken: c), true, ct);
            }
        }
        catch (StudioException ex)
        {
            // Re-read: it may already be cancelled (our earlier try landed, or somebody cancelled it at the desk).
            bool? gone = null;
            try
            {
                gone = kind == StudioBooking.ClassKind
                    ? await FindClassVisitAsync(row.MindbodyClientId, row.ClassId!.Value, new DateTimeOffset(row.StartUtc, TimeSpan.Zero), zone, CancellationToken.None) is null
                    : await FindAppointmentAsync(row.MindbodyClientId, row.SessionTypeId!.Value, new DateTimeOffset(row.StartUtc, TimeSpan.Zero), zone, bookingId, CancellationToken.None) is null;
            }
            catch (StudioException) { /* unknown */ }

            if (gone == true) return await MarkCancelledAsync(row, done);
            if (gone == false && !ex.OutcomeUnknown)
            {
                row.Status = StudioBooking.Booked; // refused (for example inside the late-cancel window): still booked
                row.UpdatedUtc = DateTime.UtcNow;
                await SaveSettledAsync(CancellationToken.None);
                throw;
            }
            _logger.LogError("Cancel {Kind}/{Id} for {Owner}: outcome unknown, kept Cancelling.", kind, bookingId, owner);
            throw new StudioException(503, "The outcome of your cancellation is being confirmed, please retry in a moment.", ex);
        }
        return await MarkCancelledAsync(row, done);
    }

    private async Task<CancelledBookingDto> MarkCancelledAsync(StudioBooking row, CancelledBookingDto done)
    {
        row.Status = StudioBooking.Cancelled;
        row.UpdatedUtc = DateTime.UtcNow;
        await SaveSettledAsync(CancellationToken.None);
        return done;
    }

    // ------------------------------------------------------------------ F5: trainers

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, partial) = await ReadAll<Mb.Staff>(async (tok, offset, c) =>
        {
            var r = await _mb.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);

        var trainers = staff.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        return new TrainerListResponse(trainers, total ?? staff.Count, partial);
    }

    // ------------------------------------------------------------------ mapping

    private static BookingDto ToDto(StudioBooking b, TimeZoneInfo zone) => new(
        b.MindbodyId ?? 0, b.Kind, b.Status == StudioBooking.Booked ? "booked" : b.Status.ToLowerInvariant(), b.ClassId, b.SessionTypeId, b.StaffId,
        SiteClock.Format(new DateTimeOffset(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc)), zone),
        SiteClock.Format(new DateTimeOffset(DateTime.SpecifyKind(b.EndUtc, DateTimeKind.Utc)), zone));
}
