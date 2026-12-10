using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using Req = MindbodyPublicApi;
using M = MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: every Mindbody call goes through <see cref="MindbodyGateway"/>.</summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int ClassChunkDays = 7;
    private const int MaxSlotItems = 20000;
    private const int ClassLookupDays = 400;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SiteTtl = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _mb;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, Converge converge, UserManager<ApplicationUser> users,
        IMemoryCache cache, ILogger<StudioService> logger)
    {
        _mb = mb;
        _converge = converge;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    // ------------------------------------------------------------------ time

    private sealed record Site(TimeZoneInfo Zone)
    {
        public DateTime NowLocal => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime;
        public DateOnly Today => DateOnly.FromDateTime(NowLocal);

        /// <summary>A site wall-clock time as an instant with the site's offset on that date.</summary>
        public DateTimeOffset At(DateTime wall)
        {
            wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
            return new DateTimeOffset(wall, Zone.GetUtcOffset(wall));
        }
    }

    /// <summary>
    /// The API sends site-local times with no offset and the SDK labels them with the host's zone: only the wall
    /// clock digits are meaningful.
    /// </summary>
    private static DateTime Wall(DateTimeOffset v) => DateTime.SpecifyKind(v.DateTime, DateTimeKind.Unspecified);

    /// <summary>
    /// A calendar day of the studio as a request value. The API reads the instant in the studio's time zone and
    /// compares the date part only, so the instant is the studio's noon of that day: no zone shifts it to another date.
    /// </summary>
    private static DateTimeOffset DateParam(Site site, DateOnly d) => site.At(d.ToDateTime(new TimeOnly(12, 0)));

    private async Task<Site> GetSite(CancellationToken ct)
    {
        if (_cache.TryGetValue<Site>("studio-site", out var cached) && cached != null) return cached;
        var site = await _mb.Read(async c =>
        {
            // this operation is answered for anonymous callers only: a staff token is refused for it
            var res = await _mb.Client().SiteApi.GetSites(new Req.Requests.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = new[] { int.Parse(c.SiteId, CultureInfo.InvariantCulture) },
            }, new RequestOptions { Headers = new[] { new HeaderParam("authorization", null) } }, c.Ct);
            return res.Sites?.FirstOrDefault(s => s.Id == int.Parse(c.SiteId, CultureInfo.InvariantCulture)) ?? res.Sites?.FirstOrDefault();
        }, ct);
        if (site?.TimeZone is not { Length: > 0 } tzId)
            throw new StudioException(503, "The studio system is not available right now.", true);
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(tzId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Unknown studio time zone {Zone}", tzId);
            throw new StudioException(503, "The studio system is not available right now.", true, ex);
        }
        var result = new Site(zone);
        _cache.Set("studio-site", result, SiteTtl);
        return result;
    }

    private static CancellationTokenSource Deadline(CancellationToken requestAborted, bool write)
    {
        // a read stops when the caller hangs up; a write the provider may be carrying out must not be cut by it
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static DateOnly ParseDate(string? s, string name, DateOnly fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        if (DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    // ------------------------------------------------------------------ paging

    private static async Task<(List<T> Items, bool Complete, int? Total)> ReadAll<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken budget)
    {
        var all = new List<T>();
        int? total = null;
        for (var i = 0; i < MaxPages; i++)
        {
            if (budget.IsCancellationRequested) return (all, false, total);
            try
            {
                var (items, t) = await page(all.Count);
                total = t ?? total;
                if (items == null || items.Count == 0) return (all, true, total);
                all.AddRange(items);
                if (total != null && all.Count >= total) return (all, true, total);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                return (all, false, total);
            }
        }
        return (all, false, total);
    }

    // ------------------------------------------------------------------ classes

    private static bool IsOffered(M.Class c, DateTime nowLocal, bool admin)
    {
        if (c.IsCanceled == true || c.StartDateTime == null || c.EndDateTime == null) return false;
        if (Wall(c.EndDateTime.Value) <= nowLocal) return false;
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) return false;
        if (admin) return true;
        if (c.Active != true || c.IsAvailable == false) return false;
        if (c.WebCapacity is { } wc && (wc <= 0 || c.WebBooked >= wc)) return false;
        return true;
    }

    public async Task<StudioClassListResponse> ListClasses(string? from, string? to, Guid correlationId, CancellationToken requestAborted)
    {
        using var cts = Deadline(requestAborted, false);
        var site = await GetSite(cts.Token);
        var start = ParseDate(from, "from", site.Today);
        var end = ParseDate(to, "to", start.AddDays(7));
        if (string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to)) start = site.Today;
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var response = new StudioClassListResponse(correlationId);
        var seen = new HashSet<int>();
        var now = site.NowLocal;
        var covered = start.AddDays(-1);
        for (var day = start; day <= end; day = day.AddDays(ClassChunkDays))
        {
            var chunkEnd = day.AddDays(ClassChunkDays - 1) < end ? day.AddDays(ClassChunkDays - 1) : end;
            var d0 = day;
            var (items, complete, _) = await ReadAll<M.Class>(offset => _mb.Read(async c =>
            {
                var r = await _mb.Client().ClassApi.GetClasses(new Req.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = c.SiteId,
                    Authorization = c.Authorization,
                    RequestStartDateTime = DateParam(site, d0),
                    RequestEndDateTime = DateParam(site, chunkEnd),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, c.Options, c.Ct);
                return ((IReadOnlyList<M.Class>?)r.Classes, r.PaginationResponse?.TotalResults);
            }, cts.Token), cts.Token);

            foreach (var c in items.Where(c => IsOffered(c, now, false)))
            {
                if (c.Id is not { } id || !seen.Add(id)) continue;
                response.Classes.Add(ToDto(c, site));
            }
            if (!complete)
            {
                response.IsComplete = false;
                break;
            }
            covered = chunkEnd;
        }
        response.Classes = response.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.ClassId).ToList();
        if (response.IsComplete) covered = end;
        response.CoveredThrough = covered >= start ? covered.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        return response;
    }

    private static StudioClassDto ToDto(M.Class c, Site site)
    {
        int? left = null;
        if (c.MaxCapacity != null && c.TotalBooked != null) left = c.MaxCapacity - c.TotalBooked;
        if (c.WebCapacity != null && c.WebBooked != null)
            left = left == null ? c.WebCapacity - c.WebBooked : Math.Min(left.Value, c.WebCapacity.Value - c.WebBooked.Value);
        return new StudioClassDto
        {
            ClassId = c.Id!.Value,
            Name = c.ClassDescription?.Name,
            StartTime = site.At(Wall(c.StartDateTime!.Value)),
            EndTime = site.At(Wall(c.EndDateTime!.Value)),
            LocationId = c.Location?.Id,
            StaffId = c.Staff?.Id,
            StaffName = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = left is { } l ? Math.Max(0, l) : null,
        };
    }

    /// <summary>Reads one class by id from the timetable (a lookup without dates only covers today).</summary>
    private async Task<M.Class?> FindClass(int classId, Site site, CancellationToken ct)
    {
        var r = await _mb.Read(c => _mb.Client().ClassApi.GetClasses(new Req.Requests.ClassApi.GetClassesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = DateParam(site, site.Today.AddDays(-1)),
            RequestEndDateTime = DateParam(site, site.Today.AddDays(ClassLookupDays)),
            RequestLimit = 10,
        }, c.Options, c.Ct), ct);
        return r.Classes?.FirstOrDefault(x => x.Id == classId);
    }

    // ------------------------------------------------------------------ session types and slots

    private async Task<List<M.SessionType>> OnlineSessionTypes(CancellationToken ct)
    {
        var (items, complete, _) = await ReadAll<M.SessionType>(offset => _mb.Read(async c =>
        {
            var r = await _mb.Client().SiteApi.GetSessionTypes(new Req.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct);
            return ((IReadOnlyList<M.SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct), ct);
        if (!complete) throw new StudioException(503, "The studio system is not available right now.", true);
        return items;
    }

    private async Task<M.SessionType> RequireBookableSessionType(int sessionTypeId, CancellationToken ct)
    {
        var st = (await OnlineSessionTypes(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (st == null) throw StudioException.NotFound($"There is no session type {sessionTypeId} that can be booked online.");
        if (st.ResourceRequired == true)
            throw StudioException.Conflict("That session type needs a resource and cannot be booked from the app.");
        if (st.DefaultTimeLength is not > 0)
            throw StudioException.Conflict("That session type has no length and cannot be booked from the app.");
        return st;
    }

    private async Task<List<TimeOnly>> StartGrid(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.Read(c => _mb.Client().AppointmentApi.GetActiveSessionTimes(
            new Req.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, c.Options, c.Ct), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? Array.Empty<string>();
        var times = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw new StudioException(502, "The studio system gave an answer that could not be processed.", true);
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<StudioSlotListResponse> ListSlots(int? sessionTypeId, string? from, string? to, Guid correlationId, CancellationToken requestAborted)
    {
        if (sessionTypeId is not > 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            throw StudioException.BadRequest("'from' and 'to' are required dates such as 2026-12-31.");
        using var cts = Deadline(requestAborted, false);
        var start = ParseDate(from, "from", default);
        var end = ParseDate(to, "to", default);
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var site = await GetSite(cts.Token);
        var st = await RequireBookableSessionType(sessionTypeId.Value, cts.Token);
        var grid = await StartGrid(sessionTypeId.Value, cts.Token);
        var minutes = st.DefaultTimeLength!.Value;

        var response = new StudioSlotListResponse(correlationId) { SessionTypeId = sessionTypeId.Value, SessionTypeName = st.Name };
        var now = site.NowLocal;
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            if (grid.Count > 0 && response.Slots.Count + grid.Count > MaxSlotItems && response.Slots.Count > 0)
            {
                response.IsComplete = false;
                response.CoveredThrough = day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return response;
            }
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(t);
                if (wall <= now) continue;
                response.Slots.Add(new StudioSlotDto { StartTime = site.At(wall), EndTime = site.At(wall.AddMinutes(minutes)) });
            }
        }
        response.CoveredThrough = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return response;
    }

    // ------------------------------------------------------------------ clients

    private static string ClientKey(ApplicationUser user)
    {
        // the user name is unique and is what the JWT carries: the same shopper always maps to the same studio client
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes((user.UserName ?? user.Id).Trim().ToUpperInvariant()));
        return "es" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private async Task<ApplicationUser> RequireUser(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        if (user == null) throw new StudioException(401, "The signed-in user could not be found.");
        return user;
    }

    private async Task<M.ClientWithSuspensionInfo?> FindClient(string key, CancellationToken ct)
    {
        var r = await _mb.Read(c => _mb.Client().ClientApi.GetClients(new Req.Requests.ClientApi.GetClientsOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestClientIDs = new[] { key },
            RequestIncludeInactive = true,
            RequestLimit = 10,
        }, c.Options, c.Ct), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, key, StringComparison.Ordinal));
    }

    /// <summary>The studio client of this shopper, created once (from their eShop identity) when it does not exist.</summary>
    private async Task<string> EnsureClient(ApplicationUser user, NewClientDetails? details, CancellationToken ct)
    {
        var key = ClientKey(user);
        M.ClientWithSuspensionInfo client;
        try
        {
            client = await EnsureClientCore(user, details, key, ct);
        }
        catch (StudioException ex) when (ex.StatusCode == 422 && ex.FromProvider
                                         && ex.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
        {
            // someone else's record already carries this name and email: never adopted for this shopper
            throw StudioException.Conflict("The studio already has a different client with this name and email. Please speak to the front desk.");
        }
        return client.Id!;
    }

    private Task<M.ClientWithSuspensionInfo> EnsureClientCore(ApplicationUser user, NewClientDetails? details, string key, CancellationToken ct)
    {
        return _converge.Once<M.ClientWithSuspensionInfo>("client:" + key,
            c => FindClient(key, c),
            async c =>
            {
                var req = await ValidateNewClient(user, key, details, c);
                var res = await _mb.Write(ctx => _mb.Client().ClientApi.AddClient(new Req.Requests.ClientApi.AddClientOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Authorization,
                    Body = req,
                }, ctx.Options, ctx.Ct), c);
                // PartialSuccess means the client exists and only a sub-step failed: never call AddClient again
                return await FindClient(key, c)
                       ?? throw new StudioException(503, "The studio system is not available right now.", true);
            }, ct);
    }

    private async Task<M.AddClientRequest> ValidateNewClient(ApplicationUser user, string key, NewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d == null) d = new NewClientDetails();
        void Need(string? v, string n) { if (string.IsNullOrWhiteSpace(v)) missing.Add(n); }
        Need(d.FirstName, "firstName");
        Need(d.LastName, "lastName");
        if (d.HomeLocationId is not > 0) missing.Add("homeLocationId");
        Need(d.Address, "address");
        Need(d.City, "city");
        Need(d.State, "state");
        Need(d.PostalCode, "postalCode");
        if (d.BirthDate == null) missing.Add("birthDate");
        Need(d.MobilePhone, "mobilePhone");
        Need(d.ReferralSource, "referralSource");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking with the studio, so these details are needed too: " + string.Join(", ", missing) + ".");

        var (locations, locComplete, _) = await ReadAll<M.Location>(offset => _mb.Read(async c =>
        {
            var r = await _mb.Client().SiteApi.GetLocations(new Req.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct);
            return ((IReadOnlyList<M.Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }, ct), ct);
        if (!locComplete) throw new StudioException(503, "The studio system is not available right now.", true);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw StudioException.BadRequest($"'homeLocationId' {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.Read(c => _mb.Client().ClientApi.GetClientReferralTypes(
            new Req.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = c.SiteId, Authorization = c.Authorization },
            c.Options, c.Ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(x => string.Equals(x, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw StudioException.BadRequest("'referralSource' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? Array.Empty<string>()) + ".");

        return new M.AddClientRequest
        {
            NewId = key,
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email,
            MobilePhone = d.MobilePhone!.Trim(),
            AddressLine1 = d.Address!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = (await GetSite(ct)).At(d.BirthDate!.Value.Date.AddHours(12)),  // a date: noon so no zone moves it to another day
            ReferredBy = referral,
            HomeLocation = new M.Location { Id = d.HomeLocationId },
        };
    }

    // ------------------------------------------------------------------ class bookings

    private static string ClassBookingId(int classId, long visitId, DateOnly day) =>
        string.Create(CultureInfo.InvariantCulture, $"c-{classId}-{visitId}-{day:yyyyMMdd}");

    private static (int ClassId, long VisitId, DateOnly Day) ParseClassBookingId(string id)
    {
        var p = id.Split('-');
        if (p.Length == 4 && p[0] == "c" && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var cid)
            && long.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var vid)
            && DateOnly.TryParseExact(p[3], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return (cid, vid, d);
        throw StudioException.NotFound("There is no such class booking.");
    }

    private static bool IsActiveVisit(M.Visit v) =>
        v.Action?.ToString() is not ("Removed" or "Failed")
        && v.AppointmentStatus?.ToString() is not ("Cancelled" or "LateCancelled")
        && v.LateCancelled != true;

    private async Task<M.Visit?> FindVisit(Site site, string clientId, int classId, DateOnly day, CancellationToken ct)
    {
        var (visits, complete, _) = await ReadAll<M.Visit>(offset => _mb.Read(async c =>
        {
            var r = await _mb.Client().ClientApi.GetClientVisits(new Req.Requests.ClientApi.GetClientVisitsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestClientId = clientId,
                RequestStartDate = DateParam(site, day),
                RequestEndDate = DateParam(site, day),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct);
            return ((IReadOnlyList<M.Visit>?)r.Visits, r.PaginationResponse?.TotalResults);
        }, ct), ct);
        var hit = visits.FirstOrDefault(v => v.ClassId == classId && IsActiveVisit(v));
        // not finding it among unread pages is not the same as it not being there
        if (hit == null && !complete) throw new StudioException(503, "The studio system is not available right now.", true);
        return hit;
    }

    private StudioBookingDto ClassBooking(M.Visit v, int classId, DateOnly day, Site site) => new()
    {
        BookingId = ClassBookingId(classId, v.Id ?? 0, day),
        Kind = "class",
        ClassId = classId,
        StartTime = v.StartDateTime is { } s ? site.At(Wall(s)) : null,
        EndTime = v.EndDateTime is { } e ? site.At(Wall(e)) : null,
        LocationId = v.LocationId,
        StaffId = v.StaffId,
    };

    public async Task<StudioBookingResponse> BookClass(string? userName, int? classId, NewClientDetails details, Guid correlationId, CancellationToken requestAborted)
    {
        if (classId is not > 0) throw StudioException.BadRequest("'classId' is required.");
        var user = await RequireUser(userName);
        return await BookClassFor(user, classId.Value, details, false, correlationId);
    }

    public async Task<StudioBookingResponse> BookClassForShopper(string? shopper, int? classId, Guid correlationId, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("'shopper' is required.");
        if (classId is not > 0) throw StudioException.BadRequest("'classId' is required.");
        var user = await _users.FindByNameAsync(shopper) ?? await _users.FindByEmailAsync(shopper);
        if (user == null) throw StudioException.NotFound($"There is no shopper '{shopper}'.");
        return await BookClassFor(user, classId.Value, null, true, correlationId);
    }

    private async Task<StudioBookingResponse> BookClassFor(ApplicationUser user, int classId, NewClientDetails? details, bool admin, Guid correlationId)
    {
        // a write runs on its own budget: a caller that hangs up must not cut it once it is under way
        using var cts = Deadline(CancellationToken.None, true);
        var ct = cts.Token;
        var site = await GetSite(ct);

        string clientId;
        if (admin)
        {
            var key = ClientKey(user);
            var existing = await FindClient(key, ct);
            if (existing == null)
                throw StudioException.Conflict("That shopper has not booked with the studio yet, so there is no studio client to book. They need to make their first booking in the app.");
            clientId = existing.Id!;
        }
        else
        {
            clientId = await EnsureClient(user, details, ct);
        }

        var klass = await FindClass(classId, site, ct);
        var day = klass?.StartDateTime is { } sd ? DateOnly.FromDateTime(Wall(sd)) : (DateOnly?)null;

        if (klass == null || day == null)
        {
            // it may be a class already left behind that the caller is booked into: that is a repeat, not an error
            throw StudioException.NotFound($"There is no class {classId} in the timetable.");
        }

        var booking = await _converge.Once<StudioBookingDto>($"class:{clientId}:{classId}",
            async c =>
            {
                var v = await FindVisit(site, clientId, classId, day.Value, c);
                return v == null ? null : ClassBooking(v, classId, day.Value, site);
            },
            async c =>
            {
                if (!IsOffered(klass, site.NowLocal, admin))
                    throw StudioException.Conflict(klass.IsCanceled == true
                        ? "That class has been cancelled."
                        : "That class is not open for booking (it is full, over, or not offered online).");
                var res = await _mb.Write(ctx => _mb.Client().ClassApi.AddClientToClass(new Req.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Authorization,
                    Body = new M.AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        SendEmail = false,
                        Waitlist = false,
                        BookAsDropIn = true,
                    },
                }, ctx.Options, ctx.Ct), c);
                var visit = res.Visit ?? throw new StudioException(502, "The studio system gave an answer that could not be processed.", true);
                if (visit.WaitlistEntryId != null)
                    throw StudioException.Conflict("That class is full: you were not booked.");
                return new StudioBookingDto
                {
                    BookingId = ClassBookingId(classId, visit.Id ?? 0, day.Value),
                    Kind = "class",
                    ClassId = classId,
                    StartTime = visit.StartDateTime is { } s ? site.At(Wall(s)) : site.At(Wall(klass.StartDateTime!.Value)),
                    EndTime = visit.EndDateTime is { } e ? site.At(Wall(e)) : site.At(Wall(klass.EndDateTime!.Value)),
                    LocationId = visit.LocationId ?? klass.Location?.Id,
                    StaffId = visit.StaffId ?? klass.Staff?.Id,
                };
            }, ct);
        return new StudioBookingResponse(correlationId) { Booking = booking };
    }

    public async Task<StudioCancelResponse> CancelClassBooking(string? userName, string bookingId, Guid correlationId, CancellationToken requestAborted)
    {
        var (classId, _, day) = ParseClassBookingId(bookingId);
        var user = await RequireUser(userName);
        using var cts = Deadline(CancellationToken.None, true);
        var ct = cts.Token;
        var site = await GetSite(ct);
        var result = new StudioCancelResponse(correlationId) { BookingId = bookingId };

        // no studio client means nothing of theirs to cancel: the end state is already reached
        var client = await FindClient(ClientKey(user), ct);
        if (client == null) return result;
        var clientId = client.Id!;

        var visit = await FindVisit(site, clientId, classId, day, ct);
        if (visit == null) return result;

        await _converge.Once<object>($"class-cancel:{clientId}:{classId}",
            async c => await FindVisit(site, clientId, classId, day, c) == null ? new object() : null,
            async c =>
            {
                await _mb.Write(ctx => _mb.Client().ClassApi.RemoveClientFromClass(new Req.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Authorization,
                    Body = new M.RemoveClientFromClassRequest
                    {
                        ClassId = classId,
                        ClientId = clientId,
                        VisitId = visit.Id is { } vid && vid <= int.MaxValue ? (int)vid : null,
                        SendEmail = false,
                    },
                }, ctx.Options, ctx.Ct), c);
                return new object();
            }, ct);
        return result;
    }

    // ------------------------------------------------------------------ appointment bookings

    private static string AppointmentBookingId(long id, DateOnly day) =>
        string.Create(CultureInfo.InvariantCulture, $"a-{id}-{day:yyyyMMdd}");

    private static (long Id, DateOnly Day) ParseAppointmentBookingId(string id)
    {
        var p = id.Split('-');
        if (p.Length == 3 && p[0] == "a" && long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var aid)
            && DateOnly.TryParseExact(p[2], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return (aid, d);
        throw StudioException.NotFound("There is no such appointment booking.");
    }

    private static bool IsActiveAppointment(M.Appointment a) =>
        a.Status?.ToString() is not ("Cancelled" or "LateCancelled");

    private async Task<List<M.Appointment>> ClientAppointments(Site site, string clientId, DateOnly day, CancellationToken ct)
    {
        var (list, complete, _) = await ReadAll<M.Appointment>(offset => _mb.Read(async c =>
        {
            var r = await _mb.Client().AppointmentApi.GetStaffAppointments(new Req.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestClientId = clientId,
                RequestStartDate = DateParam(site, day),
                RequestEndDate = DateParam(site, day),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct);
            return ((IReadOnlyList<M.Appointment>?)r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct), ct);
        if (!complete) throw new StudioException(503, "The studio system is not available right now.", true);
        return list;
    }

    private static string AppointmentKey(string clientId, int sessionTypeId, DateTime startWall) =>
        string.Create(CultureInfo.InvariantCulture, $"es-{clientId}-{sessionTypeId}-{startWall:yyyyMMddHHmm}");

    private static StudioBookingDto AppointmentBooking(M.Appointment a, Site site, DateOnly day) => new()
    {
        BookingId = AppointmentBookingId(a.Id ?? 0, day),
        Kind = "appointment",
        SessionTypeId = a.SessionTypeId,
        StartTime = a.StartDateTime is { } s ? site.At(Wall(s)) : null,
        EndTime = a.EndDateTime is { } e ? site.At(Wall(e)) : null,
        LocationId = a.LocationId,
        StaffId = a.StaffId,
    };

    public async Task<StudioBookingResponse> BookAppointment(string? userName, int? sessionTypeId, DateTimeOffset? startTime,
        int? locationId, long? staffId, NewClientDetails details, Guid correlationId, CancellationToken requestAborted)
    {
        if (sessionTypeId is not > 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (startTime == null) throw StudioException.BadRequest("'startTime' is required (an ISO-8601 date-time with its UTC offset).");
        var user = await RequireUser(userName);

        using var cts = Deadline(CancellationToken.None, true);
        var ct = cts.Token;
        var site = await GetSite(ct);
        var startWall = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(startTime.Value, site.Zone).DateTime, DateTimeKind.Unspecified);
        startWall = new DateTime(startWall.Year, startWall.Month, startWall.Day, startWall.Hour, startWall.Minute, 0, DateTimeKind.Unspecified);
        var day = DateOnly.FromDateTime(startWall);
        var sid = sessionTypeId.Value;

        var clientId = await EnsureClient(user, details, ct);
        var key = AppointmentKey(clientId, sid, startWall);

        var booking = await _converge.Once<StudioBookingDto>("appt:" + key,
            async c =>
            {
                var hit = (await ClientAppointments(site, clientId, day, c)).FirstOrDefault(a => IsActiveAppointment(a)
                    && (a.PartnerExternalId == key
                        || (a.SessionTypeId == sid && a.StartDateTime is { } s && Wall(s) == startWall)));
                return hit == null ? null : AppointmentBooking(hit, site, day);
            },
            async c =>
            {
                var st = await RequireBookableSessionType(sid, c);
                var minutes = st.DefaultTimeLength!.Value;
                if (startWall <= site.NowLocal) throw StudioException.Conflict("That time has already passed.");
                var grid = await StartGrid(sid, c);
                if (!grid.Contains(TimeOnly.FromDateTime(startWall)))
                    throw StudioException.Conflict("Sessions of that type cannot start at that time.");

                var endWall = startWall.AddMinutes(minutes);
                var (avail, complete, _) = await ReadAll<M.Availability>(offset => _mb.Read(async ctx =>
                {
                    var r = await _mb.Client().AppointmentApi.GetBookableItems(new Req.Requests.AppointmentApi.GetBookableItemsOperationRequest
                    {
                        SiteId = ctx.SiteId,
                        Authorization = ctx.Authorization,
                        RequestSessionTypeIds = new[] { sid },
                        RequestStartDate = DateParam(site, day),
                        RequestEndDate = DateParam(site, day),
                        RequestLocationIds = locationId is { } l ? new[] { l } : null,
                        RequestStaffIds = staffId is { } sf ? new[] { sf } : null,
                        RequestLimit = PageSize,
                        RequestOffset = offset,
                    }, ctx.Options, ctx.Ct);
                    return ((IReadOnlyList<M.Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
                }, c), c);
                var slot = avail.FirstOrDefault(a => a.Staff?.Id != null && a.StartDateTime != null && a.EndDateTime != null
                    && a.IsMasked != true
                    && a.SessionType?.Id == sid
                    && Wall(a.StartDateTime.Value) <= startWall
                    && startWall <= Wall(a.BookableEndDateTime ?? a.EndDateTime.Value)
                    && endWall <= Wall(a.EndDateTime.Value));
                if (slot == null)
                {
                    if (!complete) throw new StudioException(503, "The studio system is not available right now.", true);
                    throw StudioException.Conflict("No trainer is free for that session at that time.");
                }

                var res = await _mb.Write(ctx => _mb.Client().AppointmentApi.AddAppointment(new Req.Requests.AppointmentApi.AddAppointmentOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Authorization,
                    Body = new M.AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = slot.Location?.Id ?? locationId ?? throw StudioException.Conflict("That session has no location."),
                        SessionTypeId = sid,
                        StaffId = slot.Staff!.Id,
                        // this operation reads the digits as the studio's wall clock and ignores the offset
                        StartDateTime = new DateTimeOffset(startWall, TimeSpan.Zero),
                        EndDateTime = new DateTimeOffset(endWall, TimeSpan.Zero),
                        PartnerExternalId = key,
                        SendEmail = false,
                    },
                }, ctx.Options, ctx.Ct), c);
                var appt = res.Appointment ?? throw new StudioException(502, "The studio system gave an answer that could not be processed.", true);
                return new StudioBookingDto
                {
                    BookingId = AppointmentBookingId(appt.Id ?? 0, day),
                    Kind = "appointment",
                    SessionTypeId = sid,
                    StartTime = site.At(startWall),
                    EndTime = site.At(endWall),
                    LocationId = appt.LocationId ?? slot.Location?.Id,
                    StaffId = appt.StaffId ?? slot.Staff!.Id,
                };
            }, ct);
        return new StudioBookingResponse(correlationId) { Booking = booking };
    }

    public async Task<StudioCancelResponse> CancelAppointmentBooking(string? userName, string bookingId, Guid correlationId, CancellationToken requestAborted)
    {
        var (appointmentId, day) = ParseAppointmentBookingId(bookingId);
        var user = await RequireUser(userName);
        using var cts = Deadline(CancellationToken.None, true);
        var ct = cts.Token;
        var site = await GetSite(ct);
        var result = new StudioCancelResponse(correlationId) { BookingId = bookingId };

        var client = await FindClient(ClientKey(user), ct);
        if (client == null) return result;
        var clientId = client.Id!;

        // only the caller's own appointments are ever looked at
        var mine = (await ClientAppointments(site, clientId, day, ct)).FirstOrDefault(a => a.Id == appointmentId);
        if (mine == null || !IsActiveAppointment(mine)) return result;

        await _converge.Once<object>($"appt-cancel:{clientId}:{appointmentId}",
            async c =>
            {
                var a = (await ClientAppointments(site, clientId, day, c)).FirstOrDefault(x => x.Id == appointmentId);
                return a == null || !IsActiveAppointment(a) ? new object() : null;
            },
            async c =>
            {
                await _mb.Write(ctx => _mb.Client().AppointmentApi.UpdateAppointment(new Req.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Authorization,
                    Body = new M.UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
                }, ctx.Options, ctx.Ct), c);
                return new object();
            }, ct);
        return result;
    }

    // ------------------------------------------------------------------ trainers

    public async Task<StudioTrainerListResponse> ListTrainers(Guid correlationId, CancellationToken requestAborted)
    {
        using var cts = Deadline(requestAborted, false);
        var (staff, complete, total) = await ReadAll<M.Staff>(offset => _mb.Read(async c =>
        {
            var r = await _mb.Client().StaffApi.GetStaff(new Req.Requests.StaffApi.GetStaffOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct);
            return ((IReadOnlyList<M.Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, cts.Token), cts.Token);

        static string? D(DateTimeOffset? v) => v is { } x ? Wall(x).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        return new StudioTrainerListResponse(correlationId)
        {
            IsComplete = complete,
            TotalResults = total,
            Trainers = staff.Select(s => new StudioTrainerDto
            {
                Id = s.Id,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Active = s.Active,
                IsMale = s.IsMale,
                AppointmentInstructor = s.AppointmentInstructor,
                ClassTeacher = s.ClassTeacher,
                EmploymentStart = D(s.EmploymentStart),
                EmploymentEnd = D(s.EmploymentEnd),
            }).ToList(),
        };
    }
}
