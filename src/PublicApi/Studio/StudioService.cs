using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using MbEnums = MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: classes, session times, bookings, cancellations, trainers.</summary>
public class StudioService
{
    private const int PAGE_SIZE = 100;
    private const int MAX_PAGES = 50;
    private const int MAX_RANGE_DAYS = 366;
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(60);

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly StudioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, SiteClock clock, StudioClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _clock = clock;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    private record ClientLink(string Id, long? UniqueId);

    // ------------------------------------------------------------------ plumbing

    /// <summary>Bounds the whole request and keeps provider trouble out of the 500 branch.</summary>
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var budget = MindbodyGateway.Budget(ct);
        try
        {
            return await body(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.", 5);
        }
        catch (MindbodyOutcomeUnknownException ex)
        {
            throw StudioException.Unavailable("The studio did not confirm the request; please try again.", ex);
        }
    }

    private async Task<(List<T> Items, bool Complete)> PageAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MAX_PAGES; page++)
        {
            var (items, total) = await fetch(offset, PAGE_SIZE, ct);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            offset += count;
            if (count == 0 || (total.HasValue && offset >= total.Value))
                return (all, true);
        }
        return (all, false);
    }

    private static string Norm(string user) => user.Trim().ToLowerInvariant();

    private static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-03-15.");
    }

    private static (DateOnly From, DateOnly To) ResolveRange(string? from, string? to, DateOnly today, int defaultSpanDays)
    {
        var f = ParseDate(from, "from") ?? today;
        var t = ParseDate(to, "to") ?? f.AddDays(defaultSpanDays);
        if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MAX_RANGE_DAYS)
            throw StudioException.BadRequest($"The range may not be longer than {MAX_RANGE_DAYS} days.");
        return (f, t);
    }

    private async Task<ClientLink?> GetLinkAsync(string user, CancellationToken ct)
    {
        var claim = await _claims.GetAsync("client:" + Norm(user), ct);
        return claim is { Status: StudioClaim.DONE, Ref1: not null }
            ? new ClientLink(claim.Ref1, long.TryParse(claim.Ref2, out var u) ? u : null)
            : null;
    }

    // ------------------------------------------------------------------ 1. classes

    private Task<(List<Class> Items, bool Complete)> FetchClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids,
        bool hideCanceled, bool schedulingWindow, string? clientId, CancellationToken ct) =>
        PageAsync<Class>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestStartDateTime = SiteClock.DateParam(from),
                RequestEndDateTime = SiteClock.DateParam(to),
                RequestClassIds = ids,
                RequestHideCanceledClasses = hideCanceled,
                RequestSchedulingWindow = schedulingWindow,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    private static bool HasRoom(Class c)
    {
        if (c.MaxCapacity.HasValue && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value) return false;
        if (c.WebCapacity is > 0 && (c.WebBooked ?? 0) >= c.WebCapacity.Value) return false;
        return true;
    }

    private static int? SpotsLeft(Class c)
    {
        int? left = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null;
        if (c.WebCapacity is > 0)
        {
            var web = Math.Max(0, c.WebCapacity.Value - (c.WebBooked ?? 0));
            left = left.HasValue ? Math.Min(left.Value, web) : web;
        }
        return left;
    }

    private static string? TrainerName(Staff? s) =>
        string.IsNullOrWhiteSpace(s?.DisplayName) ? s?.Name : s!.DisplayName;

    public Task<StudioListResponse<StudioClassDto>> ListClassesAsync(string? user, string? from, string? to, CancellationToken ct) =>
        RunAsync(async t =>
        {
            var zone = await _clock.GetZoneAsync(t);
            var (f, e) = ResolveRange(from, to, SiteClock.Today(zone), 7);
            var link = user == null ? null : await GetLinkAsync(user, t);
            var (classes, complete) = await FetchClassesAsync(f, e, null, hideCanceled: true, schedulingWindow: true, link?.Id, t);

            var now = DateTimeOffset.UtcNow;
            var items = new List<StudioClassDto>();
            foreach (var c in classes)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                if (c.IsCanceled == true || c.Active == false) continue;
                if (link != null && c.IsAvailable == false) continue;
                if (!HasRoom(c)) continue;
                var start = SiteClock.ToOffset(c.StartDateTime.Value.DateTime, zone);
                var end = SiteClock.ToOffset(c.EndDateTime.Value.DateTime, zone);
                if (start <= now) continue;
                var day = DateOnly.FromDateTime(start.DateTime);
                if (day < f || day > e) continue;
                items.Add(new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, start, end, c.Location?.Id,
                    c.Location?.Name, TrainerName(c.Staff), c.MaxCapacity, SpotsLeft(c)));
            }
            return new StudioListResponse<StudioClassDto>(items.OrderBy(i => i.StartTime).ThenBy(i => i.Id).ToList(), complete);
        }, ct);

    // ------------------------------------------------------------------ 2. session times

    private async Task<SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, complete) = await PageAsync<SessionType>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

        var type = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type == null)
        {
            if (!complete) throw StudioException.Unavailable("The studio's session types could not be read in full; please try again.");
            throw StudioException.NotFound($"The studio has no session type {sessionTypeId}.");
        }
        if (type.Type != null && !type.Type.Is("Appointment"))
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session.");
        return type;
    }

    private async Task<List<TimeOnly>> GetStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, ro, tk), ct);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var times = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod))
                times.Add(tod);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                times.Add(TimeOnly.FromDateTime(dto.DateTime));
        }
        return times.ToList();
    }

    private static int LengthMinutes(SessionType type)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is null or <= 0)
            throw new StudioException(422, $"The studio has not set a length for session type {type.Id}.");
        return minutes.Value;
    }

    public Task<StudioListResponse<StudioSlotDto>> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct) =>
        RunAsync(async t =>
        {
            if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
            var zone = await _clock.GetZoneAsync(t);
            var today = SiteClock.Today(zone);
            var f = ParseDate(from, "from");
            var e = ParseDate(to, "to");
            if (f == null || e == null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
            if (e < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (e.Value.DayNumber - f.Value.DayNumber > MAX_RANGE_DAYS)
                throw StudioException.BadRequest($"The range may not be longer than {MAX_RANGE_DAYS} days.");

            var type = await GetAppointmentTypeAsync(sessionTypeId.Value, t);
            var length = LengthMinutes(type);
            var grid = await GetStartGridAsync(sessionTypeId.Value, t);

            var now = DateTimeOffset.UtcNow;
            var items = new List<StudioSlotDto>();
            for (var day = f.Value; day <= e.Value; day = day.AddDays(1))
            {
                if (day < today) continue;
                foreach (var tod in grid)
                {
                    var local = day.ToDateTime(tod);
                    if (zone.IsInvalidTime(local)) continue; // does not exist on a spring-forward day
                    var start = SiteClock.ToOffset(local, zone);
                    if (start <= now) continue;
                    var end = SiteClock.ToOffset(local.AddMinutes(length), zone);
                    items.Add(new StudioSlotDto(sessionTypeId.Value, start, end));
                }
            }
            return new StudioListResponse<StudioSlotDto>(items, true);
        }, ct);

    // ------------------------------------------------------------------ claims

    /// <summary>Waits briefly for a claim another request holds to finish.</summary>
    private async Task<StudioClaim?> WaitForClaimAsync(string key, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            var claim = await _claims.GetAsync(key, ct);
            if (claim == null || claim.Status == StudioClaim.DONE) return claim;
            await Task.Delay(300, ct);
        }
        return await _claims.GetAsync(key, ct);
    }

    private static bool PendingTooLong(StudioClaim claim) =>
        DateTime.SpecifyKind(claim.CreatedUtc, DateTimeKind.Utc) < DateTime.UtcNow - PendingGrace;

    // ------------------------------------------------------------------ the shopper's studio client

    /// <summary>The Mindbody client id the studio keeps for an eShop user: stable, so a lost claim can be found again.</summary>
    private static string ClientIdFor(string user)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-studio-client:" + Norm(user)));
        var number = BitConverter.ToUInt64(hash, 0) % 100_000_000_000UL; // 11 digits
        return "7" + number.ToString("D11", CultureInfo.InvariantCulture);
    }

    private async Task<ClientWithSuspensionInfo?> FindClientAsync(string clientId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Token,
            RequestClientIDs = new[] { clientId },
            RequestIncludeInactive = true,
        }, ro, tk), ct);
        return r.Clients?.FirstOrDefault(x => x.Id == clientId);
    }

    private async Task<(string? Email, string FirstName, string LastName)> IdentityOfAsync(string user)
    {
        var account = await _users.FindByNameAsync(user);
        var email = account?.Email ?? (user.Contains('@') ? user : null);
        var local = (email ?? user).Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "eShop";
        return (email, first, last);
    }

    private static List<string> MissingDetails(StudioClientDetails d)
    {
        var missing = new List<string>();
        if (d.ResolvedHomeLocation is null or <= 0) missing.Add("homeLocationId");
        if (d.ResolvedStreet == null) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (d.ResolvedPostalCode == null) missing.Add("postalCode");
        if (d.ResolvedBirthDate == null) missing.Add("birthDate");
        if (d.ResolvedMobile == null) missing.Add("mobilePhone");
        if (d.ResolvedReferral == null) missing.Add("referredBy");
        return missing;
    }

    /// <summary>The studio client for this user; creates it (once) from the first booking's details.</summary>
    private async Task<ClientLink> EnsureClientAsync(string user, StudioClientDetails details, CancellationToken ct)
    {
        var key = "client:" + Norm(user);
        for (var round = 0; round < 3; round++)
        {
            var existing = await GetLinkAsync(user, ct);
            if (existing != null) return existing;

            var newId = ClientIdFor(user);
            var claimed = await _claims.TryClaimAsync(key, user, newId, null, ct);
            if (!claimed)
            {
                // Someone else (a repeated request) is creating it, or crashed doing so: settle it.
                var claim = await WaitForClaimAsync(key, ct);
                if (claim is { Status: StudioClaim.DONE, Ref1: not null })
                    return new ClientLink(claim.Ref1, long.TryParse(claim.Ref2, out var u) ? u : null);
                if (claim == null) continue;
                var found = await FindClientAsync(newId, ct);
                if (found != null)
                {
                    await _claims.CompleteAsync(key, found.Id, found.UniqueId?.ToString(CultureInfo.InvariantCulture));
                    return new ClientLink(found.Id!, found.UniqueId);
                }
                if (!PendingTooLong(claim))
                    throw StudioException.Conflict("Your studio profile is being created; please retry in a moment.");
                await _claims.ReleaseAsync(key);
                continue;
            }

            try
            {
                return await CreateClientAsync(user, key, newId, details, ct);
            }
            catch (MindbodyOutcomeUnknownException)
            {
                // The write may have landed: look for the client by the id we chose.
                var found = await FindClientAsync(newId, ct);
                if (found != null)
                {
                    await _claims.CompleteAsync(key, found.Id, found.UniqueId?.ToString(CultureInfo.InvariantCulture));
                    return new ClientLink(found.Id!, found.UniqueId);
                }
                await _claims.ReleaseAsync(key);
                throw StudioException.Unavailable("The studio did not confirm your profile; please try again.");
            }
            catch (StudioException)
            {
                await _claims.ReleaseAsync(key);
                throw;
            }
        }
        throw StudioException.Conflict("Your studio profile is being created; please retry in a moment.");
    }

    private async Task<ClientLink> CreateClientAsync(string user, string key, string newId, StudioClientDetails d, CancellationToken ct)
    {
        // A client the studio already holds under our id (lost claim, restart): link to it.
        var (email, firstName, lastName) = await IdentityOfAsync(user);
        var already = await FindClientAsync(newId, ct);
        if (already != null)
        {
            await _claims.CompleteAsync(key, already.Id, already.UniqueId?.ToString(CultureInfo.InvariantCulture));
            return new ClientLink(already.Id!, already.UniqueId);
        }

        var missing = MissingDetails(d);
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs these details to create your studio profile: " + string.Join(", ", missing) + ".");
        if (!d.TryGetBirthDate(out var birth) || birth > SiteClock.Today(await _clock.GetZoneAsync(ct)))
            throw StudioException.BadRequest("'birthDate' must be a valid date in the past.");

        var homeLocation = d.ResolvedHomeLocation!.Value;
        var (locations, locComplete) = await PageAsync<Location>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (locations.All(l => l.Id != homeLocation))
        {
            if (!locComplete) throw StudioException.Unavailable("The studio's locations could not be read in full; please try again.");
            throw StudioException.BadRequest($"'{homeLocation}' is not one of the studio's locations.");
        }

        var referral = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = c.SiteId, Authorization = c.Token }, ro, tk), ct);
        var referralTypes = referral.ReferralTypes ?? new List<string>();
        var referredBy = d.ResolvedReferral!;
        if (referralTypes.Count > 0)
        {
            var match = referralTypes.FirstOrDefault(r => string.Equals(r, referredBy, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw StudioException.BadRequest("'referredBy' must be one of: " + string.Join(", ", referralTypes) + ".");
            referredBy = match;
        }

        var required = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = c.SiteId, Authorization = c.Token }, ro, tk), ct);
        if (required.RequiredClientFields?.Any(f => string.Equals(f, "Email", StringComparison.OrdinalIgnoreCase)) == true && email == null)
            throw StudioException.BadRequest("The studio needs an email address and your account has none.");

        var response = await _gw.WriteAsync((c, ro, tk) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Token,
            Body = new AddClientRequest
            {
                NewId = newId,
                FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? firstName : d.FirstName.Trim(),
                LastName = string.IsNullOrWhiteSpace(d.LastName) ? lastName : d.LastName.Trim(),
                Email = email,
                AddressLine1 = d.ResolvedStreet,
                City = d.City!.Trim(),
                State = d.State!.Trim(),
                PostalCode = d.ResolvedPostalCode,
                BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = d.ResolvedMobile,
                ReferredBy = referredBy,
                HomeLocation = new Location { Id = homeLocation },
            },
        }, ro, tk), ct);

        var client = response.Client;
        if (client?.Id == null)
            throw StudioException.Unavailable("The studio did not return the new profile.");
        await _claims.CompleteAsync(key, client.Id, client.UniqueId?.ToString(CultureInfo.InvariantCulture));
        return new ClientLink(client.Id, client.UniqueId);
    }

    // ------------------------------------------------------------------ 3a. book a class

    private async Task<Class> FindClassAsync(int classId, bool forShopper, string? clientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteClock.Today(zone);
        var (classes, complete) = await FetchClassesAsync(today, today.AddDays(MAX_RANGE_DAYS), new[] { classId },
            hideCanceled: false, schedulingWindow: forShopper, clientId, ct);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls == null)
        {
            if (!complete) throw StudioException.Unavailable("The class timetable could not be read in full; please try again.");
            throw StudioException.NotFound($"Class {classId} was not found" + (forShopper ? " or is not open for booking." : " in the timetable."));
        }
        if (cls.StartDateTime == null || cls.EndDateTime == null) throw StudioException.NotFound($"Class {classId} has no schedule.");
        return cls;
    }

    /// <summary>Whether a class can be booked now (not cancelled, not started, not full, open to the shopper).</summary>
    private static void EnsureBookable(Class cls, bool forShopper, bool clientKnown, TimeZoneInfo zone)
    {
        var classId = cls.Id;
        if (cls.IsCanceled == true) throw StudioException.Conflict($"Class {classId} has been cancelled.");
        if (forShopper && cls.Active == false) throw StudioException.NotFound($"Class {classId} is not open for booking.");
        if (SiteClock.ToOffset(cls.StartDateTime!.Value.DateTime, zone) <= DateTimeOffset.UtcNow)
            throw StudioException.Conflict($"Class {classId} has already started.");
        if (!HasRoom(cls)) throw StudioException.Conflict($"Class {classId} is full.");
        if (forShopper && clientKnown && cls.IsAvailable == false)
            throw StudioException.Conflict($"Class {classId} is not available to you.");
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateOnly classDay, CancellationToken ct)
    {
        var (visits, _) = await PageAsync<VisitWithWaitlistInfo>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(classDay.AddDays(-1)),
                RequestEndDate = SiteClock.DateParam(classDay.AddDays(1)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.ClientId == clientId && v.LateCancelled != true
                                          && !IsCancelled(v.AppointmentStatus));
    }

    private static bool IsCancelled(MbEnums.AppointmentStatus? status) =>
        status != null && (status.Is("Cancelled") || status.Is("LateCancelled"));

    private async Task<StudioBookingDto> BookClassForClientAsync(ClientLink link, string owner, Class cls, TimeZoneInfo zone, bool checkExisting, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = SiteClock.ToOffset(cls.StartDateTime!.Value.DateTime, zone);
        var end = SiteClock.ToOffset(cls.EndDateTime!.Value.DateTime, zone);
        var classDay = DateOnly.FromDateTime(start.DateTime);
        var key = $"class:{link.Id}:{classId}";
        StudioBookingDto Dto(long visitId) => new("class", visitId, classId, null, start, end);

        for (var round = 0; round < 3; round++)
        {
            if (await _claims.TryClaimAsync(key, owner, null, classId.ToString(CultureInfo.InvariantCulture), ct))
            {
                try
                {
                    if (checkExisting)
                    {
                        // The studio itself is the record of who is in the class: never book a place twice.
                        var already = await FindClassVisitAsync(link.Id, classId, classDay, ct);
                        if (already?.Id != null)
                        {
                            await _claims.CompleteAsync(key, already.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                            return Dto(already.Id.Value);
                        }
                    }
                    var response = await _gw.WriteAsync((c, ro, tk) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                    {
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                        Body = new AddClientToClassRequest { ClientId = link.Id, ClassId = classId },
                    }, ro, tk), ct);
                    var visitId = response.Visit?.Id ?? throw StudioException.Unavailable("The studio did not return the booking.");
                    await _claims.CompleteAsync(key, visitId.ToString(CultureInfo.InvariantCulture), null);
                    return Dto(visitId);
                }
                catch (MindbodyOutcomeUnknownException)
                {
                    var visit = await FindClassVisitAsync(link.Id, classId, classDay, ct);
                    if (visit?.Id != null)
                    {
                        await _claims.CompleteAsync(key, visit.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                        return Dto(visit.Id.Value);
                    }
                    await _claims.ReleaseAsync(key);
                    throw StudioException.Unavailable("The studio did not confirm the booking; please try again.");
                }
                catch (StudioException ex) when (ex.StatusCode is 409 or 422)
                {
                    // Refused: perhaps because this client is already in the class (e.g. a repeated request
                    // after the claim was lost) - then the booking exists and that is the answer.
                    var visit = await FindClassVisitAsync(link.Id, classId, classDay, ct);
                    if (visit?.Id != null)
                    {
                        await _claims.CompleteAsync(key, visit.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                        return Dto(visit.Id.Value);
                    }
                    await _claims.ReleaseAsync(key);
                    throw;
                }
                catch (StudioException)
                {
                    await _claims.ReleaseAsync(key);
                    throw;
                }
            }

            var claim = await WaitForClaimAsync(key, ct);
            if (claim == null) continue;
            var found = await FindClassVisitAsync(link.Id, classId, classDay, ct);
            if (claim is { Status: StudioClaim.DONE } && found == null)
            {
                // a finished booking the studio no longer holds (cancelled elsewhere): book afresh
                await _claims.ReleaseAsync(key);
                continue;
            }
            if (found?.Id != null)
            {
                await _claims.CompleteAsync(key, found.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                return Dto(found.Id.Value);
            }
            if (!PendingTooLong(claim))
                throw StudioException.Conflict("This booking is already being processed; please retry in a moment.");
            await _claims.ReleaseAsync(key);
        }
        throw StudioException.Conflict("This booking is already being processed; please retry in a moment.");
    }

    public Task<StudioBookingDto> BookClassAsync(string user, ClassBookingRequest request, CancellationToken ct) =>
        RunAsync(async t =>
        {
            if (request.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
            var zone = await _clock.GetZoneAsync(t);
            var link = await GetLinkAsync(user, t);
            var cls = await FindClassAsync(request.ClassId, forShopper: true, link?.Id, zone, t);
            if (link != null)
            {
                // A repeated request (the app resends when it gets no answer) gets the booking it already made.
                var start = SiteClock.ToOffset(cls.StartDateTime!.Value.DateTime, zone);
                var visit = await FindClassVisitAsync(link.Id, request.ClassId, DateOnly.FromDateTime(start.DateTime), t);
                if (visit?.Id != null)
                    return new StudioBookingDto("class", visit.Id.Value, request.ClassId, null, start,
                        SiteClock.ToOffset(cls.EndDateTime!.Value.DateTime, zone));
            }
            var checkedAlready = link != null;
            EnsureBookable(cls, forShopper: true, clientKnown: link != null, zone);
            link ??= await EnsureClientAsync(user, request, t);
            return await BookClassForClientAsync(link, user, cls, zone, checkExisting: !checkedAlready, t);
        }, ct);

    // ------------------------------------------------------------------ 6. admin books a shopper into a class

    public Task<StudioBookingDto> AdminBookClassAsync(string admin, AdminClassBookingRequest request, CancellationToken ct) =>
        RunAsync(async t =>
        {
            if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
            if (request.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
            var shopper = request.Shopper.Trim();

            var link = await GetLinkAsync(shopper, t);
            if (link == null)
            {
                // Not an eShop user the studio knows: perhaps the studio's own client id.
                var found = await FindClientAsync(shopper, t);
                if (found?.Id != null) link = new ClientLink(found.Id, found.UniqueId);
            }
            if (link == null)
            {
                var account = await _users.FindByNameAsync(shopper);
                if (account != null)
                    throw StudioException.Conflict($"'{shopper}' has not booked with the studio yet and has no studio profile.");
                throw StudioException.NotFound($"Shopper '{shopper}' was not found.");
            }

            var zone = await _clock.GetZoneAsync(t);
            var cls = await FindClassAsync(request.ClassId, forShopper: false, null, zone, t);
            var start = SiteClock.ToOffset(cls.StartDateTime!.Value.DateTime, zone);
            var visit = await FindClassVisitAsync(link.Id, request.ClassId, DateOnly.FromDateTime(start.DateTime), t);
            if (visit?.Id != null)
                return new StudioBookingDto("class", visit.Id.Value, request.ClassId, null, start,
                    SiteClock.ToOffset(cls.EndDateTime!.Value.DateTime, zone));
            EnsureBookable(cls, forShopper: false, clientKnown: false, zone);
            return await BookClassForClientAsync(link, admin, cls, zone, checkExisting: false, t);
        }, ct);

    // ------------------------------------------------------------------ 3b. book a one-to-one session

    private async Task<List<Availability>> FetchAvailabilitiesAsync(int sessionTypeId, DateOnly day, CancellationToken ct)
    {
        var (items, complete) = await PageAsync<Availability>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = SiteClock.DateParam(day),
                RequestEndDate = SiteClock.DateParam(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw StudioException.Unavailable("The trainers' availability could not be read in full; please try again.");
        return items;
    }

    private static string PartnerKey(string key) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();

    private async Task<Appointment?> FindAppointmentAsync(string clientId, DateOnly day, long? staffId, string partnerId,
        DateTime startWall, CancellationToken ct)
    {
        var (items, _) = await PageAsync<Appointment>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(day),
                RequestEndDate = SiteClock.DateParam(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        return items.FirstOrDefault(a => a.ClientId == clientId && !AppointmentCancelled(a) &&
            (a.PartnerExternalId == partnerId ||
             (a.StartDateTime?.DateTime == startWall && (staffId == null || a.StaffId == staffId))));
    }

    private static bool AppointmentCancelled(Appointment a) =>
        a.Status != null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"));

    public Task<StudioBookingDto> BookAppointmentAsync(string user, AppointmentBookingRequest request, CancellationToken ct) =>
        RunAsync(async t =>
        {
            if (request.SessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (request.StartTime is null) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with its UTC offset).");

            var zone = await _clock.GetZoneAsync(t);
            var type = await GetAppointmentTypeAsync(request.SessionTypeId, t);
            var length = LengthMinutes(type);

            var startWall = SiteClock.ToWallClock(request.StartTime.Value, zone);
            var start = SiteClock.ToOffset(startWall, zone);
            var end = SiteClock.ToOffset(startWall.AddMinutes(length), zone);
            if (start <= DateTimeOffset.UtcNow) throw StudioException.BadRequest("'startTime' is in the past.");

            // The start must be one the session type can start at...
            var grid = await GetStartGridAsync(request.SessionTypeId, t);
            if (!grid.Contains(TimeOnly.FromDateTime(startWall)))
                throw StudioException.BadRequest("The studio does not start this kind of session at that time. See /api/studio/slots.");

            // ...and a trainer must actually be free then (the trainer and location come from the studio's availability).
            var day = DateOnly.FromDateTime(startWall);
            var availability = (await FetchAvailabilitiesAsync(request.SessionTypeId, day, t))
                .Where(a => a.Staff?.Id != null && a.Location?.Id != null && a.StartDateTime != null && a.EndDateTime != null)
                .OrderBy(a => a.StartDateTime!.Value.DateTime)
                .FirstOrDefault(a =>
                {
                    var last = a.BookableEndDateTime?.DateTime ?? a.EndDateTime!.Value.DateTime.AddMinutes(-length);
                    return a.StartDateTime!.Value.DateTime <= startWall && startWall <= last;
                });
            if (availability == null)
                throw StudioException.Conflict("No trainer is free for that session at that time.");

            var link = await GetLinkAsync(user, t) ?? await EnsureClientAsync(user, request, t);
            var staffId = availability.Staff!.Id!.Value;
            var locationId = availability.Location!.Id!.Value;
            var key = ApptClaimKey(link.Id, request.SessionTypeId, start);
            var partnerId = PartnerKey(key);
            StudioBookingDto Dto(long id) => new("appointment", id, null, request.SessionTypeId, start, end);

            for (var round = 0; round < 3; round++)
            {
                if (await _claims.TryClaimAsync(key, user, null, partnerId, t))
                {
                    try
                    {
                        var response = await _gw.WriteAsync((c, ro, tk) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = c.SiteId,
                            Authorization = c.Token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = link.Id,
                                LocationId = locationId,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = staffId,
                                // Mindbody reads the clock part as the site's wall-clock time when the offset is +00:00
                                // (any other offset is converted in a way that shifts the time), so send it that way.
                                StartDateTime = new DateTimeOffset(startWall, TimeSpan.Zero),
                                PartnerExternalId = partnerId,
                                ApplyPayment = false,
                            },
                        }, ro, tk), t);
                        var id = response.Appointment?.Id ?? throw StudioException.Unavailable("The studio did not return the booking.");
                        await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), null);
                        return Dto(id);
                    }
                    catch (MindbodyOutcomeUnknownException)
                    {
                        var found = await FindAppointmentAsync(link.Id, day, staffId, partnerId, startWall, t);
                        if (found?.Id != null)
                        {
                            await _claims.CompleteAsync(key, found.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                            return Dto(found.Id.Value);
                        }
                        await _claims.ReleaseAsync(key);
                        throw StudioException.Unavailable("The studio did not confirm the booking; please try again.");
                    }
                    catch (StudioException ex) when (ex.StatusCode is 409 or 422)
                    {
                        var found = await FindAppointmentAsync(link.Id, day, staffId, partnerId, startWall, t);
                        if (found?.Id != null)
                        {
                            await _claims.CompleteAsync(key, found.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                            return Dto(found.Id.Value);
                        }
                        await _claims.ReleaseAsync(key);
                        throw;
                    }
                    catch (StudioException)
                    {
                        await _claims.ReleaseAsync(key);
                        throw;
                    }
                }

                var claim = await WaitForClaimAsync(key, t);
                if (claim == null) continue;
                var existing = await FindAppointmentAsync(link.Id, day, staffId, partnerId, startWall, t);
                if (claim is { Status: StudioClaim.DONE } && existing == null)
                {
                    // a finished booking the studio no longer holds (cancelled elsewhere): book afresh
                    await _claims.ReleaseAsync(key);
                    continue;
                }
                if (existing?.Id != null)
                {
                    await _claims.CompleteAsync(key, existing.Id.Value.ToString(CultureInfo.InvariantCulture), null);
                    return Dto(existing.Id.Value);
                }
                if (!PendingTooLong(claim))
                    throw StudioException.Conflict("This booking is already being processed; please retry in a moment.");
                await _claims.ReleaseAsync(key);
            }
            throw StudioException.Conflict("This booking is already being processed; please retry in a moment.");
        }, ct);

    // ------------------------------------------------------------------ 4. cancel

    /// <summary>Runs one cancellation under a claim: the same cancellation arriving twice answers success both times.</summary>
    private async Task<StudioCancelDto> CancelAsync(string kind, string user, long bookingId,
        Func<ClientLink, Task<(Func<Task> Cancel, string? BookingClaimKey)>> prepare,
        Func<ClientLink, Task<bool>> isCancelled, CancellationToken ct)
    {
        var link = await GetLinkAsync(user, ct) ?? throw StudioException.NotFound($"Booking {bookingId} was not found.");
        var key = $"cancel:{kind}:{bookingId}";
        var done = new StudioCancelDto(kind, bookingId, "cancelled");

        for (var round = 0; round < 3; round++)
        {
            var existing = await _claims.GetAsync(key, ct);
            if (existing is { Status: StudioClaim.DONE })
            {
                if (!string.Equals(existing.Owner, Norm(user), StringComparison.Ordinal))
                    throw StudioException.NotFound($"Booking {bookingId} was not found.");
                return done;
            }
            if (existing != null)
            {
                if (!string.Equals(existing.Owner, Norm(user), StringComparison.Ordinal))
                    throw StudioException.NotFound($"Booking {bookingId} was not found.");
                var settled = await WaitForClaimAsync(key, ct);
                if (settled is { Status: StudioClaim.DONE }) return done;
                if (settled == null) continue;
                if (await isCancelled(link))
                {
                    await _claims.CompleteAsync(key, null, null);
                    return done;
                }
                if (!PendingTooLong(settled))
                    throw StudioException.Conflict("This cancellation is already being processed; please retry in a moment.");
                await _claims.ReleaseAsync(key);
                continue;
            }

            // Only the caller's own booking may be cancelled (the lookup is by the caller's own studio client).
            var (cancel, bookingClaimKey) = await prepare(link);
            if (!await _claims.TryClaimAsync(key, Norm(user), null, null, ct)) continue;
            try
            {
                await cancel();
                await _claims.CompleteAsync(key, null, null);
                // the studio's booking is gone: the same class or time may be booked again later
                if (bookingClaimKey != null) await _claims.ReleaseAsync(bookingClaimKey);
                return done;
            }
            catch (MindbodyOutcomeUnknownException)
            {
                if (await isCancelled(link))
                {
                    await _claims.CompleteAsync(key, null, null);
                    if (bookingClaimKey != null) await _claims.ReleaseAsync(bookingClaimKey);
                    return done;
                }
                await _claims.ReleaseAsync(key);
                throw StudioException.Unavailable("The studio did not confirm the cancellation; please try again.");
            }
            catch (StudioException)
            {
                await _claims.ReleaseAsync(key);
                throw;
            }
        }
        throw StudioException.Conflict("This cancellation is already being processed; please retry in a moment.");
    }

    private async Task<VisitWithWaitlistInfo?> FindOwnVisitAsync(ClientLink link, long bookingId, CancellationToken ct, bool requireComplete)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = SiteClock.Today(zone);
        var (visits, complete) = await PageAsync<VisitWithWaitlistInfo>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = link.Id,
                RequestStartDate = SiteClock.DateParam(today.AddDays(-7)),
                RequestEndDate = SiteClock.DateParam(today.AddDays(MAX_RANGE_DAYS)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null && v.ClientId == link.Id);
        if (visit == null && requireComplete && !complete)
            throw StudioException.Unavailable("Your bookings could not be read in full; please try again.");
        return visit;
    }

    public Task<StudioCancelDto> CancelClassBookingAsync(string user, long bookingId, CancellationToken ct) =>
        RunAsync(t => CancelAsync("class", user, bookingId,
            async link =>
            {
                var visit = await FindOwnVisitAsync(link, bookingId, t, requireComplete: true);
                if (visit == null || visit.LateCancelled == true || IsCancelled(visit.AppointmentStatus))
                    throw StudioException.NotFound($"Booking {bookingId} was not found.");
                var classId = visit.ClassId!.Value;
                Func<Task> cancel = async () =>
                {
                    await _gw.WriteAsync((c, ro, tk) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClientId = link.Id,
                            ClassId = classId,
                            VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                        },
                    }, ro, tk), t);
                };
                return (cancel, $"class:{link.Id}:{classId}");
            },
            async link =>
            {
                var visit = await FindOwnVisitAsync(link, bookingId, t, requireComplete: false);
                return visit == null || visit.LateCancelled == true || IsCancelled(visit.AppointmentStatus);
            }, t), ct);

    private async Task<Appointment?> FindOwnAppointmentAsync(ClientLink link, long bookingId, CancellationToken ct, bool requireComplete)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = SiteClock.Today(zone);
        var (items, complete) = await PageAsync<Appointment>(async (offset, limit, t) =>
        {
            var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                RequestClientId = link.Id,
                RequestStartDate = SiteClock.DateParam(today.AddDays(-7)),
                RequestEndDate = SiteClock.DateParam(today.AddDays(MAX_RANGE_DAYS)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, tk), t);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        var found = items.FirstOrDefault(a => a.Id == bookingId && a.ClientId == link.Id);
        if (found == null && requireComplete && !complete)
            throw StudioException.Unavailable("Your bookings could not be read in full; please try again.");
        return found;
    }

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string user, long bookingId, CancellationToken ct) =>
        RunAsync(t => CancelAsync("appointment", user, bookingId,
            async link =>
            {
                var appointment = await FindOwnAppointmentAsync(link, bookingId, t, requireComplete: true);
                if (appointment == null || AppointmentCancelled(appointment))
                    throw StudioException.NotFound($"Booking {bookingId} was not found.");
                var zone = await _clock.GetZoneAsync(t);
                var start = SiteClock.ToOffset(appointment.StartDateTime!.Value.DateTime, zone);
                Func<Task> cancel = async () =>
                {
                    await _gw.WriteAsync((c, ro, tk) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = c.SiteId,
                        Authorization = c.Token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                    }, ro, tk), t);
                };
                return (cancel, ApptClaimKey(link.Id, appointment.SessionTypeId ?? 0, start));
            },
            async link =>
            {
                var appointment = await FindOwnAppointmentAsync(link, bookingId, t, requireComplete: false);
                return appointment == null || AppointmentCancelled(appointment);
            }, t), ct);

    private static string ApptClaimKey(string clientId, int sessionTypeId, DateTimeOffset start) =>
        $"appt:{clientId}:{sessionTypeId}:{start.UtcDateTime.ToString("yyyyMMddTHHmmZ", CultureInfo.InvariantCulture)}";

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioListResponse<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct) =>
        RunAsync(async t =>
        {
            var (staff, complete) = await PageAsync<Staff>(async (offset, limit, tk0) =>
            {
                var r = await _gw.ReadAsync((c, ro, tk) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, ro, tk), tk0);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            }, t);

            var trainers = staff
                .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
                .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
                .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Email, s.HomePhone,
                    s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
                    s.ClassTeacher, s.AppointmentInstructor, s.Bio, s.ImageUrl))
                .ToList();
            return new StudioListResponse<StudioTrainerDto>(trainers, complete);
        }, ct);
}
