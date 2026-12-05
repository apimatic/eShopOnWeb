using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

/// <summary>
/// Studio bookings on top of Mindbody. Every write follows: claim (saved before the call) -> SDK call ->
/// record the result; every ambiguous write is settled by re-reading the client's schedule.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int ListPageCap = 10;
    private const int LookupPageCap = 5;
    private const int MaxClassRangeDays = 62;
    private const int MaxSlotRangeDays = 31;
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly string[] RequiredDetailNames =
        { "streetAddress", "city", "state", "postalCode", "dateOfBirth", "mobilePhone", "referredBy" };

    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteCache _cache;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gateway, StudioSiteCache cache, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _cache = cache;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private CancellationToken _requestAborted;

    private string SiteId => _gateway.SiteId;

    // ------------------------------------------------------------------ plumbing

    /// <summary>
    /// Runs a handler inside ONE total budget (shared by every Mindbody call it makes) and turns every
    /// provider failure into a <see cref="StudioException"/> (4xx with a reason, or 5xx).
    /// </summary>
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        _requestAborted = requestAborted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(_gateway.Settings.TotalBudgetSeconds));
        try
        {
            return await body(budget.Token);
        }
        catch (MindbodyRefusalException ex)
        {
            throw FromRefusal(ex);
        }
        catch (MindbodyUnavailableException ex)
        {
            _logger.LogWarning(ex, "Studio request could not be completed");
            throw new StudioException(503, "The studio service did not answer; please try again.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio service did not answer in time; please try again.");
        }
    }

    private static StudioException FromRefusal(MindbodyRefusalException ex)
    {
        // OUR credentials failing is not the caller's fault.
        if (ex.StatusCode is 401 or 403) return new StudioException(502, "The studio service is not available.", ex);
        return new StudioException(ex.StatusCode, ex.Message, ex);
    }

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>A date-time Mindbody reports in the SITE's local time, as an instant with the site's offset.</summary>
    private static DateTimeOffset SiteLocal(DateTimeOffset? value, TimeZoneInfo zone) =>
        AtSite(value!.Value.DateTime, zone);

    private static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone);

    private static DateOnly SiteToday(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>
    /// How a site-local wall-clock date/time is sent to Mindbody. Verified against the sandbox: an explicit non-zero
    /// offset is converted to UTC and the UTC wall clock is then read as site time (so a "-08:00" value books 8 hours
    /// late), while a zero offset keeps the wall clock as written. The SDK always writes an offset, so the wall clock is
    /// sent with offset +00:00.
    /// </summary>
    private static DateTimeOffset AsWall(DateTimeOffset siteLocal) =>
        new(DateTime.SpecifyKind(siteLocal.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    private static DateTimeOffset MidnightAt(DateOnly day, TimeZoneInfo zone) =>
        AtSite(day.ToDateTime(TimeOnly.MinValue), zone);

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        RunAsync(async c =>
        {
            if (from.HasValue && to.HasValue) ValidateClassRange(from.Value, to.Value); // no need to ask Mindbody
            var facts = await _cache.GetAsync(c);
            var today = SiteToday(facts.Zone);
            var start = from ?? today;
            var end = to ?? (from.HasValue ? from.Value.AddDays(7) : today.AddDays(7));
            ValidateClassRange(start, end);

            var windowStart = MidnightAt(start, facts.Zone);
            var windowEnd = MidnightAt(end.AddDays(1), facts.Zone);
            var now = DateTimeOffset.UtcNow;

            var result = new StudioClassListDto { From = start, To = end };
            var seen = new HashSet<int>();
            var offset = 0;
            for (var page = 0; ; page++)
            {
                if (page >= ListPageCap) { result.Truncated = true; break; }
                var offsetNow = offset;
                var response = await _gateway.CallAsync((auth, cc) => _gateway.Client.ClassApi.GetClasses(
                    new GetClassesOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = auth,
                        RequestStartDateTime = AsWall(windowStart),
                        RequestEndDateTime = AsWall(MidnightAt(end, facts.Zone)),
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestLimit = PageSize,
                        RequestOffset = offsetNow
                    }, cancellationToken: cc), c);
                var items = response.Classes ?? new List<Class>();
                result.TotalResults = response.PaginationResponse?.TotalResults ?? Math.Max(result.TotalResults, offset + items.Count);
                foreach (var cls in items)
                {
                    if (cls.Id is null || cls.StartDateTime is null || cls.EndDateTime is null) continue;
                    var startsAt = SiteLocal(cls.StartDateTime, facts.Zone);
                    if (!IsAttendable(cls, startsAt, now)) continue;
                    if (startsAt < windowStart || startsAt >= windowEnd) continue;
                    if (!seen.Add(cls.Id.Value)) continue;
                    result.Classes.Add(ToDto(cls, facts.Zone));
                }
                offset += PageSize;
                if (items.Count < PageSize || offset >= result.TotalResults) break;
            }
            result.Classes = result.Classes.OrderBy(x => x.StartTime).ThenBy(x => x.ClassId).ToList();
            return result;
        }, ct);

    private static void ValidateClassRange(DateOnly start, DateOnly end)
    {
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");
    }

    private static bool IsAttendable(Class cls, DateTimeOffset startsAt, DateTimeOffset now)
    {
        if (cls.IsCanceled == true || cls.Active == false) return false;
        if (cls.IsAvailable == false) return false;
        if (cls.MaxCapacity.HasValue && cls.TotalBooked.HasValue && cls.TotalBooked >= cls.MaxCapacity) return false;
        return startsAt > now;
    }

    private static StudioClassDto ToDto(Class cls, TimeZoneInfo zone) => new()
    {
        ClassId = cls.Id!.Value,
        Name = cls.ClassDescription?.Name,
        StartTime = SiteLocal(cls.StartDateTime, zone),
        EndTime = SiteLocal(cls.EndDateTime, zone),
        Location = cls.Location?.Id is { } lid ? new StudioLocationDto { Id = lid, Name = cls.Location.Name } : null,
        Trainer = cls.Staff?.DisplayName ?? cls.Staff?.FirstName,
        Capacity = cls.MaxCapacity,
        Booked = cls.TotalBooked
    };

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotListDto> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        RunAsync(async c =>
        {
            if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
            if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
            if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
            if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxSlotRangeDays)
                throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

            var facts = await _cache.GetAsync(c);
            var type = RequireAppointmentType(facts, sessionTypeId.Value);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength
                ?? throw new StudioException(422, "This session type has no duration.");

            var (grid, truncated) = await LoadGridAsync(sessionTypeId.Value, c);
            var now = DateTimeOffset.UtcNow;
            var result = new StudioSlotListDto
            {
                SessionTypeId = sessionTypeId.Value, SessionTypeName = type.Name, From = from.Value, To = to.Value,
                Truncated = truncated
            };
            for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
            {
                foreach (var t in grid)
                {
                    var wall = day.ToDateTime(TimeOnly.MinValue).Add(t);
                    if (facts.Zone.IsInvalidTime(wall)) continue; // does not exist on a spring-forward day
                    var start = AtSite(wall, facts.Zone);
                    if (start <= now) continue;
                    result.Slots.Add(new StudioSlotDto
                    {
                        StartTime = start,
                        EndTime = ToSite(start.AddMinutes(length), facts.Zone)
                    });
                }
            }
            result.TotalResults = result.Slots.Count;
            return result;
        }, ct);

    /// <summary>The start times of day the studio offers a session type (site-local), from GetActiveSessionTimes.</summary>
    private async Task<(List<TimeSpan> Grid, bool Truncated)> LoadGridAsync(int sessionTypeId, CancellationToken c)
    {
        var times = new List<string>();
        var truncated = false;
        var response = await _gateway.CallAsync((auth, cc) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId,
                Authorization = auth,
                RequestSessionTypeIds = new[] { sessionTypeId }
            }, cancellationToken: cc), c);
        var forType = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        if (forType?.ActiveSessionTimes != null)
        {
            times.AddRange(forType.ActiveSessionTimes);
        }
        else
        {
            // fall back to the distinct list, which is paged
            var offset = 0;
            var current = response;
            for (var page = 0; ; page++)
            {
                var got = current.ActiveSessionTimes ?? new List<string>();
                times.AddRange(got);
                var total = current.PaginationResponse?.TotalResults ?? times.Count;
                offset += PageSize;
                if (got.Count < PageSize || offset >= total) break;
                if (page + 1 >= ListPageCap) { truncated = true; break; }
                var offsetNow = offset;
                current = await _gateway.CallAsync((auth, cc) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
                    new GetActiveSessionTimesOperationRequest
                    {
                        SiteId = SiteId, Authorization = auth, RequestSessionTypeIds = new[] { sessionTypeId },
                        RequestLimit = PageSize, RequestOffset = offsetNow
                    }, cancellationToken: cc), c);
            }
        }

        var grid = times.Select(t => TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts) ? ts : (TimeSpan?)null)
            .Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();
        return (grid, truncated);
    }

    private static SessionType RequireAppointmentType(StudioSiteFacts facts, int id)
    {
        if (!facts.SessionTypes.TryGetValue(id, out var type) || (type.DefaultTimeLength ?? type.StaffTimeLength) is null)
            throw new StudioException(404, $"Session type {id} is not one the studio offers for one-to-one sessions.");
        return type;
    }

    // ------------------------------------------------------------------ 5. trainers (admin)

    public Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct) =>
        RunAsync(async c =>
        {
            var result = new StudioTrainerListDto();
            var offset = 0;
            for (var page = 0; ; page++)
            {
                if (page >= 20) { result.Truncated = true; break; }
                var offsetNow = offset;
                var response = await _gateway.CallAsync((auth, cc) => _gateway.Client.StaffApi.GetStaff(
                    new GetStaffOperationRequest
                    {
                        SiteId = SiteId, Authorization = auth, RequestLimit = PageSize, RequestOffset = offsetNow
                    }, cancellationToken: cc), c);
                var items = response.StaffMembers ?? new List<Staff>();
                result.TotalResults = response.PaginationResponse?.TotalResults ?? offset + items.Count;
                foreach (var s in items)
                {
                    if (s.Id is null) continue;
                    if (s.Active == false) continue;
                    if (s.ClassTeacher != true && s.AppointmentInstructor != true) continue;
                    result.Trainers.Add(new StudioTrainerDto
                    {
                        Id = s.Id.Value, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName,
                        Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                        Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode,
                        Country = s.Country, Bio = s.Bio, ImageUrl = s.ImageUrl,
                        TeachesClasses = s.ClassTeacher == true, TakesAppointments = s.AppointmentInstructor == true
                    });
                }
                offset += PageSize;
                if (items.Count < PageSize || offset >= result.TotalResults) break;
            }
            return result;
        }, ct);

    // ------------------------------------------------------------------ clients

    private static string NewClientId(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.ToLowerInvariant()));
        return "ESHOP" + Convert.ToHexString(hash, 0, 8);
    }

    private static List<string> MissingDetails(StudioClientDetails d)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        return missing;
    }

    private async Task<string> ReadClientIdAsync(string newId, CancellationToken ct)
    {
        var r = await _gateway.CallAsync((auth, c) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = auth, RequestClientIDs = new[] { newId }, RequestIncludeInactive = true
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id ?? "";
    }

    /// <summary>The caller's studio client id, if the shopper already is a client; null otherwise.</summary>
    private async Task<string?> FindClientIdAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == userName, ct);
        return row is { Status: "Ready", MindbodyClientId: { Length: > 0 } id } ? id : null;
    }

    /// <summary>
    /// A shopper is a studio client, created once from their eShop identity at the home location they chose.
    /// Claim (StudioClient primary key) -> AddClient -> record the id.
    /// </summary>
    private async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct,
        bool recreate = false)
    {
        if (!recreate)
        {
            var known = await FindClientIdAsync(userName, ct);
            if (known != null) return known;
        }

        var user = await _users.FindByNameAsync(userName)
            ?? throw new StudioException(404, $"No eShop shopper '{userName}'.");

        details ??= new StudioClientDetails();
        var missing = MissingDetails(details);
        if (missing.Count > 0)
            throw new StudioException(400, "A first booking needs these details: " + string.Join(", ", missing) + ".");

        var facts = await _cache.GetAsync(ct);
        var homeId = details.HomeLocationId!.Value;
        if (!facts.Locations.ContainsKey(homeId))
            throw new StudioException(400, $"Location {homeId} is not one of the studio's locations.");
        var referral = facts.ReferralTypes.FirstOrDefault(r => string.Equals(r, details.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException(400, "'referredBy' must be one of: " + string.Join(", ", facts.ReferralTypes) + ".");
        if (details.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "'dateOfBirth' must be in the past.");

        var newId = NewClientId(userName);

        // ---- claim
        var row = new StudioClient { UserName = userName, Status = "Creating", HomeLocationId = homeId };
        if (recreate)
        {
            var existing = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == userName, ct);
            if (existing != null)
            {
                existing.Status = "Creating"; existing.MindbodyClientId = null; existing.HomeLocationId = homeId;
                existing.Version++;
                row = existing;
            }
            else _db.StudioClients.Add(row);
        }
        else _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbUpdateConcurrencyException)
        {
            // someone else holds the claim for this shopper
            _db.ChangeTracker.Clear();
            var current = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == userName, ct);
            if (current is { Status: "Ready", MindbodyClientId: { Length: > 0 } cid } && !recreate) return cid;
            var found = await SettleAsync(st => ReadClientIdAsync(newId, st), ct);
            if (!string.IsNullOrEmpty(found.Value))
            {
                await MarkClientReadyAsync(userName, found.Value, ct);
                return found.Value;
            }
            if (current != null && DateTime.UtcNow - current.CreatedUtc > StaleClaim && found.Ok)
            {
                _db.StudioClients.Remove(await _db.StudioClients.FirstAsync(x => x.UserName == userName, ct));
                await _db.SaveChangesAsync(ct);
                return await EnsureClientAsync(userName, details, ct);
            }
            throw new StudioException(409, "Your studio profile is being created; please try again in a moment.");
        }

        // ---- SDK call
        var parts = ClientNameFrom(user.Email ?? userName, details);
        var body = new AddClientRequest
        {
            FirstName = parts.First,
            LastName = parts.Last,
            Email = user.Email,
            AddressLine1 = details.StreetAddress!.Trim(),
            City = details.City!.Trim(),
            State = details.State!.Trim(),
            PostalCode = details.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(details.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = details.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = homeId },
            NewId = newId,
            SendAccountEmails = false,
            SendPromotionalEmails = false,
            SendScheduleEmails = false
        };
        string clientId;
        try
        {
            var created = await _gateway.CallAsync((auth, c) => _gateway.Client.ClientApi.AddClient(
                new AddClientOperationRequest { SiteId = SiteId, Authorization = auth, Body = body },
                MindbodyGateway.WriteOptions, c), ct);
            clientId = created.Client?.Id ?? newId;
        }
        catch (MindbodyRefusalException refusal)
        {
            // REMEDY: the client may already exist (a resend, or made by another request): re-read by NewId.
            var existing = await ReadClientIdAsync(newId, ct);
            if (existing.Length == 0)
            {
                var dups = await _gateway.CallAsync((auth, c) => _gateway.Client.ClientApi.GetClientDuplicates(
                    new GetClientDuplicatesOperationRequest
                    {
                        SiteId = SiteId, Authorization = auth, RequestFirstName = parts.First,
                        RequestLastName = parts.Last, RequestEmail = user.Email
                    }, cancellationToken: c), ct);
                await ReleaseClientAsync(userName, ct);
                if (dups.ClientDuplicates is { Count: > 0 })
                    throw new StudioException(409, "A studio client with these details already exists under another id.", refusal);
                throw;
            }
            clientId = existing;
        }
        catch (MindbodyUnavailableException)
        {
            // unknown outcome: the client may have been created. Settle with a re-read before answering.
            var found = await SettleAsync(st => ReadClientIdAsync(newId, st), ct);
            if (string.IsNullOrEmpty(found.Value))
            {
                if (found.Ok) await ReleaseClientAsync(userName, ct); // not created: free the claim
                throw;
            }
            clientId = found.Value;
        }
        await MarkClientReadyAsync(userName, clientId, ct);
        _logger.LogInformation("Studio client created for shopper {User}", userName);
        return clientId;
    }

    private async Task MarkClientReadyAsync(string userName, string clientId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == userName, ct);
        if (row == null) return;
        row.Status = "Ready";
        row.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClientAsync(string userName, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(x => x.UserName == userName && x.Status == "Creating", ct);
        if (row == null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private static (string First, string Last) ClientNameFrom(string identity, StudioClientDetails details)
    {
        if (!string.IsNullOrWhiteSpace(details.FirstName) && !string.IsNullOrWhiteSpace(details.LastName))
            return (details.FirstName.Trim(), details.LastName.Trim());
        var local = identity.Split('@')[0];
        var tokens = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(details.FirstName) ? details.FirstName.Trim()
            : tokens.Length > 0 ? Cap(tokens[0]) : "Shopper";
        var last = !string.IsNullOrWhiteSpace(details.LastName) ? details.LastName.Trim()
            : tokens.Length > 1 ? Cap(string.Join(' ', tokens.Skip(1))) : "Shopper";
        return (first, last);
    }

    // ------------------------------------------------------------------ settle (unknown outcomes)

    private sealed record Settled<T>(T? Value, bool Ok);

    /// <summary>
    /// Runs a re-read under its own short budget so an exhausted write budget still gets one look.
    /// Settled=false means the re-read itself failed: the outcome stays unknown.
    /// </summary>
    private async Task<Settled<T>> SettleAsync<T>(Func<CancellationToken, Task<T>> reread, CancellationToken handlerToken)
    {
        var requestAborted = _requestAborted;
        try
        {
            using var settle = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            settle.CancelAfter(SettleBudget);
            return new Settled<T>(await reread(settle.Token), true);
        }
        catch (Exception ex) when (ex is MindbodyRefusalException or MindbodyUnavailableException or OperationCanceledException)
        {
            if (requestAborted.IsCancellationRequested) throw;
            _logger.LogError(ex, "Could not settle an ambiguous studio write; outcome unknown");
            return new Settled<T>(default, false);
        }
    }

    // ------------------------------------------------------------------ schedule re-reads

    private sealed record ScheduleHit(long? VisitId, int? ClassId, int? AppointmentId, bool Cancelled, DateTimeOffset Start, long? StaffId);

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct)
    {
        var all = new List<VisitWithWaitlistInfo>();
        var offset = 0;
        for (var page = 0; page < LookupPageCap; page++)
        {
            var offsetNow = offset;
            var r = await _gateway.CallAsync((auth, c) => _gateway.Client.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = SiteId, Authorization = auth, RequestClientId = clientId,
                    RequestStartDate = AsWall(from), RequestEndDate = AsWall(to), RequestLimit = PageSize, RequestOffset = offsetNow
                }, cancellationToken: c), ct);
            var items = r.Visits ?? new List<VisitWithWaitlistInfo>();
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            offset += PageSize;
            if (items.Count < PageSize || offset >= total) return all;
        }
        // cap hit: never treat "not found" as "not booked"
        throw new MindbodyUnavailableException("The client's schedule is too long to read completely.");
    }

    private static bool IsCancelled(VisitWithWaitlistInfo v) =>
        v.LateCancelled == true ||
        (v.AppointmentStatus != null && (v.AppointmentStatus == AppointmentStatus.Cancelled || v.AppointmentStatus == AppointmentStatus.LateCancelled));

    // ------------------------------------------------------------------ claims

    private static string ClaimKey(string kind, string user, string rest) => $"{kind}|{user.ToLowerInvariant()}|{rest}";

    private enum ClaimOutcome { Taken, Booked, InProgress }

    /// <summary>
    /// The claim is a row whose primary key is refused when it already exists. Returns Taken when this
    /// caller owns the write, Booked when the same booking was already made (existing holds the result).
    /// </summary>
    private async Task<(ClaimOutcome Outcome, StudioClaim Claim)> TakeClaimAsync(string key, string kind, string owner,
        Func<StudioClaim, CancellationToken, Task<bool>> settlePending, CancellationToken ct)
    {
        var claim = new StudioClaim { Key = key, Kind = kind, Owner = owner, Status = "Pending" };
        _db.StudioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (ClaimOutcome.Taken, claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
        }

        var existing = await _db.StudioClaims.FirstAsync(x => x.Key == key, ct);
        switch (existing.Status)
        {
            case "Booked":
                return (ClaimOutcome.Booked, existing);
            case "Cancelled":
                return await TakeOver(existing, ct);
            default: // Pending: another request (or a lost answer) holds it
                if (await settlePending(existing, ct))
                {
                    var settled = await _db.StudioClaims.AsNoTracking().FirstAsync(x => x.Key == key, ct);
                    return (ClaimOutcome.Booked, settled);
                }
                if (DateTime.UtcNow - existing.UpdatedUtc > StaleClaim) return await TakeOver(existing, ct);
                return (ClaimOutcome.InProgress, existing);
        }
    }

    private async Task<(ClaimOutcome, StudioClaim)> TakeOver(StudioClaim existing, CancellationToken ct)
    {
        existing.Status = "Pending";
        existing.BookingId = null;
        existing.ResultJson = null;
        existing.UpdatedUtc = DateTime.UtcNow;
        existing.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
            return (ClaimOutcome.Taken, existing);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return (ClaimOutcome.InProgress, existing);
        }
    }

    private async Task ReleaseClaimAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key && x.Status == "Pending", ct);
        if (row == null) return;
        _db.StudioClaims.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private async Task CompleteClaimAsync(string key, string status, long? bookingId, object? result, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (row == null) return;
        row.Status = status;
        row.BookingId = bookingId ?? row.BookingId;
        if (result != null) row.ResultJson = JsonSerializer.Serialize(result);
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingDto? ReadResult(StudioClaim claim) =>
        claim.ResultJson is null ? null : JsonSerializer.Deserialize<StudioBookingDto>(claim.ResultJson);

    // ------------------------------------------------------------------ 3. book a class

    public Task<StudioBookingDto> BookClassAsync(string userName, BookClassRequest request, bool asAdmin, CancellationToken ct) =>
        RunAsync(c => BookClassCoreAsync(userName, request.ClassId, request, asAdmin, c), ct);

    private async Task<StudioBookingDto> BookClassCoreAsync(string userName, int classId, StudioClientDetails details,
        bool asAdmin, CancellationToken ct)
    {
        if (classId <= 0) throw new StudioException(400, "'classId' is required.");
        var key = ClaimKey("class", userName, classId.ToString(CultureInfo.InvariantCulture));

        // fast path for a resend: the same booking was already made, answer with it
        var done = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key && x.Status == "Booked", ct);
        if (done != null && ReadResult(done) is { } already) return already;

        var facts = await _cache.GetAsync(ct);
        var cls = await LookupClassAsync(classId, asAdmin, facts, ct); // invariant: the class is in the timetable
        var startsAt = SiteLocal(cls.StartDateTime, facts.Zone);
        var dto = ToBookingDto(cls, facts.Zone);

        var clientId = await EnsureClientAsync(userName, details, ct);

        var (outcome, claim) = await TakeClaimAsync(key, "class", userName,
            async (pending, c) => await SettleClassAsync(userName, clientId, cls, key, dto, c), ct);
        if (outcome == ClaimOutcome.Booked) return ReadResult(claim) ?? dto with { BookingId = claim.BookingId ?? 0 };
        if (outcome == ClaimOutcome.InProgress)
            throw new StudioException(409, "This booking is already being made; please try again in a moment.");

        // claim is ours: now the class must still be attendable
        if (!asAdmin && !IsAttendable(cls, startsAt, DateTimeOffset.UtcNow))
        {
            await ReleaseClaimAsync(key, ct);
            throw new StudioException(409, "This class can no longer be booked (full, started or cancelled).");
        }
        if (cls.IsCanceled == true)
        {
            await ReleaseClaimAsync(key, ct);
            throw new StudioException(409, "This class is cancelled.");
        }

        // Mindbody books the same client into the same class twice, so look before the write: the shopper may
        // already hold a place (made before this app's ledger, or lost with it).
        var remedied = false;
        try
        {
            var held = await FindClassVisitAsync(clientId, cls, ct);
            if (held?.Id is { } heldId)
            {
                var result = dto with { BookingId = heldId };
                await CompleteClaimAsync(key, "Booked", heldId, result, ct);
                return result;
            }
        }
        catch (MindbodyRefusalException refusal) when (LooksLikeMissingClient(refusal))
        {
            // the mapped studio client is unknown to Mindbody: REMEDY by creating it, then book
            remedied = true;
            try { clientId = await EnsureClientAsync(userName, details, ct, recreate: true); }
            catch (Exception) { await ReleaseClaimAsync(key, _requestAborted); throw; }
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(key, _requestAborted);
            throw;
        }

        while (true)
        {
            try
            {
                var response = await _gateway.CallAsync((auth, c) => _gateway.Client.ClassApi.AddClientToClass(
                    new AddClientToClassOperationRequest
                    {
                        SiteId = SiteId, Authorization = auth,
                        Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false, Test = false, RequirePayment = false }
                    }, MindbodyGateway.WriteOptions, c), ct);
                var visit = response.Visit;
                if (visit?.WaitlistEntryId != null || visit?.Id is null)
                {
                    await ReleaseClaimAsync(key, ct);
                    throw new StudioException(409, "The class is full; you were not given a place.");
                }
                var result = dto with { BookingId = visit.Id.Value };
                await CompleteClaimAsync(key, "Booked", visit.Id.Value, result, ct);
                return result;
            }
            catch (MindbodyRefusalException refusal)
            {
                // REMEDY 1: the studio client is unknown to Mindbody (removed, or never made): create it, send once more.
                if (!remedied && LooksLikeMissingClient(refusal))
                {
                    remedied = true;
                    clientId = await EnsureClientAsync(userName, details, ct, recreate: true);
                    continue;
                }
                // REMEDY 2: already booked (a resend after a lost answer): re-read by the reference we sent.
                var found = await FindClassVisitAsync(clientId, cls, ct);
                if (found != null)
                {
                    var result = dto with { BookingId = found.Id!.Value };
                    await CompleteClaimAsync(key, "Booked", found.Id, result, ct);
                    return result;
                }
                await ReleaseClaimAsync(key, ct);
                throw;
            }
            catch (MindbodyUnavailableException)
            {
                // unknown outcome: settle before answering
                var found = await SettleAsync(st => FindClassVisitAsync(clientId, cls, st), ct);
                if (found.Value != null)
                {
                    var result = dto with { BookingId = found.Value.Id!.Value };
                    await CompleteClaimAsync(key, "Booked", found.Value.Id, result, ct);
                    return result;
                }
                if (found.Ok) await ReleaseClaimAsync(key, ct);
                throw;
            }
        }
    }

    /// <summary>Mindbody answers 400 with code ClientNotFound when the client id it was sent is unknown (verified on the sandbox).</summary>
    private static bool LooksLikeMissingClient(MindbodyRefusalException r) =>
        string.Equals(r.Code, "ClientNotFound", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> SettleClassAsync(string userName, string clientId, Class cls, string key, StudioBookingDto dto,
        CancellationToken ct)
    {
        var settled = await SettleAsync(st => FindClassVisitAsync(clientId, cls, st), ct);
        if (settled.Value?.Id is not { } id) return false;
        await CompleteClaimAsync(key, "Booked", id, dto with { BookingId = id }, ct);
        return true;
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, Class cls, CancellationToken ct)
    {
        var facts = await _cache.GetAsync(ct);
        var day = SiteLocal(cls.StartDateTime, facts.Zone);
        var visits = await ReadScheduleAsync(clientId, day.AddDays(-1), day.AddDays(2), ct);
        return visits.FirstOrDefault(v => v.ClassId == cls.Id && !IsCancelled(v) && v.Id.HasValue);
    }

    private async Task<Class> LookupClassAsync(int classId, bool asAdmin, StudioSiteFacts facts, CancellationToken ct)
    {
        var today = SiteToday(facts.Zone);
        var from = MidnightAt(today.AddDays(-1), facts.Zone);
        var to = MidnightAt(today.AddDays(_gateway.Settings.ClassLookupHorizonDays), facts.Zone);
        var offset = 0;
        for (var page = 0; page < LookupPageCap; page++)
        {
            var offsetNow = offset;
            var r = await _gateway.CallAsync((auth, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId, Authorization = auth, RequestClassIds = new[] { classId },
                RequestStartDateTime = AsWall(from), RequestEndDateTime = AsWall(to),
                RequestHideCanceledClasses = false, RequestSchedulingWindow = asAdmin ? null : true,
                RequestLimit = PageSize, RequestOffset = offsetNow
            }, cancellationToken: c), ct);
            var items = r.Classes ?? new List<Class>();
            var hit = items.FirstOrDefault(x => x.Id == classId);
            if (hit != null && hit.StartDateTime != null && hit.EndDateTime != null) return hit;
            offset += PageSize;
            if (items.Count < PageSize || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }
        throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
    }

    private static StudioBookingDto ToBookingDto(Class cls, TimeZoneInfo zone) => new()
    {
        Kind = "class",
        ClassId = cls.Id,
        Name = cls.ClassDescription?.Name,
        StartTime = SiteLocal(cls.StartDateTime, zone),
        EndTime = SiteLocal(cls.EndDateTime, zone),
        Location = cls.Location?.Id is { } lid ? new StudioLocationDto { Id = lid, Name = cls.Location.Name } : null
    };

    // ------------------------------------------------------------------ 6. admin books a shopper

    public Task<StudioBookingDto> BookClassForShopperAsync(AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ShopperUserName))
            throw new StudioException(400, "'shopperUserName' is required.");
        return RunAsync(async c =>
        {
            var shopper = await _users.FindByNameAsync(request.ShopperUserName!)
                ?? throw new StudioException(404, $"No eShop shopper '{request.ShopperUserName}'.");
            return await BookClassCoreAsync(shopper.UserName!, request.ClassId, request, asAdmin: true, c);
        }, ct);
    }

    // ------------------------------------------------------------------ 3. book an appointment

    public Task<StudioBookingDto> BookAppointmentAsync(string userName, BookAppointmentRequest request, CancellationToken ct) =>
        RunAsync(c => BookAppointmentCoreAsync(userName, request, c), ct);

    private async Task<StudioBookingDto> BookAppointmentCoreAsync(string userName, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (request.StartTime == default) throw new StudioException(400, "'startTime' is required.");
        var startUtc = request.StartTime.UtcDateTime;
        var key = ClaimKey("appointment", userName, $"{request.SessionTypeId}|{startUtc:yyyyMMddTHHmmss}");

        var done = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key && x.Status == "Booked", ct);
        if (done != null && ReadResult(done) is { } already) return already;

        var facts = await _cache.GetAsync(ct);
        var type = RequireAppointmentType(facts, request.SessionTypeId);
        if (request.StartTime <= DateTimeOffset.UtcNow) throw new StudioException(400, "'startTime' must be in the future.");
        var (offered, _) = await LoadGridAsync(request.SessionTypeId, ct);
        if (!offered.Contains(ToSite(request.StartTime, facts.Zone).TimeOfDay))
            throw new StudioException(400, "'startTime' is not one of the times the studio starts that session type.");

        // invariant: the start must be one a trainer is free for (GetBookableItems)
        var slot = await FindBookableAsync(request, facts, ct)
            ?? throw new StudioException(409, "No trainer is free at that time for that session type.");
        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location!.Id!.Value;
        if (!facts.Locations.ContainsKey(locationId))
            throw new StudioException(409, "That time is at a location the studio does not offer.");
        var startSite = ToSite(request.StartTime, facts.Zone);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength!.Value;

        var dto = new StudioBookingDto
        {
            Kind = "appointment", SessionTypeId = request.SessionTypeId, Name = type.Name,
            StartTime = startSite, EndTime = ToSite(startSite.AddMinutes(length), facts.Zone),
            Location = new StudioLocationDto { Id = locationId, Name = slot.Location.Name }
        };

        var clientId = await EnsureClientAsync(userName, request, ct);

        var (outcome, claim) = await TakeClaimAsync(key, "appointment", userName,
            async (pending, c) =>
            {
                var s = await SettleAsync(st => FindAppointmentVisitAsync(clientId, startSite, staffId, facts.Zone, st), ct);
                if (s.Value?.AppointmentId is not { } aid) return false;
                await CompleteClaimAsync(key, "Booked", aid, dto with { BookingId = aid }, ct);
                return true;
            }, ct);
        if (outcome == ClaimOutcome.Booked) return ReadResult(claim) ?? dto with { BookingId = claim.BookingId ?? 0 };
        if (outcome == ClaimOutcome.InProgress)
            throw new StudioException(409, "This booking is already being made; please try again in a moment.");

        var remedied = false;
        try
        {
            var held = await FindAppointmentVisitAsync(clientId, startSite, staffId, facts.Zone, ct);
            if (held?.AppointmentId is { } heldId)
            {
                var result = dto with { BookingId = heldId };
                await CompleteClaimAsync(key, "Booked", heldId, result, ct);
                return result;
            }
        }
        catch (MindbodyRefusalException refusal) when (LooksLikeMissingClient(refusal))
        {
            remedied = true;
            try { clientId = await EnsureClientAsync(userName, request, ct, recreate: true); }
            catch (Exception) { await ReleaseClaimAsync(key, _requestAborted); throw; }
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(key, _requestAborted);
            throw;
        }

        while (true)
        {
            try
            {
                var response = await _gateway.CallAsync((auth, c) => _gateway.Client.AppointmentApi.AddAppointment(
                    new AddAppointmentOperationRequest
                    {
                        SiteId = SiteId, Authorization = auth,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId, LocationId = locationId, SessionTypeId = request.SessionTypeId,
                            StaffId = staffId, StartDateTime = AsWall(startSite), SendEmail = false, Test = false
                        }
                    }, MindbodyGateway.WriteOptions, c), ct);
                if (response.Appointment?.Id is not { } id)
                {
                    await ReleaseClaimAsync(key, ct);
                    throw new StudioException(502, "The studio did not confirm the appointment.");
                }
                var result = dto with { BookingId = id };
                await CompleteClaimAsync(key, "Booked", id, result, ct);
                return result;
            }
            catch (MindbodyRefusalException refusal)
            {
                if (!remedied && LooksLikeMissingClient(refusal))
                {
                    remedied = true;
                    clientId = await EnsureClientAsync(userName, request, ct, recreate: true);
                    continue;
                }
                var found = await FindAppointmentVisitAsync(clientId, startSite, staffId, facts.Zone, ct);
                if (found?.AppointmentId is { } aid)
                {
                    var result = dto with { BookingId = aid };
                    await CompleteClaimAsync(key, "Booked", aid, result, ct);
                    return result;
                }
                await ReleaseClaimAsync(key, ct);
                throw;
            }
            catch (MindbodyUnavailableException)
            {
                var found = await SettleAsync(st => FindAppointmentVisitAsync(clientId, startSite, staffId, facts.Zone, st), ct);
                if (found.Value?.AppointmentId is { } aid)
                {
                    var result = dto with { BookingId = aid };
                    await CompleteClaimAsync(key, "Booked", aid, result, ct);
                    return result;
                }
                if (found.Ok) await ReleaseClaimAsync(key, ct);
                throw;
            }
        }
    }

    private async Task<Availability?> FindBookableAsync(BookAppointmentRequest request, StudioSiteFacts facts, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(ToSite(request.StartTime, facts.Zone).DateTime);
        var offset = 0;
        for (var page = 0; page < LookupPageCap; page++)
        {
            var offsetNow = offset;
            var r = await _gateway.CallAsync((auth, c) => _gateway.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = SiteId, Authorization = auth,
                    RequestSessionTypeIds = new[] { request.SessionTypeId },
                    RequestStartDate = AsWall(MidnightAt(day, facts.Zone)), RequestEndDate = AsWall(MidnightAt(day.AddDays(1), facts.Zone)),
                    RequestLocationIds = request.LocationId.HasValue ? new[] { request.LocationId.Value } : null,
                    RequestStaffIds = request.StaffId.HasValue ? new[] { request.StaffId.Value } : null,
                    RequestLimit = PageSize, RequestOffset = offsetNow
                }, cancellationToken: c), ct);
            var items = r.Availabilities ?? new List<Availability>();
            var hit = items.FirstOrDefault(a =>
                a.Staff?.Id != null && a.Location?.Id != null && a.StartDateTime != null &&
                (request.StaffId is null || a.Staff.Id == request.StaffId) &&
                (request.LocationId is null || a.Location.Id == request.LocationId) &&
                SiteLocal(a.StartDateTime, facts.Zone) <= request.StartTime &&
                request.StartTime <= SiteLocal(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime, facts.Zone));
            if (hit != null) return hit;
            offset += PageSize;
            if (items.Count < PageSize || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }
        return null;
    }

    private async Task<VisitWithWaitlistInfo?> FindAppointmentVisitAsync(string clientId, DateTimeOffset start, long staffId,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(clientId, start.AddDays(-1), start.AddDays(2), ct);
        return visits.FirstOrDefault(v => v.AppointmentId.HasValue && !IsCancelled(v) && v.StartDateTime.HasValue &&
            SiteLocal(v.StartDateTime, zone) == start && (v.StaffId is null || v.StaffId == staffId));
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancelDto> CancelClassBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, appointment: false, ct);

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, appointment: true, ct);

    private Task<StudioCancelDto> CancelAsync(string userName, long bookingId, bool appointment, CancellationToken ct) =>
        RunAsync(async c =>
        {
            var kind = appointment ? "cancel-appointment" : "cancel-class";
            var cancelKey = ClaimKey(kind, userName, bookingId.ToString(CultureInfo.InvariantCulture));
            var done = new StudioCancelDto { BookingId = bookingId };

            // a resend of a cancel that already went through: answer success
            if (await _db.StudioClaims.AsNoTracking().AnyAsync(x => x.Key == cancelKey && x.Status == "Cancelled", c)) return done;

            var clientId = await FindClientIdAsync(userName, c)
                ?? throw new StudioException(404, "You have no studio bookings.");
            var facts = await _cache.GetAsync(c);
            var today = MidnightAt(SiteToday(facts.Zone), facts.Zone);

            // ownership: the booking must be on THIS shopper's own schedule (404 hides other people's bookings)
            var visits = await ReadScheduleAsync(clientId, today.AddDays(-1), today.AddDays(366), c);
            var visit = visits.FirstOrDefault(v => appointment
                ? v.AppointmentId == bookingId : v.Id == bookingId && v.ClassId.HasValue);
            if (visit == null || IsCancelled(visit))
                throw new StudioException(404, "Booking not found.");

            var (outcome, claim) = await TakeClaimAsync(cancelKey, kind, userName, async (pending, cc) =>
            {
                var s = await SettleAsync(st => IsStillBookedAsync(clientId, bookingId, appointment, today, st), cc);
                if (s.Ok && s.Value == false)
                {
                    await CompleteClaimAsync(cancelKey, "Cancelled", bookingId, null, cc);
                    return true;
                }
                return false;
            }, c);
            if (outcome == ClaimOutcome.Booked) return done; // nothing more to do: it is cancelled
            if (outcome == ClaimOutcome.InProgress)
                throw new StudioException(409, "This cancellation is already in progress; please try again in a moment.");

            try
            {
                if (appointment)
                {
                    await _gateway.CallAsync((auth, cc) => _gateway.Client.AppointmentApi.UpdateAppointment(
                        new UpdateAppointmentOperationRequest
                        {
                            SiteId = SiteId, Authorization = auth,
                            Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false, Test = false }
                        }, MindbodyGateway.WriteOptions, cc), c);
                }
                else
                {
                    await _gateway.CallAsync((auth, cc) => _gateway.Client.ClassApi.RemoveClientFromClass(
                        new RemoveClientFromClassOperationRequest
                        {
                            SiteId = SiteId, Authorization = auth,
                            Body = new RemoveClientFromClassRequest
                            {
                                ClassId = visit.ClassId!.Value, ClientId = clientId, SendEmail = false, Test = false
                            }
                        }, MindbodyGateway.WriteOptions, cc), c);
                }
            }
            catch (MindbodyRefusalException)
            {
                // REMEDY: already cancelled / no longer there (a resend): re-read the booking
                if (await IsStillBookedAsync(clientId, bookingId, appointment, today, c) == false)
                {
                    await CompleteClaimAsync(cancelKey, "Cancelled", bookingId, null, c);
                    await MarkBookingCancelledAsync(userName, bookingId, appointment, c);
                    return done;
                }
                await ReleaseClaimAsync(cancelKey, c);
                throw;
            }
            catch (MindbodyUnavailableException)
            {
                var s = await SettleAsync(st => IsStillBookedAsync(clientId, bookingId, appointment, today, st), c);
                if (s.Ok && s.Value == false)
                {
                    await CompleteClaimAsync(cancelKey, "Cancelled", bookingId, null, c);
                    await MarkBookingCancelledAsync(userName, bookingId, appointment, c);
                    return done;
                }
                if (s.Ok) await ReleaseClaimAsync(cancelKey, c);
                throw;
            }

            await CompleteClaimAsync(cancelKey, "Cancelled", bookingId, null, c);
            await MarkBookingCancelledAsync(userName, bookingId, appointment, c);
            return done;
        }, ct);

    private async Task<bool> IsStillBookedAsync(string clientId, long bookingId, bool appointment, DateTimeOffset today, CancellationToken ct)
    {
        var visits = await ReadScheduleAsync(clientId, today.AddDays(-1), today.AddDays(366), ct);
        return visits.Any(v => (appointment ? v.AppointmentId == bookingId : v.Id == bookingId) && !IsCancelled(v));
    }

    private async Task MarkBookingCancelledAsync(string userName, long bookingId, bool appointment, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var kind = appointment ? "appointment" : "class";
        var user = userName.ToLowerInvariant();
        var rows = await _db.StudioClaims.Where(x => x.Kind == kind && x.Owner == userName && x.BookingId == bookingId).ToListAsync(ct);
        foreach (var row in rows.Where(r => r.Key.StartsWith(kind + "|" + user + "|", StringComparison.Ordinal)))
        {
            row.Status = "Cancelled";
            row.UpdatedUtc = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
    }
}
