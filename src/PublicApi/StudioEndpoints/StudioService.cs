using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// All studio logic on top of the Mindbody SDK: reads, client creation, bookings and cancellations.
/// </summary>
public class StudioService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const int MaxClassRangeDays = 92;
    private const int MaxSlotRangeDays = 366;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioService> _logger;

    // Striped locks: identical requests from one shopper (a mobile retry) are serialised so the second one
    // finds the first one's result at the studio and returns it instead of booking twice.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private TimeZoneInfo? _siteZone;
    private DateTimeOffset _siteZoneLoaded;

    public StudioService(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodyOptions> options,
        IMemoryCache cache, ILogger<StudioService> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    private string SiteId => _options.CurrentValue.SiteId!;

    // ------------------------------------------------------------------ infrastructure

    /// <summary>Runs one studio request inside the total time budget.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MindbodyServiceCollectionExtensions.RequestBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time.");
        }
    }

    private async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool withToken = true)
    {
        var token = withToken ? await _tokens.GetAsync(ct) : "";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(token, ct);
            }
            catch (ApiException<RawError> ex) when (withToken && attempt == 0 && (int)ex.StatusCode == 401)
            {
                // the staff token was rejected (revoked / expired early): get a fresh one and send once more
                _tokens.Invalidate(token);
                token = await _tokens.GetAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex);
            }
        }
    }

    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                var status = (int)api.StatusCode;
                var reason = ReadReason(api.Error);
                _logger.LogWarning("Mindbody refused {Method} {Uri}: HTTP {Status} {Reason}", api.Method, api.RequestUri?.AbsolutePath, status, reason);
                if (status is 401 or 403) return new StudioException(502, "The studio system refused the studio account.", ex);
                if (status == 429) return new StudioException(503, "The studio system is busy, try again shortly.", ex);
                if (status >= 500) return new StudioException(502, "The studio system failed to process the request.", ex);
                if (status == 404) return new StudioException(404, reason, ex);
                if (status == 409) return new StudioException(409, reason, ex);
                return new StudioException(422, reason, ex);
            case ApiException api:
                _logger.LogError(ex, "Unreadable Mindbody response (HTTP {Status})", (int)api.StatusCode);
                // a 2xx whose body cannot be read: the call may well have taken effect, so a write settles it by re-reading
                return new StudioException(502, "The studio system returned a response that could not be processed.", ex)
                {
                    OutcomeUnknown = (int)api.StatusCode is >= 200 and < 300
                };
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time.", ex) { OutcomeUnknown = true };
            case SdkConnectionException:
                return new StudioException(502, "The studio system is unreachable.", ex) { OutcomeUnknown = true };
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API key missing or unusable");
                return new StudioException(502, "The studio system is not configured correctly.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio system failed to process the request.", ex);
        }
    }

    private static string ReadReason(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("Message", out var msg) && msg.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(msg.GetString()))
            {
                return msg.GetString()!;
            }
        }
        catch (Exception)
        {
            // body was not the documented error shape
        }
        return "The studio system refused the request.";
    }

    /// <summary>
    /// A write whose connection failed (or whose budget ran out) may still have landed: settle it by re-reading
    /// the studio's state before answering.
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> write, Func<CancellationToken, Task<T?>> settle, CancellationToken ct, string notDoneMessage = "nothing was booked, please try again.")
        where T : class
    {
        try
        {
            return await write(ct);
        }
        catch (Exception ex) when (ex is StudioException { OutcomeUnknown: true } || ex is OperationCanceledException)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            T? found;
            try
            {
                found = await settle(cts.Token);
            }
            catch (Exception settleEx)
            {
                _logger.LogError(settleEx, "Could not settle the outcome of a studio write");
                throw new StudioException(504, "The studio system did not answer in time and the outcome could not be confirmed; check your bookings before trying again.", ex);
            }
            if (found != null)
            {
                _logger.LogInformation("Studio write outcome settled by re-read: it had succeeded");
                return found;
            }
            throw new StudioException(504, "The studio system did not answer in time; " + notDoneMessage, ex);
        }
    }

    private async Task<T> WithLock<T>(string key, CancellationToken ct, Func<Task<T>> action)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<T>> PageAll<T>(Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(all.Count, ct);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            if (count == 0 || (total != null ? all.Count >= total.Value : count < PageSize)) return all;
        }
        throw new StudioException(502, "The studio returned more results than can be listed.");
    }

    // ------------------------------------------------------------------ time

    private async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_siteZone != null && DateTimeOffset.UtcNow - _siteZoneLoaded < TimeSpan.FromHours(6)) return _siteZone;

        var response = await CallAsync((token, c) => _client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(SiteId, CultureInfo.InvariantCulture)],
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // GetSites is public, and a staff token is refused there; drop the (empty) authorization header the record would send
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null)],
        }, cancellationToken: c), ct, withToken: false);

        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(502, "The studio's time zone is not known.");
        }
        try
        {
            _siteZone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Studio time zone {Zone} is not available on this host", id);
            throw new StudioException(502, "The studio's time zone could not be resolved.", ex);
        }
        _siteZoneLoaded = DateTimeOffset.UtcNow;
        return _siteZone;
    }

    /// <summary>Mindbody returns studio wall-clock times with no offset; the SDK parses them with the host's offset, so take the clock reading and apply the studio's own offset.</summary>
    private static DateTimeOffset AtSite(DateTimeOffset wallClock, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(wallClock.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static DateOnly SiteToday(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>A query value whose UTC calendar date is the studio date wanted (Mindbody only compares dates).</summary>
    private static DateTimeOffset QueryDate(DateOnly date) => new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    // ------------------------------------------------------------------ 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, Guid correlationId, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var today = SiteToday(zone);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? start.AddDays(7) : today.AddDays(7));
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays) throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

        var classes = await FetchClassesAsync(start, end, null, ct);
        var now = DateTimeOffset.UtcNow;
        var response = new StudioClassListResponse(correlationId) { From = start, To = end };
        foreach (var c in classes)
        {
            if (c.IsCanceled == true || c.Active == false) continue;
            var dto = ToDto(c, zone);
            if (dto == null || dto.EndTime <= now) continue;
            response.Classes.Add(dto);
        }
        response.Classes.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return response;
    }

    private Task<List<Class>> FetchClassesAsync(DateOnly start, DateOnly end, IReadOnlyList<int>? ids, CancellationToken ct) =>
        PageAll<Class>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestStartDateTime = QueryDate(start),
                RequestEndDateTime = QueryDate(end),
                RequestClassIds = ids,
                RequestSchedulingWindow = ids == null ? true : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    private static StudioClassDto? ToDto(Class c, TimeZoneInfo zone)
    {
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) return null;
        int? left = c.MaxCapacity != null && c.TotalBooked != null ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null;
        return new StudioClassDto
        {
            Id = c.Id.Value,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = AtSite(c.StartDateTime.Value, zone),
            EndTime = AtSite(c.EndDateTime.Value, zone),
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
            MaxCapacity = c.MaxCapacity,
            SpotsLeft = left,
            IsFull = left == 0,
            IsWaitlistAvailable = c.IsWaitlistAvailable == true,
        };
    }

    // ------------------------------------------------------------------ 2. session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSlotRangeDays) throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

        var zone = await GetSiteZoneAsync(ct);
        var type = await GetAppointmentTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);

        var times = await CallAsync((token, c) => _client.AppointmentApi.GetActiveSessionTimes(new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: c), ct);

        var grid = new SortedSet<TimeOnly>();
        foreach (var s in times.SessionTypeActiveSessionTimes?.Where(x => x.SessionTypeId == sessionTypeId) ?? [])
        {
            foreach (var text in s.ActiveSessionTimes ?? [])
            {
                grid.Add(ParseGridTime(text));
            }
        }

        var response = new StudioSlotListResponse(correlationId)
        {
            SessionTypeId = sessionTypeId,
            SessionTypeName = type.Name,
            LengthMinutes = length,
        };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var local = day.ToDateTime(t);
                if (zone.IsInvalidTime(local)) continue; // does not exist on a daylight-saving jump day
                var start = new DateTimeOffset(local, zone.GetUtcOffset(local));
                response.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length) });
            }
        }
        return response;
    }

    private static TimeOnly ParseGridTime(string text)
    {
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var t)) return t;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return TimeOnly.FromDateTime(dt);
        throw new StudioException(502, "The studio returned a session time that could not be read.");
    }

    private static int SessionLength(SessionType type)
    {
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0) throw new StudioException(422, "This session type has no fixed length, so its times cannot be listed.");
        return length.Value;
    }

    private async Task<SessionType> GetAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await PageAll<SessionType>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type == null) throw new StudioException(404, $"Session type {sessionTypeId} is not offered.");
        if (type.Type != Type1.Appointment) throw new StudioException(400, $"Session type {sessionTypeId} is not a one-to-one session type.");
        return type;
    }

    // ------------------------------------------------------------------ studio client

    private static string NewIdFor(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant()));
        return "eshop" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private async Task<string?> FindClientAsync(string newId, CancellationToken ct)
    {
        var r = await CallAsync((token, c) => _client.ClientApi.GetClients(new MindbodyPublicApi.Requests.ClientApi.GetClientsOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestClientIDs = [newId],
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>The shopper's studio client, created once (with their details and home location) on first use.</summary>
    private Task<string> EnsureClientAsync(string username, StudioProfileRequest? profile, CancellationToken ct) =>
        WithLock("client:" + username.ToUpperInvariant(), ct, async () =>
        {
            var newId = NewIdFor(username);
            var existing = await FindClientAsync(newId, ct);
            if (existing != null) return existing;

            await ValidateProfileAsync(profile, ct);
            var p = profile!;
            var local = username.Contains('@') ? username.Trim() : username.Trim() + "@invalid.example";
            var first = Clean(p.FirstName) ?? local.Split('@')[0];
            var last = Clean(p.LastName) ?? "Client";
            var referral = await ResolveReferralAsync(p.Referral!, ct);

            try
            {
                var added = await WriteAsync(async c =>
                {
                    var r = await CallAsync((token, cc) => _client.ClientApi.AddClient(new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
                    {
                        SiteId = SiteId,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = first,
                            LastName = last,
                            Email = username.Contains('@') ? username.Trim() : null,
                            NewId = newId,
                            AddressLine1 = p.StreetAddress!.Trim(),
                            City = p.City!.Trim(),
                            State = p.State!.Trim(),
                            PostalCode = p.PostalCode!.Trim(),
                            BirthDate = new DateTimeOffset(p.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = p.MobilePhone!.Trim(),
                            ReferredBy = referral,
                            HomeLocation = new Location { Id = p.HomeLocationId },
                        },
                    }, cancellationToken: cc), c);
                    return r.Client?.Id ?? newId;
                }, async c => await FindClientAsync(newId, c), ct);
                _logger.LogInformation("Studio client created for a shopper");
                return added;
            }
            catch (StudioException ex) when (ex.StatusCode is 409 or 422 or 400)
            {
                // the record may exist already (earlier attempt, another instance): carry on with it
                var again = await FindClientAsync(newId, ct);
                if (again != null) return again;
                throw;
            }
        });

    private async Task ValidateProfileAsync(StudioProfileRequest? p, CancellationToken ct)
    {
        var missing = new List<string>();
        if (p?.HomeLocationId == null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(p?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p?.PostalCode)) missing.Add("postalCode");
        if (p?.DateOfBirth == null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p?.Referral)) missing.Add("referral");
        if (missing.Count > 0)
        {
            throw new StudioException(400, "This is your first booking: the studio also needs " + string.Join(", ", missing) + ".");
        }
        var dob = p!.DateOfBirth!.Value;
        if (dob > DateOnly.FromDateTime(DateTime.UtcNow) || dob.Year < 1900)
        {
            throw new StudioException(400, "dateOfBirth is not a valid date of birth.");
        }

        // the home location must be one of the studio's locations
        var locations = await PageAll<Location>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (locations.All(l => l.Id != p.HomeLocationId))
        {
            throw new StudioException(400, $"homeLocationId {p.HomeLocationId} is not one of the studio's locations.");
        }
    }

    private async Task<string> ResolveReferralAsync(string referral, CancellationToken ct)
    {
        var r = await CallAsync((token, c) => _client.ClientApi.GetClientReferralTypes(new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
        }, cancellationToken: c), ct);
        var match = r.ReferralTypes?.FirstOrDefault(x => string.Equals(x, referral.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            throw new StudioException(400, "referral must be one of: " + string.Join(", ", r.ReferralTypes ?? []) + ".");
        }
        return match;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ------------------------------------------------------------------ 3. book

    public async Task<StudioBookingResponse> BookClassAsync(string username, StudioClassBookingRequest request, bool isStaffPlacement, Guid correlationId, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var cls = await FindClassAsync(request.ClassId, zone, ct);
        if (cls.IsCanceled == true || (!isStaffPlacement && cls.Active == false)) throw new StudioException(404, $"Class {request.ClassId} is not available.");
        var dto = ToDto(cls, zone) ?? throw new StudioException(502, "The studio returned an incomplete class.");
        var now = DateTimeOffset.UtcNow;
        if (dto.EndTime <= now) throw new StudioException(409, "That class has already ended.");
        if (dto.StartTime <= now) throw new StudioException(409, "That class has already started.");
        if (dto.IsFull) throw new StudioException(409, "That class is full.");

        string clientId;
        if (isStaffPlacement)
        {
            clientId = await FindClientAsync(NewIdFor(username), ct)
                ?? throw new StudioException(422, "That shopper has no studio profile yet; they must make a first booking in the app.");
        }
        else
        {
            clientId = await EnsureClientAsync(username, request, ct);
        }

        var key = $"class:{username.ToUpperInvariant()}:{request.ClassId}";
        var visit = await WithLock(key, ct, async () =>
        {
            var existing = await FindClassVisitAsync(clientId, request.ClassId, DateOnly.FromDateTime(dto.StartTime.DateTime), ct);
            if (existing != null) return existing; // the same booking was already made

            return await WriteAsync(async c =>
            {
                var r = await CallAsync((token, cc) => _client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = request.ClassId },
                }, cancellationToken: cc), c);
                if (r.Visit?.Id != null) return new Visit { Id = r.Visit.Id, ClassId = request.ClassId, ClientId = clientId };
                return await FindClassVisitAsync(clientId, request.ClassId, DateOnly.FromDateTime(dto.StartTime.DateTime), c)
                    ?? throw new StudioException(502, "The studio did not confirm the booking.");
            }, c => FindClassVisitAsync(clientId, request.ClassId, DateOnly.FromDateTime(dto.StartTime.DateTime), c), ct);
        });

        _logger.LogInformation("Class {ClassId} booked, booking {BookingId}", request.ClassId, visit.Id);
        return new StudioBookingResponse(correlationId)
        {
            BookingId = visit.Id ?? 0,
            Kind = "class",
            Name = dto.Name,
            ClassId = dto.Id,
            StartTime = dto.StartTime,
            EndTime = dto.EndTime,
            LocationId = dto.LocationId,
        };
    }

    private async Task<Class> FindClassAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteToday(zone);
        var found = await FetchClassesAsync(today.AddDays(-1), today.AddDays(366), [classId], ct);
        return found.FirstOrDefault(c => c.Id == classId) ?? throw new StudioException(404, $"Class {classId} was not found.");
    }

    private async Task<Visit?> FindClassVisitAsync(string clientId, int classId, DateOnly classDate, CancellationToken ct)
    {
        var visits = await VisitsAsync(clientId, classDate.AddDays(-1), classDate.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
    }

    private Task<List<Visit>> VisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        PageAll<Visit>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.ClientApi.GetClientVisits(new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = QueryDate(from),
                RequestEndDate = QueryDate(to),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<StudioBookingResponse> BookAppointmentAsync(string username, StudioAppointmentBookingRequest request, Guid correlationId, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var type = await GetAppointmentTypeAsync(request.SessionTypeId, ct);
        var length = SessionLength(type);
        if (type.ResourceRequired == true) throw new StudioException(422, "This session type needs a room booked with it, which the app cannot do yet.");

        // work in studio wall-clock time from here on
        var startSite = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        var local = DateTime.SpecifyKind(startSite.DateTime, DateTimeKind.Unspecified);
        if (startSite.ToUniversalTime() <= DateTimeOffset.UtcNow) throw new StudioException(409, "That time has already passed.");
        var start = new DateTimeOffset(local, zone.GetUtcOffset(local));

        // the start must be one of the session type's start times...
        var grid = await CallAsync((token, c) => _client.AppointmentApi.GetActiveSessionTimes(new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = token,
            RequestSessionTypeIds = [request.SessionTypeId],
        }, cancellationToken: c), ct);
        var tod = TimeOnly.FromDateTime(local);
        var onGrid = grid.SessionTypeActiveSessionTimes?.Where(x => x.SessionTypeId == request.SessionTypeId)
            .SelectMany(x => x.ActiveSessionTimes ?? []).Any(t => ParseGridTime(t) == tod) ?? false;
        if (!onGrid) throw new StudioException(400, "startTime is not one of the session type's start times (see /api/studio/slots).");

        // ...and a trainer must be free then; the trainer and location come from that availability
        var date = DateOnly.FromDateTime(local);
        var items = await PageAll<Availability>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = QueryDate(date),
                RequestEndDate = QueryDate(date),
                RequestLocationIds = request.LocationId != null ? [request.LocationId.Value] : null,
                RequestStaffIds = request.TrainerId != null ? [request.TrainerId.Value] : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

        var candidates = items.Where(a =>
            a.StartDateTime != null && a.Staff?.Id != null && a.Location?.Id != null &&
            a.StartDateTime.Value.DateTime <= local &&
            local <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime).ToList();
        if (candidates.Count == 0) throw new StudioException(409, "No trainer is free at that time.");
        var slot = candidates[0];

        var clientId = await EnsureClientAsync(username, request, ct);

        var key = $"appt:{username.ToUpperInvariant()}:{request.SessionTypeId}:{start.UtcDateTime:yyyyMMddHHmm}";
        var partnerRef = "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 10).ToLowerInvariant();

        var appt = await WithLock(key, ct, async () =>
        {
            var existing = await FindAppointmentAsync(clientId, request.SessionTypeId, local, zone, ct);
            if (existing != null) return existing;

            return await WriteAsync(async c =>
            {
                // availability windows are not slot-level, so a trainer may already be taken: try the next one the studio offers
                StudioException? refusal = null;
                foreach (var option in candidates)
                {
                    slot = option;
                    try
                    {
                        var r = await CallAsync((token, cc) => _client.AppointmentApi.AddAppointment(new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
                        {
                            SiteId = SiteId,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = clientId,
                                LocationId = option.Location!.Id!.Value,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = option.Staff!.Id,
                                // Mindbody converts the sent value to UTC and reads that clock as studio time, so send the studio wall clock with a zero offset
                                StartDateTime = new DateTimeOffset(local, TimeSpan.Zero),
                                ApplyPayment = false,
                                PartnerExternalId = partnerRef,
                            },
                        }, cancellationToken: cc), c);
                        return r.Appointment ?? await FindAppointmentAsync(clientId, request.SessionTypeId, local, zone, c)
                            ?? throw new StudioException(502, "The studio did not confirm the booking.");
                    }
                    catch (StudioException ex) when (ex.StatusCode == 422 && !ex.OutcomeUnknown)
                    {
                        refusal = ex;
                    }
                }
                throw new StudioException(409, "No trainer is free at that time: " + refusal!.Message, refusal);
            }, c => FindAppointmentAsync(clientId, request.SessionTypeId, local, zone, c), ct);
        });

        _logger.LogInformation("Appointment booked, booking {BookingId}", appt.Id);
        return new StudioBookingResponse(correlationId)
        {
            BookingId = appt.Id ?? 0,
            Kind = "appointment",
            Name = type.Name,
            SessionTypeId = request.SessionTypeId,
            StartTime = start,
            EndTime = start.AddMinutes(length),
            LocationId = appt.LocationId ?? slot.Location?.Id,
            TrainerId = appt.StaffId ?? slot.Staff?.Id,
        };
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime localStart, TimeZoneInfo zone, CancellationToken ct)
    {
        var date = DateOnly.FromDateTime(localStart);
        var list = await PageAll<Appointment>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.AppointmentApi.GetStaffAppointments(new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = QueryDate(date),
                RequestEndDate = QueryDate(date),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        return list.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime != null
            && a.StartDateTime.Value.DateTime == localStart && !IsCancelled(a));
    }

    private static bool IsCancelled(Appointment a) => a.Status == Status.Cancelled || a.Status == Status.LateCancelled;

    // ------------------------------------------------------------------ 4. cancel

    public async Task<StudioCancelResponse> CancelClassBookingAsync(string username, long bookingId, Guid correlationId, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var clientId = await FindClientAsync(NewIdFor(username), ct) ?? throw new StudioException(404, "Booking not found.");
        var cacheKey = $"studio-cancelled-class:{username.ToUpperInvariant()}:{bookingId}";

        return await WithLock("cancel:class:" + bookingId, ct, async () =>
        {
            if (_cache.TryGetValue(cacheKey, out _)) return new StudioCancelResponse(correlationId) { BookingId = bookingId }; // repeated request

            var today = SiteToday(zone);
            var visits = await VisitsAsync(clientId, today.AddDays(-1), today.AddDays(366), ct);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId != null);
            if (visit == null) throw new StudioException(404, "Booking not found.");
            if (visit.LateCancelled == true) return new StudioCancelResponse(correlationId) { BookingId = bookingId };
            if (visit.StartDateTime != null && AtSite(visit.StartDateTime.Value, zone) <= DateTimeOffset.UtcNow)
            {
                throw new StudioException(409, "That class has already started.");
            }

            await WriteAsync(async c =>
            {
                await CallAsync((token, cc) => _client.ClassApi.RemoveClientFromClass(new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                    },
                }, cancellationToken: cc), c);
                return new object();
            }, async c =>
            {
                var again = await VisitsAsync(clientId, today.AddDays(-1), today.AddDays(366), c);
                return again.Any(v => v.Id == bookingId && v.LateCancelled != true) ? null : new object();
            }, ct, "the booking was not cancelled, please try again.");

            _cache.Set(cacheKey, true, TimeSpan.FromDays(2));
            _logger.LogInformation("Class booking {BookingId} cancelled", bookingId);
            return new StudioCancelResponse(correlationId) { BookingId = bookingId };
        });
    }

    public async Task<StudioCancelResponse> CancelAppointmentBookingAsync(string username, long bookingId, Guid correlationId, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var clientId = await FindClientAsync(NewIdFor(username), ct) ?? throw new StudioException(404, "Booking not found.");
        if (bookingId is <= 0 or > int.MaxValue) throw new StudioException(404, "Booking not found.");

        return await WithLock("cancel:appt:" + bookingId, ct, async () =>
        {
            async Task<Appointment?> Load(CancellationToken c)
            {
                var today = SiteToday(zone);
                var list = await CallAsync((token, cc) => _client.AppointmentApi.GetStaffAppointments(new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    RequestAppointmentIds = [(int)bookingId],
                    RequestStartDate = QueryDate(today.AddDays(-366)),
                    RequestEndDate = QueryDate(today.AddDays(366)),
                }, cancellationToken: cc), c);
                return list.Appointments?.FirstOrDefault(a => a.Id == bookingId);
            }

            var cacheKey = $"studio-cancelled-appt:{username.ToUpperInvariant()}:{bookingId}";
            var appt = await Load(ct);
            if (appt == null && _cache.TryGetValue(cacheKey, out _)) return new StudioCancelResponse(correlationId) { BookingId = bookingId }; // repeated request
            if (appt == null || !string.Equals(appt.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioException(404, "Booking not found."); // same answer for "not yours" and "not there"
            }
            if (IsCancelled(appt)) return new StudioCancelResponse(correlationId) { BookingId = bookingId }; // repeated request
            if (appt.StartDateTime != null && AtSite(appt.StartDateTime.Value, zone) <= DateTimeOffset.UtcNow)
            {
                throw new StudioException(409, "That session has already started.");
            }

            await WriteAsync(async c =>
            {
                await CallAsync((token, cc) => _client.AppointmentApi.UpdateAppointment(new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: cc), c);
                return new object();
            }, async c =>
            {
                // a cancelled appointment may drop out of the studio's list altogether
                var again = await Load(c);
                return again == null || IsCancelled(again) ? new object() : null;
            }, ct, "the booking was not cancelled, please try again.");
            _cache.Set(cacheKey, true, TimeSpan.FromDays(2));

            _logger.LogInformation("Appointment booking {BookingId} cancelled", bookingId);
            return new StudioCancelResponse(correlationId) { BookingId = bookingId };
        });
    }

    // ------------------------------------------------------------------ 5. trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var staff = await PageAll<Staff>(async (offset, c) =>
        {
            var r = await CallAsync((token, cc) => _client.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = token, // without a permitted staff token Mindbody returns masked contact details
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        var response = new StudioTrainerListResponse(correlationId);
        foreach (var s in staff)
        {
            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Active = s.Active,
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
            });
        }
        return response;
    }
}
