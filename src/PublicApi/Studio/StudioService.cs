using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings on top of Mindbody. Every Mindbody call goes through <see cref="Call{T}"/>, which owns the
/// staff token, the error translation and the unknown-outcome signal for writes.
/// </summary>
public sealed class StudioService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PendingStale = TimeSpan.FromMinutes(2);
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxRangeDays = 366;

    private readonly MindbodyPublicApiClient _mb;
    private readonly StaffTokenProvider _tokens;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient mb, StaffTokenProvider tokens, SiteClock clock, CatalogContext db,
        UserManager<ApplicationUser> users, IOptionsMonitor<MindbodySettings> settings, ILogger<StudioService> logger)
    {
        _mb = mb;
        _tokens = tokens;
        _clock = clock;
        _db = db;
        _users = users;
        _settings = settings;
        _logger = logger;
    }

    private string SiteId => _settings.CurrentValue.SiteId!;

    // ---------------------------------------------------------------- budget, calls, errors

    private static CancellationTokenSource WithBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>Runs one Mindbody call with the staff token. Re-issues the token once when Mindbody rejects it.</summary>
    private async Task<T> Call<T>(Func<string, Task<T>> operation, CancellationToken ct, bool write = false)
    {
        var token = await _tokens.GetAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(token);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && (int)ex.StatusCode == 401)
            {
                _logger.LogWarning("Mindbody rejected the staff token; re-issuing");
                token = await _tokens.GetAsync(ct, token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Mindbody returned a body that could not be read (status {Status})", (int)ex.StatusCode);
                var success = (int)ex.StatusCode is >= 200 and < 300;
                if (write && success)
                    throw new StudioOutcomeUnknownException("The studio system answered in a way we could not read; please retry shortly.", ex);
                throw new StudioException(502, "The studio system returned a response that could not be processed.", ex);
            }
            catch (SdkConnectionException ex) // includes SdkTimeoutException
            {
                _logger.LogWarning(ex, "Mindbody connection failure");
                if (write)
                    throw new StudioOutcomeUnknownException("The studio system did not answer in time; please retry shortly.", ex);
                throw new StudioException(503, "The studio system did not answer in time; please retry shortly.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are not usable");
                throw new StudioException(503, "The studio system is not available right now.", ex);
            }
        }
    }

    private StudioException Translate(ApiException<RawError> ex)
    {
        var (code, message) = ReadError(ex.Error);
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}", status, code);
        var reason = string.IsNullOrWhiteSpace(message) ? (code ?? "The studio system refused the request.") : message;

        var mapped = status switch
        {
            400 or 404 or 409 or 422 => status,
            403 => 422,                  // the studio refuses this action for this shopper
            401 => 502,                  // our own credentials: not the caller's fault
            429 => 503,
            >= 500 => 503,
            _ => 400,
        };
        if (mapped is 502 or 503)
            reason = "The studio system is not available right now.";
        return new StudioException(mapped, reason, ex);
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                return (e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                    e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Walks pages with a hard cap; the second value says the result was cut short.</summary>
    private static async Task<(List<T> Items, bool Partial)> AllPages<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, total) = await fetch(PageSize, offset);
            if (items == null || items.Count == 0) return (all, false);
            all.AddRange(items);
            if (total is { } t ? offset + PageSize >= t : items.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    // ---------------------------------------------------------------- time

    private static DateTime Wall(DateTimeOffset raw) => DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);

    /// <summary>Mindbody times are the studio's local wall-clock time; attach the site's real offset.</summary>
    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone.GetUtcOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified)));

    private static DateTime SiteNow(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    /// <summary>A date as a value Mindbody reads as that same date whichever way it interprets the offset.</summary>
    private static DateTimeOffset DayParam(DateOnly day, TimeZoneInfo zone) => AtSite(day.ToDateTime(new TimeOnly(12, 0)), zone);

    // ---------------------------------------------------------------- identity

    public async Task<ApplicationUser> GetCallerAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new StudioException(401, "The signed-in user could not be identified.");
    }

    public async Task<ApplicationUser> FindShopperAsync(string shopper)
    {
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        return user ?? throw new StudioException(404, "No such shopper.");
    }

    // ---------------------------------------------------------------- F1 classes

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(SiteNow(zone));

        var first = from ?? today;
        var last = to ?? (from.HasValue ? first.AddDays(7) : today.AddDays(7));
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");

        var (classes, partial) = await AllPages<Class>(async (limit, offset) =>
        {
            var r = await Call(t => _mb.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestStartDateTime = DayParam(first, zone),
                RequestEndDateTime = DayParam(last, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

        var now = SiteNow(zone);
        var result = new List<StudioClassDto>();
        var seen = new HashSet<int>();
        foreach (var c in classes)
        {
            if (c.Id is not { } id || c.StartDateTime is not { } s || c.EndDateTime is not { } e) continue;
            if (c.Active == false || c.IsCanceled == true) continue;          // not offered to shoppers
            var start = Wall(s);
            var end = Wall(e);
            if (end <= now) continue;                                        // already over
            var day = DateOnly.FromDateTime(start);
            if (day < first || day > last) continue;
            if (!seen.Add(id)) continue;
            var full = c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max;
            result.Add(new StudioClassDto(id, c.ClassDescription?.Name, AtSite(start, zone), AtSite(end, zone),
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, c.MaxCapacity, c.TotalBooked, full));
        }
        return new StudioClassListDto(first, last, partial, result.OrderBy(x => x.StartTime).ToList());
    }

    // ---------------------------------------------------------------- F2 session times

    public async Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestCt)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(SiteNow(zone));

        var first = from ?? today;
        var last = to ?? (from.HasValue ? first.AddDays(7) : today.AddDays(7));
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");

        var type = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var grid = await GetSessionGridAsync(type.Id!.Value, ct);
        var slots = new List<StudioSlotDto>();
        if (grid.Count > 0)
        {
            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength
                ?? throw new StudioException(422, "The studio has not set a length for this session type.");
            var now = SiteNow(zone);
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                foreach (var time in grid)
                {
                    var start = day.ToDateTime(time);
                    if (start <= now) continue;
                    slots.Add(new StudioSlotDto(AtSite(start, zone), AtSite(start.AddMinutes(minutes), zone)));
                }
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, first, last, slots);
    }

    private async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, _) = await AllPages<SessionType>(async (limit, offset) =>
        {
            var r = await Call(t => _mb.SiteApi.GetSessionTypes(new Req.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var type = types.FirstOrDefault(x => x.Id == sessionTypeId);
        if (type == null || type.Type != Type1.Appointment)
            throw new StudioException(404, "That is not a one-to-one session type the studio offers.");
        return type;
    }

    private async Task<List<TimeOnly>> GetSessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Call(t => _mb.AppointmentApi.GetActiveSessionTimes(new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: ct), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? [];
        var grid = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw new StudioException(502, "The studio returned session times in a format we could not read.");
            grid.Add(time);
        }
        return grid.Distinct().OrderBy(x => x).ToList();
    }

    // ---------------------------------------------------------------- client (eShop identity -> Mindbody client)

    private static readonly string[] NameSeparators = [".", "_", "-", "+"];

    private static (string First, string Last) DeriveName(ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Shopper");
        return parts.Length == 1 ? (Cap(parts[0]), Cap(parts[0])) : (Cap(parts[0]), Cap(string.Join(" ", parts.Skip(1))));
    }

    private static List<string> MissingFields(FirstBookingDetails? d)
    {
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.HeardAbout)) missing.Add("heardAbout");
        return missing;
    }

    private async Task<bool> WaitUntil(Func<Task<bool>> done, CancellationToken ct)
    {
        var until = DateTime.UtcNow + PendingWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(400, ct);
            if (await done()) return true;
        }
        return false;
    }

    /// <summary>
    /// Returns the shopper's studio client, creating it on the first booking. Claim -> Mindbody AddClient -> record.
    /// </summary>
    private async Task<StudioClient> EnsureClientAsync(ApplicationUser user, FirstBookingDetails? details, CancellationToken ct)
    {
        for (var spin = 0; spin < 4; spin++)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user.Id, ct);
            if (row is { State: StudioState.Active }) return row;

            if (row is { State: StudioState.Pending } && DateTime.UtcNow - row.CreatedUtc < PendingStale)
            {
                var ready = await WaitUntil(async () =>
                    (await _db.StudioClients.AsNoTracking().Where(x => x.UserId == user.Id).Select(x => x.State).FirstOrDefaultAsync(ct))
                    != StudioState.Pending, ct);
                if (!ready) throw new StudioException(503, "Your studio account is still being set up; please retry shortly.");
                continue;
            }

            // Needs creating (no row), or a row left Unknown/stale: settle first, then create.
            var d = details;
            if (row != null)
            {
                var found = await FindClientAsync(row.Email, row.FirstName, row.LastName, ct);
                if (found != null)
                {
                    var tracked = await _db.StudioClients.FirstAsync(x => x.UserId == user.Id, ct);
                    tracked.State = StudioState.Active;
                    tracked.MindbodyClientId = found;
                    await _db.SaveChangesAsync(ct);
                    return tracked;
                }
            }

            var missing = MissingFields(d);
            if (missing.Count > 0)
                throw new StudioException(400,
                    "Your first booking needs your studio details. Missing: " + string.Join(", ", missing) + ".");
            await ValidateDetailsAsync(d!, ct);

            var email = user.Email ?? user.UserName!;
            var (derivedFirst, derivedLast) = DeriveName(user);
            var first = string.IsNullOrWhiteSpace(d!.FirstName) ? derivedFirst : d.FirstName.Trim();
            var last = string.IsNullOrWhiteSpace(d.LastName) ? derivedLast : d.LastName.Trim();

            StudioClient claim;
            if (row == null)
            {
                claim = new StudioClient
                {
                    UserId = user.Id, State = StudioState.Pending, HomeLocationId = d.HomeLocationId!.Value,
                    Email = email, FirstName = first, LastName = last, CreatedUtc = DateTime.UtcNow,
                };
                _db.StudioClients.Add(claim); // the primary key refuses a second claim
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear(); // a sibling request won the claim; wait for / replay its result
                    continue;
                }
            }
            else
            {
                claim = await _db.StudioClients.FirstAsync(x => x.UserId == user.Id, ct);
                claim.State = StudioState.Pending;
                claim.CreatedUtc = DateTime.UtcNow;
                claim.HomeLocationId = d.HomeLocationId!.Value;
                await _db.SaveChangesAsync(ct);
            }

            return await CreateClientAsync(claim, d, ct);
        }
        throw new StudioException(503, "Your studio account is being set up; please retry shortly.");
    }

    private async Task ValidateDetailsAsync(FirstBookingDetails d, CancellationToken ct)
    {
        if (d.DateOfBirth!.Value >= DateOnly.FromDateTime(DateTime.UtcNow.Date))
            throw new StudioException(400, "'dateOfBirth' must be in the past.");

        var (locations, _) = await AllPages<Location>(async (limit, offset) =>
        {
            var r = await Call(t => _mb.SiteApi.GetLocations(new Req.SiteApi.GetLocationsOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(400, "'homeLocationId' is not one of the studio's locations.");

        var referral = await Call(t => _mb.ClientApi.GetClientReferralTypes(new Req.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = SiteId, Authorization = t,
        }, cancellationToken: ct), ct);
        var match = referral.ReferralTypes?.FirstOrDefault(x => string.Equals(x, d.HeardAbout!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new StudioException(400, "'heardAbout' must be one of: " + string.Join(", ", referral.ReferralTypes ?? []) + ".");
        d.HeardAbout = match;
    }

    private async Task<StudioClient> CreateClientAsync(StudioClient claim, FirstBookingDetails d, CancellationToken ct)
    {
        AddClientResponse? response;
        try
        {
            response = await Call(t => _mb.ClientApi.AddClient(new Req.ClientApi.AddClientOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new AddClientRequest
                {
                    FirstName = claim.FirstName,
                    LastName = claim.LastName,
                    Email = claim.Email,
                    AddressLine1 = d.AddressLine1!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.HeardAbout,
                    HomeLocation = new Location { Id = claim.HomeLocationId },
                },
            }, NoRetry, ct), ct, write: true);
        }
        catch (StudioOutcomeUnknownException)
        {
            claim.State = StudioState.Unknown; // may exist at Mindbody: settled by the next request, or right now
            await _db.SaveChangesAsync(CancellationToken.None);
            var found = await TryFindClientAsync(claim, ct);
            if (found != null) return found;
            throw;
        }
        catch (StudioException)
        {
            _db.StudioClients.Remove(claim); // refused: release the claim so a corrected request can try again
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        var id = response.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            claim.State = StudioState.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            var found = await TryFindClientAsync(claim, ct);
            if (found != null) return found;
            throw new StudioOutcomeUnknownException("The studio system did not confirm your account; please retry shortly.");
        }
        claim.MindbodyClientId = id;
        claim.State = StudioState.Active;
        await _db.SaveChangesAsync(CancellationToken.None);
        return claim;
    }

    private async Task<StudioClient?> TryFindClientAsync(StudioClient claim, CancellationToken ct)
    {
        try
        {
            var found = await FindClientAsync(claim.Email, claim.FirstName, claim.LastName, ct);
            if (found == null) return null;
            claim.MindbodyClientId = found;
            claim.State = StudioState.Active;
            await _db.SaveChangesAsync(CancellationToken.None);
            return claim;
        }
        catch (StudioException) { return null; } // still unknown; stays recorded as Unknown
    }

    private async Task<string?> FindClientAsync(string email, string first, string last, CancellationToken ct)
    {
        var r = await Call(t => _mb.ClientApi.GetClientDuplicates(new Req.ClientApi.GetClientDuplicatesOperationRequest
        {
            SiteId = SiteId, Authorization = t, RequestEmail = email, RequestFirstName = first, RequestLastName = last,
        }, cancellationToken: ct), ct);
        return r.ClientDuplicates?.FirstOrDefault(x =>
            string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.Id))?.Id;
    }

    // ---------------------------------------------------------------- F3a / F6 class booking

    public Task<ClassBookingDto> BookClassAsync(ApplicationUser user, ClassBookingRequestBody body, CancellationToken ct) =>
        BookClassCoreAsync(user, body, body.ClassId, admin: false, ct);

    public Task<ClassBookingDto> BookClassForShopperAsync(ApplicationUser user, AdminClassBookingRequestBody body, CancellationToken ct) =>
        BookClassCoreAsync(user, body, body.ClassId, admin: true, ct);

    private async Task<ClassBookingDto> BookClassCoreAsync(ApplicationUser user, FirstBookingDetails details, int? classId,
        bool admin, CancellationToken requestCt)
    {
        if (classId is null) throw new StudioException(400, "'classId' is required.");
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);

        var cls = await GetClassAsync(classId.Value, admin, zone, ct);
        var client = await EnsureClientAsync(user, details, ct);

        // The class must be one this studio offers: shoppers only get shopper-visible classes; the front desk
        // may use any class in the timetable. Neither can book a cancelled or finished class.
        if (cls.IsCanceled == true) throw new StudioException(409, "That class has been cancelled.");
        if (!admin && cls.Active == false) throw new StudioException(404, "That class is not open for booking.");
        var start = Wall(cls.StartDateTime!.Value);
        var end = Wall(cls.EndDateTime!.Value);
        if (end <= SiteNow(zone)) throw new StudioException(409, "That class has already finished.");
        if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
            throw new StudioException(409, "That class is full.");
        var startOffset = AtSite(start, zone);
        var endOffset = AtSite(end, zone);

        for (var spin = 0; spin < 4; spin++)
        {
            var latest = await _db.StudioClassBookings.AsNoTracking()
                .Where(x => x.UserId == user.Id && x.ClassId == classId.Value)
                .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);

            if (latest != null)
            {
                var state = latest.State;
                if (state == StudioState.Pending && DateTime.UtcNow - latest.CreatedUtc >= PendingStale) state = StudioState.Unknown;

                if (state == StudioState.Booked)
                    return new ClassBookingDto(latest.VisitId!.Value, classId.Value, startOffset, endOffset, "Booked"); // replay
                if (state == StudioState.Pending)
                {
                    var gen = latest.Generation;
                    var ready = await WaitUntil(async () =>
                        (await _db.StudioClassBookings.AsNoTracking()
                            .Where(x => x.UserId == user.Id && x.ClassId == classId.Value && x.Generation == gen)
                            .Select(x => x.State).FirstOrDefaultAsync(ct)) != StudioState.Pending, ct);
                    if (!ready) throw new StudioException(503, "Your booking is still being processed; please retry shortly.");
                    continue;
                }
                if (state == StudioState.Unknown)
                {
                    var visit = await FindVisitAsync(client.MindbodyClientId!, classId.Value, start, ct);
                    var tracked = await _db.StudioClassBookings.FirstAsync(x => x.UserId == user.Id && x.ClassId == classId.Value && x.Generation == latest.Generation, ct);
                    if (visit?.Id != null)
                    {
                        tracked.State = StudioState.Booked;
                        tracked.VisitId = visit.Id;
                        await _db.SaveChangesAsync(ct);
                        return new ClassBookingDto(visit.Id.Value, classId.Value, startOffset, endOffset, "Booked");
                    }
                    tracked.State = StudioState.Cancelled; // it never landed: close that attempt and start a new one
                    await _db.SaveChangesAsync(ct);
                    continue;
                }
                // Cancelled: fall through and claim the next generation.
            }

            var row = new StudioClassBooking
            {
                UserId = user.Id,
                ClassId = classId.Value,
                Generation = (latest?.Generation ?? -1) + 1,
                State = StudioState.Pending,
                MindbodyClientId = client.MindbodyClientId!,
                StartUtc = startOffset.UtcDateTime,
                EndUtc = endOffset.UtcDateTime,
                CreatedUtc = DateTime.UtcNow,
            };
            _db.StudioClassBookings.Add(row); // the primary key refuses a second claim for this generation
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                continue;
            }

            return await PlaceInClassAsync(row, client.MindbodyClientId!, start, startOffset, endOffset, ct);
        }
        throw new StudioException(503, "Your booking is being processed; please retry shortly.");
    }

    private async Task<ClassBookingDto> PlaceInClassAsync(StudioClassBooking row, string clientId, DateTime start,
        DateTimeOffset startOffset, DateTimeOffset endOffset, CancellationToken ct)
    {
        AddClientToClassResponse response;
        try
        {
            response = await Call(t => _mb.ClassApi.AddClientToClass(new Req.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = row.ClassId },
            }, NoRetry, ct), ct, write: true);
        }
        catch (StudioOutcomeUnknownException)
        {
            row.State = StudioState.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            var settled = await TrySettleClassAsync(row, clientId, start, startOffset, endOffset, ct);
            if (settled != null) return settled;
            throw;
        }
        catch (StudioException)
        {
            _db.StudioClassBookings.Remove(row); // refused: release the claim
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        if (response.Visit?.WaitlistEntryId != null)
        {
            _db.StudioClassBookings.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new StudioException(409, "That class is full.");
        }
        if (response.Visit?.Id is not { } visitId)
        {
            row.State = StudioState.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            var settled = await TrySettleClassAsync(row, clientId, start, startOffset, endOffset, ct);
            if (settled != null) return settled;
            throw new StudioOutcomeUnknownException("The studio system did not confirm the booking; please retry shortly.");
        }
        row.State = StudioState.Booked;
        row.VisitId = visitId;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new ClassBookingDto(visitId, row.ClassId, startOffset, endOffset, "Booked");
    }

    private async Task<ClassBookingDto?> TrySettleClassAsync(StudioClassBooking row, string clientId, DateTime start,
        DateTimeOffset startOffset, DateTimeOffset endOffset, CancellationToken ct)
    {
        try
        {
            var visit = await FindVisitAsync(clientId, row.ClassId, start, ct);
            if (visit?.Id is not { } id) return null;
            row.State = StudioState.Booked;
            row.VisitId = id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return new ClassBookingDto(id, row.ClassId, startOffset, endOffset, "Booked");
        }
        catch (StudioException) { return null; }
    }

    private async Task<Class> GetClassAsync(int classId, bool admin, TimeZoneInfo zone, CancellationToken ct)
    {
        // Without a date window Mindbody only looks at today, so search the whole bookable horizon. Shoppers only
        // see classes inside the scheduling window; the front desk can use any class in the timetable.
        var today = DateOnly.FromDateTime(SiteNow(zone));
        var r = await Call(t => _mb.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClassIds = [classId],
            RequestSchedulingWindow = admin ? null : true,
            RequestStartDateTime = DayParam(today, zone),
            RequestEndDateTime = DayParam(today.AddDays(MaxRangeDays), zone),
        }, cancellationToken: ct), ct);
        var cls = r.Classes?.FirstOrDefault(x => x.Id == classId);
        if (cls?.StartDateTime == null || cls.EndDateTime == null)
            throw new StudioException(404, "That class is not in the studio's timetable.");
        return cls;
    }

    private async Task<Visit?> FindVisitAsync(string clientId, int classId, DateTime classStartWall, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = DateOnly.FromDateTime(classStartWall);
        var r = await Call(t => _mb.ClientApi.GetClientVisits(new Req.ClientApi.GetClientVisitsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientId = clientId,
            RequestStartDate = DayParam(day.AddDays(-1), zone),
            RequestEndDate = DayParam(day.AddDays(1), zone),
            RequestLimit = 200,
        }, cancellationToken: ct), ct);
        return r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.Action != Action1.Removed && v.LateCancelled != true);
    }

    // ---------------------------------------------------------------- F3b appointment booking

    public async Task<AppointmentBookingDto> BookAppointmentAsync(ApplicationUser user, AppointmentBookingRequestBody body, CancellationToken requestCt)
    {
        if (body.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (body.StartTime is null) throw new StudioException(400, "'startTime' is required (ISO-8601 with UTC offset).");
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);

        var type = await GetAppointmentSessionTypeAsync(body.SessionTypeId.Value, ct);
        var startWall = TimeZoneInfo.ConvertTime(body.StartTime.Value, zone).DateTime;
        startWall = new DateTime(startWall.Year, startWall.Month, startWall.Day, startWall.Hour, startWall.Minute, 0, DateTimeKind.Unspecified);
        if (startWall <= SiteNow(zone)) throw new StudioException(400, "That session time has already passed.");

        // The time must be one the session type offers, and a trainer must actually be free then.
        var grid = await GetSessionGridAsync(type.Id!.Value, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(startWall)))
            throw new StudioException(400, "That is not a time this session type offers. Use a time from the slots list.");

        var client = await EnsureClientAsync(user, body, ct);
        var locationId = body.LocationId ?? client.HomeLocationId;

        var (avail, _) = await AllPages<Availability>(async (limit, offset) =>
        {
            var day = DateOnly.FromDateTime(startWall);
            var r = await Call(t => _mb.AppointmentApi.GetBookableItems(new Req.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSessionTypeIds = [type.Id!.Value],
                RequestLocationIds = [locationId],
                RequestStartDate = DayParam(day, zone),
                RequestEndDate = DayParam(day, zone),
                RequestStaffIds = body.StaffId is { } sid ? [sid] : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        var free = avail.Where(a => a.Staff?.Id != null && a.StartDateTime != null && a.EndDateTime != null &&
                                    Wall(a.StartDateTime.Value) <= startWall &&
                                    startWall <= Wall(a.BookableEndDateTime ?? a.EndDateTime.Value))
            .OrderBy(a => a.Staff!.Id).ToList();
        if (free.Count == 0)
            throw new StudioException(409, body.StaffId is null
                ? "No trainer is free at that time."
                : "That trainer is not free at that time.");
        var candidates = free.Select(a => a.Staff!.Id!.Value).Distinct().ToList();
        var staffId = candidates[0];
        var startOffset = AtSite(startWall, zone);
        var startUtc = startOffset.UtcDateTime;

        for (var spin = 0; spin < 4; spin++)
        {
            var latest = await _db.StudioAppointmentBookings.AsNoTracking()
                .Where(x => x.UserId == user.Id && x.SessionTypeId == type.Id && x.StartUtc == startUtc && x.LocationId == locationId)
                .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);

            if (latest != null)
            {
                var state = latest.State;
                if (state == StudioState.Pending && DateTime.UtcNow - latest.CreatedUtc >= PendingStale) state = StudioState.Unknown;
                if (state == StudioState.Booked)
                    return new AppointmentBookingDto(latest.AppointmentId!.Value, type.Id!.Value, locationId, latest.StaffId,
                        startOffset, latest.EndUtc is { } eu ? ToSiteFromUtc(eu, zone) : null, "Booked"); // replay
                if (state == StudioState.Pending)
                {
                    var gen = latest.Generation;
                    var ready = await WaitUntil(async () =>
                        (await _db.StudioAppointmentBookings.AsNoTracking()
                            .Where(x => x.UserId == user.Id && x.SessionTypeId == type.Id && x.StartUtc == startUtc && x.LocationId == locationId && x.Generation == gen)
                            .Select(x => x.State).FirstOrDefaultAsync(ct)) != StudioState.Pending, ct);
                    if (!ready) throw new StudioException(503, "Your booking is still being processed; please retry shortly.");
                    continue;
                }
                if (state == StudioState.Unknown)
                {
                    var found = await FindAppointmentAsync(client.MindbodyClientId!, latest.ClaimReference, type.Id!.Value, startWall, zone, ct);
                    var tracked = await _db.StudioAppointmentBookings.FirstAsync(x => x.UserId == user.Id && x.SessionTypeId == type.Id &&
                        x.StartUtc == startUtc && x.LocationId == locationId && x.Generation == latest.Generation, ct);
                    if (found?.Id != null)
                    {
                        tracked.State = StudioState.Booked;
                        tracked.AppointmentId = found.Id;
                        tracked.StaffId = found.StaffId ?? staffId;
                        await _db.SaveChangesAsync(ct);
                        return new AppointmentBookingDto(found.Id.Value, type.Id!.Value, locationId, tracked.StaffId, startOffset,
                            found.EndDateTime is { } fe ? AtSite(Wall(fe), zone) : null, "Booked");
                    }
                    tracked.State = StudioState.Cancelled;
                    await _db.SaveChangesAsync(ct);
                    continue;
                }
            }

            var row = new StudioAppointmentBooking
            {
                UserId = user.Id,
                SessionTypeId = type.Id!.Value,
                StartUtc = startUtc,
                LocationId = locationId,
                Generation = (latest?.Generation ?? -1) + 1,
                State = StudioState.Pending,
                MindbodyClientId = client.MindbodyClientId!,
                ClaimReference = Guid.NewGuid().ToString("N"),
                StaffId = staffId,
                CreatedUtc = DateTime.UtcNow,
            };
            _db.StudioAppointmentBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                continue;
            }

            return await PlaceAppointmentAsync(row, candidates, startWall, startOffset, zone, ct);
        }
        throw new StudioException(503, "Your booking is being processed; please retry shortly.");
    }

    private static DateTimeOffset ToSiteFromUtc(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);

    private async Task<AppointmentBookingDto> PlaceAppointmentAsync(StudioAppointmentBooking row, IReadOnlyList<long> candidates,
        DateTime startWall, DateTimeOffset startOffset, TimeZoneInfo zone, CancellationToken ct)
    {
        AddAppointmentResponse response = null!;
        for (var i = 0; i < candidates.Count; i++)
        {
            // Mindbody has the final say on who can take the session: when it refuses one free trainer, try the next.
            row.StaffId = candidates[i];
            try
            {
                response = await Call(t => _mb.AppointmentApi.AddAppointment(new Req.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = t,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = row.MindbodyClientId,
                        LocationId = row.LocationId,
                        SessionTypeId = row.SessionTypeId,
                        StaffId = row.StaffId,
                        StartDateTime = startOffset,
                        PartnerExternalId = row.ClaimReference,
                    },
                }, NoRetry, ct), ct, write: true);
                break;
            }
            catch (StudioOutcomeUnknownException)
            {
                row.State = StudioState.Unknown;
                await _db.SaveChangesAsync(CancellationToken.None);
                var settled = await TrySettleAppointmentAsync(row, startWall, startOffset, zone, ct);
                if (settled != null) return settled;
                throw;
            }
            catch (StudioException ex) when (i < candidates.Count - 1 && ex.StatusCode is 400 or 409 or 422)
            {
                _logger.LogInformation("Trainer {Staff} refused the booking ({Reason}); trying the next free trainer", row.StaffId, ex.Message);
            }
            catch (StudioException)
            {
                _db.StudioAppointmentBookings.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }

        var appt = response.Appointment;
        if (appt?.Id is not { } id)
        {
            row.State = StudioState.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
            var settled = await TrySettleAppointmentAsync(row, startWall, startOffset, zone, ct);
            if (settled != null) return settled;
            throw new StudioOutcomeUnknownException("The studio system did not confirm the booking; please retry shortly.");
        }
        return await RecordAppointmentAsync(row, appt, zone, startOffset);
    }

    private async Task<AppointmentBookingDto> RecordAppointmentAsync(StudioAppointmentBooking row, Appointment appt,
        TimeZoneInfo zone, DateTimeOffset startOffset)
    {
        var end = appt.EndDateTime is { } e ? AtSite(Wall(e), zone) : (DateTimeOffset?)null;
        row.State = StudioState.Booked;
        row.AppointmentId = appt.Id;
        row.StaffId = appt.StaffId ?? row.StaffId;
        row.EndUtc = end?.UtcDateTime;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new AppointmentBookingDto(appt.Id!.Value, row.SessionTypeId, row.LocationId, row.StaffId, startOffset, end, "Booked");
    }

    private async Task<AppointmentBookingDto?> TrySettleAppointmentAsync(StudioAppointmentBooking row, DateTime startWall,
        DateTimeOffset startOffset, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var found = await FindAppointmentAsync(row.MindbodyClientId, row.ClaimReference, row.SessionTypeId, startWall, zone, ct);
            return found?.Id == null ? null : await RecordAppointmentAsync(row, found, zone, startOffset);
        }
        catch (StudioException) { return null; }
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, string reference, int sessionTypeId,
        DateTime startWall, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startWall);
        var r = await Call(t => _mb.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientId = clientId,
            RequestStartDate = DayParam(day, zone),
            RequestEndDate = DayParam(day, zone),
            RequestLimit = 200,
        }, cancellationToken: ct), ct);
        return r.Appointments?.FirstOrDefault(a => a.PartnerExternalId == reference &&
                                                    a.Status != Status.Cancelled && a.Status != Status.LateCancelled);
    }

    // ---------------------------------------------------------------- F4 cancel

    /// <summary>Cancels the caller's own class booking. Repeating the call after success succeeds again.</summary>
    public async Task CancelClassBookingAsync(ApplicationUser user, long bookingId, CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user.Id && x.State == StudioState.Active, ct);

        var row = await _db.StudioClassBookings.Where(x => x.VisitId == bookingId)
            .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);
        if (row != null && row.UserId != user.Id) row = null; // someone else's booking is "not found" to the caller
        if (row == null && client == null) throw new StudioException(404, "Booking not found.");

        int classId;
        string clientId;
        DateTime startWall;
        if (row != null)
        {
            if (row.State == StudioState.Cancelled) return; // already cancelled: a repeated request is a success
            classId = row.ClassId;
            clientId = row.MindbodyClientId;
            startWall = Wall(ToSiteFromUtc(row.StartUtc ?? DateTime.UtcNow, zone));
        }
        else
        {
            // A booking made outside this app (e.g. at the front desk): it is the caller's only if it is on their client.
            clientId = client!.MindbodyClientId!;
            var visit = await FindVisitByIdAsync(clientId, bookingId, zone, ct);
            if (visit?.ClassId is not { } vc) throw new StudioException(404, "Booking not found.");
            classId = vc;
            startWall = Wall(visit.StartDateTime ?? DateTimeOffset.UtcNow);
        }

        try
        {
            await Call(t => _mb.ClassApi.RemoveClientFromClass(new Req.ClassApi.RemoveClientFromClassOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId },
            }, NoRetry, ct), ct, write: true);
        }
        catch (StudioException ex)
        {
            // Unknown outcome or a refusal: re-read to see whether the booking is in fact gone.
            var gone = await IsVisitGoneAsync(clientId, bookingId, zone, ct);
            if (gone != true) throw;
            _logger.LogInformation(ex, "Class booking {Booking} was already removed at the studio", bookingId);
        }

        if (row != null)
        {
            row.State = StudioState.Cancelled;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<Visit?> FindVisitByIdAsync(string clientId, long visitId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(SiteNow(zone));
        var r = await Call(t => _mb.ClientApi.GetClientVisits(new Req.ClientApi.GetClientVisitsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientId = clientId,
            RequestStartDate = DayParam(today.AddDays(-30), zone),
            RequestEndDate = DayParam(today.AddDays(MaxRangeDays), zone),
            RequestLimit = 200,
        }, cancellationToken: ct), ct);
        return r.Visits?.FirstOrDefault(v => v.Id == visitId && v.ClientId == clientId);
    }

    private async Task<bool?> IsVisitGoneAsync(string clientId, long visitId, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var v = await FindVisitByIdAsync(clientId, visitId, zone, ct);
            return v == null || v.Action == Action1.Removed || v.LateCancelled == true;
        }
        catch (StudioException) { return null; }
    }

    public async Task CancelAppointmentBookingAsync(ApplicationUser user, long bookingId, CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == user.Id && x.State == StudioState.Active, ct);

        var row = await _db.StudioAppointmentBookings.Where(x => x.AppointmentId == bookingId)
            .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);
        if (row != null && row.UserId != user.Id) row = null;
        if (row == null && client == null) throw new StudioException(404, "Booking not found.");
        if (row?.State == StudioState.Cancelled) return;

        var clientId = row?.MindbodyClientId ?? client!.MindbodyClientId!;
        if (row == null)
        {
            var existing = await FindAppointmentByIdAsync(clientId, bookingId, zone, ct);
            if (existing == null) throw new StudioException(404, "Booking not found.");
        }

        try
        {
            var response = await Call(t => _mb.AppointmentApi.UpdateAppointment(new Req.AppointmentApi.UpdateAppointmentOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
            }, NoRetry, ct), ct, write: true);
            var status = response.Appointment?.Status;
            if (status != null && status != Status.Cancelled && status != Status.LateCancelled)
                throw new StudioException(409, "The studio did not cancel that appointment.");
        }
        catch (StudioException ex) when (ex is StudioOutcomeUnknownException || ex.StatusCode >= 400)
        {
            // Unknown outcome or a refusal: re-read. This booking is known to be the caller's, so if Mindbody no
            // longer lists it as booked, it has been cancelled (Mindbody does not list cancelled appointments).
            var (readOk, existing) = await TryFindAppointmentByIdAsync(clientId, bookingId, zone, ct);
            var gone = readOk && (existing == null || existing.Status == Status.Cancelled || existing.Status == Status.LateCancelled);
            if (!gone) throw;
            _logger.LogInformation(ex, "Appointment {Booking} is already cancelled at the studio", bookingId);
        }

        if (row != null)
        {
            row.State = StudioState.Cancelled;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, long appointmentId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(SiteNow(zone));
        var r = await Call(t => _mb.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientId = clientId,
            RequestAppointmentIds = [(int)appointmentId],
            RequestStartDate = DayParam(today.AddDays(-30), zone),
            RequestEndDate = DayParam(today.AddDays(MaxRangeDays), zone),
            RequestLimit = 50,
        }, cancellationToken: ct), ct);
        return r.Appointments?.FirstOrDefault(a => a.Id == appointmentId && a.ClientId == clientId);
    }

    private async Task<(bool Ok, Appointment? Appointment)> TryFindAppointmentByIdAsync(string clientId, long appointmentId,
        TimeZoneInfo zone, CancellationToken ct)
    {
        try { return (true, await FindAppointmentByIdAsync(clientId, appointmentId, zone, ct)); }
        catch (StudioException) { return (false, null); }
    }

    // ---------------------------------------------------------------- F5 trainers

    public async Task<TrainerListDto> ListTrainersAsync(CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        var ct = cts.Token;
        var (staff, partial) = await AllPages<Staff>(async (limit, offset) =>
        {
            var r = await Call(t => _mb.StaffApi.GetStaff(new Req.StaffApi.GetStaffOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var trainers = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
                s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new TrainerListDto(partial, trainers);
    }
}
