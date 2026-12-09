using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Data.Studio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features. Every public method is bounded by one overall budget.</summary>
public class StudioService
{
    /// <summary>One end-to-end budget per request; a mobile resend then finds either the finished result or a released claim.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxRangeDays = 366;
    private const string OffsetFormat = "yyyy-MM-ddTHH:mm:sszzz";

    private readonly MindbodyGateway _gw;
    private readonly StudioStore _store;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, StudioStore store, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _store = store;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget

    private async Task<T> Bounded<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(503, "The request is still being processed; please try again.");
        }
    }

    // ---------------------------------------------------------------- time helpers

    private static string Fmt(DateTimeOffset v) => v.ToString(OffsetFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Mindbody sends class and availability times as the studio's wall clock; the SDK reads them into a
    /// DateTimeOffset whose offset is merely the host's. Keep the wall clock, apply the studio's own offset.
    /// </summary>
    private static DateTimeOffset AtSite(DateTimeOffset raw, TimeZoneInfo zone) => AtSite(raw.DateTime, zone);

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateOnly TodayAt(TimeZoneInfo zone, TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    private static DateOnly ParseDay(string value, string name, TimeZoneInfo zone)
    {
        var v = value.Trim();
        if (DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date (yyyy-MM-dd) or an ISO-8601 date-time.");
    }

    private async Task<(DateOnly From, DateOnly To, TimeZoneInfo Zone)> ResolveRange(string? from, string? to, int defaultSpanDays, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var today = TodayAt(zone, _gw.Time);
        DateOnly f, t;
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to)) { f = today; t = today.AddDays(defaultSpanDays); }
        else
        {
            f = string.IsNullOrWhiteSpace(from) ? today : ParseDay(from, "from", zone);
            t = string.IsNullOrWhiteSpace(to) ? f.AddDays(defaultSpanDays) : ParseDay(to, "to", zone);
        }
        if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");
        return (f, t, zone);
    }

    // ---------------------------------------------------------------- paging

    private static async Task<(List<T> Items, bool Complete)> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, total) = await fetch(PageSize, offset);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            if (count == 0) return (all, true);
            if (total is int tt ? offset + count >= tt : count < PageSize) return (all, true);
        }
        return (all, false);
    }

    // ---------------------------------------------------------------- identity

    private async Task<ApplicationUser> ResolveUser(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user could not be found.");
    }

    // ---------------------------------------------------------------- 1. classes

    private sealed record ClassRow(Class C, DateTimeOffset Start, DateTimeOffset End);

    private async Task<(List<Class> Items, bool Complete)> FetchClasses(
        DateOnly from, DateOnly to, TimeZoneInfo zone, string? mindbodyClientId, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        return await Walk<Class>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetClasses", token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = AtSite(from.ToDateTime(TimeOnly.MinValue), zone),
                RequestEndDateTime = AtSite(to.ToDateTime(TimeOnly.MinValue), zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = mindbodyClientId,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, not over, and with room online.</summary>
    private bool ShopperCanAttend(Class c, DateTimeOffset end, bool clientKnown)
    {
        if (c.Active != true || c.IsCanceled == true) return false;
        if (end <= _gw.Time.GetUtcNow()) return false;
        // IsAvailable is deliberately not used: it is per-client (and false for a staff booking that succeeds),
        // which would make the list and the booking disagree depending on whether the shopper is a client yet.
        return HasRoom(c);
    }

    private static bool HasRoom(Class c)
    {
        if (c.WebCapacity is > 0 && c.WebBooked is not null) return c.WebBooked < c.WebCapacity;
        if (c.MaxCapacity is > 0 && c.TotalBooked is not null) return c.TotalBooked < c.MaxCapacity;
        return true;
    }

    public Task<StudioClassListResponse> ListClassesAsync(string? userName, string? from, string? to, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var user = await ResolveUser(userName);
            var (f, t, zone) = await ResolveRange(from, to, 7, ct);
            var client = await _store.GetClientAsync(user.Id, ct);
            var (items, complete) = await FetchClasses(f, t, zone, client?.MindbodyClientId, null, ct);

            var response = new StudioClassListResponse { Complete = complete };
            foreach (var c in items)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                var start = AtSite(c.StartDateTime.Value, zone);
                var end = AtSite(c.EndDateTime.Value, zone);
                // The Mindbody date filter compares dates only: hold the line at the requested site days.
                var day = DateOnly.FromDateTime(start.DateTime);
                if (day < f || day > t) continue;
                if (!ShopperCanAttend(c, end, client is not null)) continue;
                response.Classes.Add(new StudioClassDto
                {
                    Id = c.Id.Value,
                    Name = c.ClassDescription?.Name,
                    StartTime = Fmt(start),
                    EndTime = Fmt(end),
                    LocationId = c.Location?.Id,
                    Instructor = c.Staff?.Name ?? c.Staff?.DisplayName,
                    SpotsLeft = c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null,
                });
            }
            response.Classes = response.Classes.OrderBy(x => DateTimeOffset.Parse(x.StartTime, CultureInfo.InvariantCulture)).ToList();
            return response;
        });

    // ---------------------------------------------------------------- 2. session times

    private async Task<SessionType> RequireSessionType(int sessionTypeId, CancellationToken ct)
    {
        var (types, _) = await Walk<SessionType>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetSessionTypes", token => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var st = types.FirstOrDefault(x => x.Id == sessionTypeId);
        if (st is null || st.Type is null || !st.Type.Is("Appointment"))
            throw StudioException.NotFound($"Session type {sessionTypeId} is not a session type that can be booked online.");
        return st;
    }

    private async Task<List<TimeOnly>> ActiveTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync("GetActiveSessionTimes", token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: ct), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var times = new List<TimeOnly>();
        foreach (var s in strings ?? Array.Empty<string>())
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod)) times.Add(tod);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
        }
        return times.Distinct().OrderBy(x => x).ToList();
    }

    public Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (sessionTypeId is null or <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                throw StudioException.BadRequest("'from' and 'to' are required.");
            var (f, t, zone) = await ResolveRange(from, to, 0, ct);
            var st = await RequireSessionType(sessionTypeId.Value, ct);
            var times = await ActiveTimes(sessionTypeId.Value, ct);
            var minutes = st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value : 60;

            var response = new StudioSlotListResponse { SessionTypeId = sessionTypeId.Value };
            for (var d = f; d <= t; d = d.AddDays(1))
            {
                foreach (var tod in times)
                {
                    var wall = d.ToDateTime(tod);
                    if (zone.IsInvalidTime(wall)) continue; // a time that does not exist on a daylight-saving day
                    var start = AtSite(wall, zone);
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
                    response.Slots.Add(new StudioSlotDto { StartTime = Fmt(start), EndTime = Fmt(end) });
                }
            }
            return response;
        });

    // ---------------------------------------------------------------- claims

    /// <summary>
    /// claim → work → record. A second identical request waits (inside the budget) for the first one's result and
    /// returns it as its own success; a released claim makes it the new winner.
    /// </summary>
    private async Task<T> RunClaimed<T>(string key, Func<Task<T?>> existing, Func<bool, Task<T>> work, CancellationToken ct) where T : class
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var done = await existing();
            if (done is not null) return done;

            var outcome = await _store.TryClaimAsync(key, ct);
            if (outcome != StudioStore.ClaimOutcome.Lost)
            {
                _logger.LogInformation("Studio claim won: {Claim}", key);
                try
                {
                    var result = await work(outcome == StudioStore.ClaimOutcome.WonRecovered);
                    await _store.SetClaimStateAsync(key, "Done");
                    return result;
                }
                catch (StudioException ex) when (ex.OutcomeUnknown)
                {
                    await _store.SetClaimStateAsync(key, "Unknown");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    await _store.SetClaimStateAsync(key, "Unknown");
                    throw;
                }
                catch
                {
                    await _store.ReleaseClaimAsync(key);
                    throw;
                }
            }
            await Task.Delay(200, ct);
        }
    }

    // ---------------------------------------------------------------- 3a. studio client

    private static readonly string[] ProfileFields =
        { "homeLocationId", "firstName", "lastName", "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "howHeard" };

    private static List<string> MissingProfile(NewClientProfile p)
    {
        var missing = new List<string>();
        if (p.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(p.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.HowHeard)) missing.Add("howHeard");
        return missing;
    }

    /// <summary>A short, alphanumeric, deterministic Mindbody client id derived from the eShop user.</summary>
    private static string NewClientId(string userId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userId));
        // 'eshop' + 12 hex chars: alphanumeric, outside the numeric id range Mindbody generates itself.
        return "eshop" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private async Task<StudioClient> EnsureClient(ApplicationUser user, NewClientProfile? profile, CancellationToken ct)
    {
        var existing = await _store.GetClientAsync(user.Id, ct);
        if (existing is not null) return existing; // the profile of later bookings is ignored

        var missing = profile is null ? ProfileFields.ToList() : MissingProfile(profile);
        if (missing.Count > 0)
            throw StudioException.Unprocessable("This is your first studio booking; please also provide: " + string.Join(", ", missing) + ".");

        return await RunClaimed($"client:{user.Id}",
            async () => await _store.GetClientAsync(user.Id, ct),
            async recovered =>
            {
                var created = await CreateClient(user, profile!, recovered, ct);
                await _store.SaveClientAsync(created);
                return created;
            }, ct);
    }

    private async Task<StudioClient> CreateClient(ApplicationUser user, NewClientProfile p, bool recovered, CancellationToken ct)
    {
        var newId = NewClientId(user.Id);
        var locationId = p.HomeLocationId!.Value;

        async Task<StudioClient?> Find()
        {
            var found = await _gw.CallAsync("GetClients", token => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientIDs = new[] { newId },
            }, cancellationToken: ct), ct);
            var c = found.Clients?.FirstOrDefault(x => string.Equals(x.Id, newId, StringComparison.OrdinalIgnoreCase));
            if (c?.Id is null && !string.IsNullOrWhiteSpace(user.Email))
            {
                // Mindbody also refuses a duplicate person (same name / e-mail): the existing record is the client.
                var bySearch = await _gw.CallAsync("GetClients", token => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestSearchText = user.Email,
                }, cancellationToken: ct), ct);
                c = bySearch.Clients?.FirstOrDefault(x => string.Equals(x.Email, user.Email, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.FirstName, p.FirstName!.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.LastName, p.LastName!.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            return c?.Id is null ? null : new StudioClient { UserId = user.Id, MindbodyClientId = c.Id, HomeLocationId = locationId };
        }

        if (recovered && await Find() is { } already) return already;

        // The location, the referral type and the site's required fields are all validated before the write.
        var locations = await Walk<Location>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetLocations", token => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (locations.Items.All(l => l.Id != locationId))
            throw StudioException.Unprocessable($"Location {locationId} is not one of the studio's locations.");

        var referral = await _gw.CallAsync("GetClientReferralTypes", token => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var howHeard = referral.ReferralTypes?.FirstOrDefault(x => string.Equals(x, p.HowHeard!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (howHeard is null)
            throw StudioException.Unprocessable("'howHeard' must be one of: " + string.Join(", ", referral.ReferralTypes ?? Array.Empty<string>()) + ".");

        var required = await _gw.CallAsync("GetRequiredClientFields", token => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var unsupported = (required.RequiredClientFields ?? Array.Empty<string>())
            .Where(f => !new[] { "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation" }
                .Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio requires details this app does not collect: " + string.Join(", ", unsupported) + ".");

        try
        {
            var added = await _gw.CallAsync("AddClient", token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = p.FirstName!.Trim(),
                    LastName = p.LastName!.Trim(),
                    Email = user.Email,
                    AddressLine1 = p.AddressLine1!.Trim(),
                    City = p.City!.Trim(),
                    State = p.State!.Trim(),
                    PostalCode = p.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(DateTime.SpecifyKind(p.BirthDate!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
                    MobilePhone = p.MobilePhone!.Trim(),
                    ReferredBy = howHeard,
                    HomeLocation = new Location { Id = locationId },
                    NewId = newId,
                },
            }, cancellationToken: ct), ct);
            var id = added.Client?.Id;
            if (string.IsNullOrEmpty(id)) throw new StudioException(502, "The studio system did not return the new client.", true);
            return new StudioClient { UserId = user.Id, MindbodyClientId = id, HomeLocationId = locationId };
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            // Unknown outcome, or the studio already holds this client (earlier attempt, other instance): re-read it.
            var found = await Find();
            if (found is not null) return found;
            throw;
        }
    }

    // ---------------------------------------------------------------- 3b. class booking

    private async Task<StudioBookingResponse> ToResponse(StudioBooking b, TimeZoneInfo zone) => await Task.FromResult(new StudioBookingResponse
    {
        BookingId = b.Id,
        Kind = b.Kind,
        StartTime = Fmt(TimeZoneInfo.ConvertTime(b.StartUtc, zone)),
        EndTime = Fmt(TimeZoneInfo.ConvertTime(b.EndUtc, zone)),
    });

    private async Task<Class> RequireClass(int classId, bool forShopper, StudioClient? client, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TodayAt(zone, _gw.Time);
        var (items, _) = await FetchClasses(today, today.AddDays(MaxRangeDays), zone, client?.MindbodyClientId, new[] { classId }, ct);
        var c = items.FirstOrDefault(x => x.Id == classId);
        if (c is null || c.StartDateTime is null || c.EndDateTime is null)
            throw StudioException.NotFound($"Class {classId} was not found in the timetable.");
        var end = AtSite(c.EndDateTime.Value, zone);
        if (forShopper)
        {
            if (!ShopperCanAttend(c, end, client is not null))
                throw StudioException.NotFound($"Class {classId} is not available for booking.");
        }
        else
        {
            if (c.IsCanceled == true) throw StudioException.Unprocessable("The class is cancelled.");
            if (end <= _gw.Time.GetUtcNow()) throw StudioException.Unprocessable("The class is already over.");
            if (c.MaxCapacity is > 0 && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity)
                throw StudioException.Unprocessable("The class is full.");
        }
        return c;
    }

    public Task<StudioBookingResponse> BookClassAsync(string? userName, BookClassRequest request, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (request.ClassId is null or <= 0) throw StudioException.BadRequest("'classId' is required.");
            var user = await ResolveUser(userName);
            return await BookClassCore(user, request.ClassId.Value, request, forShopper: true, ct);
        });

    public Task<StudioBookingResponse> AdminBookClassAsync(AdminBookClassRequest request, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (request.ClassId is null or <= 0) throw StudioException.BadRequest("'classId' is required.");
            if (string.IsNullOrWhiteSpace(request.ShopperUserName)) throw StudioException.BadRequest("'shopperUserName' is required.");
            var shopper = await _users.FindByNameAsync(request.ShopperUserName)
                          ?? throw StudioException.NotFound("The shopper was not found.");
            if (await _store.GetClientAsync(shopper.Id, ct) is null)
                throw StudioException.Unprocessable("The shopper has not completed a first studio booking, so is not yet a studio client.");
            return await BookClassCore(shopper, request.ClassId.Value, null, forShopper: false, ct);
        });

    private async Task<StudioBookingResponse> BookClassCore(ApplicationUser user, int classId, NewClientProfile? profile, bool forShopper, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var claimKey = $"class:{user.Id}:{classId}";

        // A repeat of an already finished booking is answered from our own record, before anything else.
        if (await _store.GetBookedByClaimAsync(claimKey, ct) is { } prior) return await ToResponse(prior, zone);

        var client = forShopper ? await EnsureClient(user, profile, ct) : (await _store.GetClientAsync(user.Id, ct))!;
        var cls = await RequireClass(classId, forShopper, client, zone, ct);
        var start = AtSite(cls.StartDateTime!.Value, zone);
        var end = AtSite(cls.EndDateTime!.Value, zone);

        var booking = await RunClaimed(claimKey,
            () => _store.GetBookedByClaimAsync(claimKey, ct),
            async recovered =>
            {
                long? visitId = null;
                if (recovered) visitId = (await FindVisit(client.MindbodyClientId, classId, start, zone, ct))?.Id;
                if (visitId is null)
                {
                    try
                    {
                        var added = await _gw.CallAsync("AddClientToClass", token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                        {
                            SiteId = _gw.SiteId,
                            Authorization = token,
                            Body = new AddClientToClassRequest
                            {
                                ClientId = client.MindbodyClientId,
                                ClassId = classId,
                                Waitlist = false,
                                SendEmail = false,
                            },
                        }, cancellationToken: ct), ct);
                        if (added.Visit?.WaitlistEntryId is not null)
                            throw StudioException.Unprocessable("The class is full.");
                        visitId = added.Visit?.Id;
                    }
                    catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
                    {
                        // Unknown outcome, or Mindbody already holds this booking: the visit decides.
                        var visit = await FindVisit(client.MindbodyClientId, classId, start, zone, ct);
                        if (visit is null) throw;
                        visitId = visit.Id;
                    }
                }
                var saved = new StudioBooking
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    Kind = "Class",
                    MindbodyClientId = client.MindbodyClientId,
                    MindbodyClassId = classId,
                    MindbodyVisitId = visitId,
                    ClaimKey = claimKey,
                    StartUtc = start.ToUniversalTime(),
                    EndUtc = end.ToUniversalTime(),
                };
                await _store.SaveBookingAsync(saved);
                return saved;
            }, ct);
        return await ToResponse(booking, zone);
    }

    private async Task<Visit?> FindVisit(string clientId, int classId, DateTimeOffset classStart, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = AtSite(classStart.DateTime.Date, zone);
        var (visits, _) = await Walk<Visit>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetClientVisits", token => _gw.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true &&
                                          (v.AppointmentStatus is null || !(v.AppointmentStatus.Is("Cancelled") || v.AppointmentStatus.Is("LateCancelled"))));
    }

    // ---------------------------------------------------------------- 3c. appointment booking

    public Task<StudioBookingResponse> BookAppointmentAsync(string? userName, BookAppointmentRequest request, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (request.SessionTypeId is null or <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (request.StartTime is null) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with UTC offset).");
            var user = await ResolveUser(userName);
            var zone = await _gw.GetZoneAsync(ct);
            var client = await EnsureClient(user, request, ct);

            var st = await RequireSessionType(request.SessionTypeId.Value, ct);
            var minutes = st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value : 60;
            var start = TimeZoneInfo.ConvertTime(request.StartTime.Value, zone);
            var end = start.AddMinutes(minutes);
            if (start <= _gw.Time.GetUtcNow()) throw StudioException.Unprocessable("The start time is in the past.");

            var times = await ActiveTimes(st.Id!.Value, ct);
            if (!times.Contains(TimeOnly.FromDateTime(start.DateTime)))
                throw StudioException.Unprocessable("That is not a time at which this session can start.");

            var locationId = request.LocationId ?? client.HomeLocationId;
            var staffId = await FindBookableStaff(st.Id!.Value, locationId, request.StaffId, start, zone, ct);

            var claimKey = $"appt:{user.Id}:{st.Id}:{start.UtcDateTime:yyyyMMddTHHmmssZ}";
            var booking = await RunClaimed(claimKey,
                () => _store.GetBookedByClaimAsync(claimKey, ct),
                async recovered =>
                {
                    long? appointmentId = null;
                    if (recovered) appointmentId = (await FindAppointment(client.MindbodyClientId, claimKey, start, ct))?.Id;
                    if (appointmentId is null)
                    {
                        try
                        {
                            var added = await _gw.CallAsync("AddAppointment", token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                            {
                                SiteId = _gw.SiteId,
                                Authorization = token,
                                Body = new AddAppointmentRequest
                                {
                                    ClientId = client.MindbodyClientId,
                                    LocationId = locationId,
                                    SessionTypeId = st.Id,
                                    StaffId = staffId,
                                    StartDateTime = start,
                                    EndDateTime = end,
                                    ApplyPayment = false,
                                    SendEmail = false,
                                    PartnerExternalId = claimKey,
                                },
                            }, cancellationToken: ct), ct);
                            appointmentId = added.Appointment?.Id;
                            if (appointmentId is null) throw new StudioException(502, "The studio system did not confirm the appointment.", true);
                        }
                        catch (StudioException ex) when (ex.OutcomeUnknown)
                        {
                            var found = await FindAppointment(client.MindbodyClientId, claimKey, start, ct);
                            if (found is null) throw;
                            appointmentId = found.Id;
                        }
                    }
                    var saved = new StudioBooking
                    {
                        Id = Guid.NewGuid(),
                        UserId = user.Id,
                        Kind = "Appointment",
                        MindbodyClientId = client.MindbodyClientId,
                        MindbodyAppointmentId = appointmentId,
                        ClaimKey = claimKey,
                        StartUtc = start.ToUniversalTime(),
                        EndUtc = end.ToUniversalTime(),
                    };
                    await _store.SaveBookingAsync(saved);
                    return saved;
                }, ct);
            return await ToResponse(booking, zone);
        });

    private async Task<long> FindBookableStaff(int sessionTypeId, int locationId, long? staffId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = start.DateTime.Date;
        var (items, _) = await Walk<Availability>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetBookableItems", token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestStartDate = AtSite(day, zone),
                RequestEndDate = AtSite(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        foreach (var a in items)
        {
            if (a.Staff?.Id is not long sid || a.StartDateTime is null) continue;
            var from = AtSite(a.StartDateTime.Value, zone);
            var lastStart = a.BookableEndDateTime is { } be ? AtSite(be, zone) : (a.EndDateTime is { } e ? AtSite(e, zone) : from);
            if (staffId is not null && staffId != sid) continue;
            if (start >= from && start <= lastStart) return sid;
        }
        throw StudioException.Unprocessable("No trainer is available to start a session at that time.");
    }

    private async Task<Appointment?> FindAppointment(string clientId, string claimKey, DateTimeOffset start, CancellationToken ct)
    {
        var zone = await _gw.GetZoneAsync(ct);
        var day = AtSite(start.DateTime.Date, zone);
        var (items, _) = await Walk<Appointment>(async (limit, offset) =>
        {
            var r = await _gw.CallAsync("GetStaffAppointments", token => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        return items.FirstOrDefault(a => a.PartnerExternalId == claimKey &&
                                         !(a.Status is not null && (a.Status.Is("Cancelled") || a.Status.Is("LateCancelled"))));
    }

    // ---------------------------------------------------------------- 4. cancel

    public Task CancelClassBookingAsync(string? userName, Guid bookingId, CancellationToken aborted) =>
        Cancel(userName, bookingId, "Class", aborted);

    public Task CancelAppointmentBookingAsync(string? userName, Guid bookingId, CancellationToken aborted) =>
        Cancel(userName, bookingId, "Appointment", aborted);

    private Task<bool> Cancel(string? userName, Guid bookingId, string kind, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var user = await ResolveUser(userName);
            var booking = await _store.GetBookingAsync(bookingId, ct);
            if (booking is null || booking.UserId != user.Id || booking.Kind != kind)
                throw StudioException.NotFound("Booking not found.");
            if (booking.Status == "Cancelled") return true; // a repeated DELETE is the same success

            var zone = await _gw.GetZoneAsync(ct);
            var key = $"cancel:{bookingId}";
            await RunClaimed(key,
                async () => (await _store.GetBookingAsync(bookingId, ct))?.Status == "Cancelled" ? new object() : null,
                async recovered =>
                {
                    if (kind == "Class") await CancelClassVisit(booking, zone, recovered, ct);
                    else await CancelAppointment(booking, zone, recovered, ct);
                    await _store.MarkCancelledAsync(bookingId);
                    // The shopper may book the same thing again.
                    await _store.ReleaseClaimAsync(booking.ClaimKey);
                    return new object();
                }, ct);
            return true;
        });

    private async Task CancelClassVisit(StudioBooking b, TimeZoneInfo zone, bool recovered, CancellationToken ct)
    {
        var start = TimeZoneInfo.ConvertTime(b.StartUtc, zone);
        if (recovered && await FindVisit(b.MindbodyClientId, b.MindbodyClassId!.Value, start, zone, ct) is null) return;
        try
        {
            await _gw.CallAsync("RemoveClientFromClass", token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = b.MindbodyClientId,
                    ClassId = b.MindbodyClassId!.Value,
                    VisitId = b.MindbodyVisitId is long v && v <= int.MaxValue ? (int)v : null,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            // Settled when the visit is gone; otherwise the failure stands.
            if (await FindVisit(b.MindbodyClientId, b.MindbodyClassId!.Value, start, zone, ct) is not null) throw;
        }
    }

    private async Task CancelAppointment(StudioBooking b, TimeZoneInfo zone, bool recovered, CancellationToken ct)
    {
        var start = TimeZoneInfo.ConvertTime(b.StartUtc, zone);
        if (recovered && await FindAppointment(b.MindbodyClientId, b.ClaimKey, start, ct) is null) return;
        try
        {
            await _gw.CallAsync("UpdateAppointment", token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new UpdateAppointmentRequest
                {
                    AppointmentId = b.MindbodyAppointmentId!.Value,
                    Execute = "cancel",
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            if (await FindAppointment(b.MindbodyClientId, b.ClaimKey, start, ct) is not null) throw;
        }
    }

    // ---------------------------------------------------------------- 5. trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var (staff, complete) = await Walk<Staff>(async (limit, offset) =>
            {
                var r = await _gw.CallAsync("GetStaff", token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestIncludeInactive = false,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.StaffMembers, r.PaginationResponse?.TotalResults);
            });

            // Without the permission to view contact data Mindbody silently returns the thin record.
            if (staff.Count > 0 && staff.All(s => s.Email is null && s.MobilePhone is null && s.HomePhone is null && s.WorkPhone is null))
            {
                _logger.LogError("Mindbody returned trainers without contact details; the configured staff user lacks the permission to view them");
                throw new StudioException(502, "The studio system did not return trainer contact details.");
            }

            return new StudioTrainerListResponse
            {
                Complete = complete,
                Trainers = staff.Select(s => new StudioTrainerDto
                {
                    Id = s.Id,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    DisplayName = s.DisplayName ?? s.Name,
                    Email = s.Email,
                    MobilePhone = s.MobilePhone,
                    HomePhone = s.HomePhone,
                    WorkPhone = s.WorkPhone,
                    Address = s.Address,
                    City = s.City,
                    State = s.State,
                    PostalCode = s.PostalCode,
                    Country = s.Country,
                    Bio = s.Bio,
                    ImageUrl = s.ImageUrl,
                    AppointmentInstructor = s.AppointmentInstructor,
                    ClassTeacher = s.ClassTeacher,
                }).ToList(),
            };
        });
}
