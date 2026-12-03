using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio features on top of Mindbody. Every list is read fresh from the studio (nothing about classes,
/// capacity or availability is cached), so an app that stays up for weeks never serves stale schedules.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxClassRangeDays = 31;
    private const int MaxSlotRangeDays = 366;
    private const int LookAheadDays = 400;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SiteZoneTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan ClientLinkTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan TombstoneTtl = TimeSpan.FromHours(6);

    private static readonly SemaphoreSlim[] UserLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MindbodyGateway _mb;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, IMemoryCache cache, ILogger<StudioService> logger, TimeProvider? time = null)
    {
        _mb = mb;
        _cache = cache;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs work inside the per-request budget. Writes are not cancelled by the caller giving up.</summary>
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestCt, bool write = false)
    {
        using var cts = write
            ? new CancellationTokenSource(Budget)
            : CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        if (!write)
        {
            cts.CancelAfter(Budget);
        }
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested || write)
        {
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not answer in time.",
                outcomeUnknown: write);
        }
    }

    private static SemaphoreSlim LockFor(string user) =>
        UserLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(user) % (uint)UserLocks.Length];

    private async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio-site-zone", out TimeZoneInfo? cached) && cached != null)
        {
            return cached;
        }

        var response = await _mb.SendAsync(token => _mb.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = int.TryParse(_mb.SiteId, out var id) ? new[] { id } : null,
        }, cancellationToken: ct), ct);

        var zoneId = response.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo? zone = null;
        if (!string.IsNullOrWhiteSpace(zoneId))
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Studio time zone {Zone} is not known on this machine", zoneId);
            }
        }

        if (zone == null)
        {
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's time zone could not be determined.");
        }

        _cache.Set("studio-site-zone", zone, SiteZoneTtl);
        return zone;
    }

    /// <summary>
    /// The studio sends class and appointment times as local wall-clock times without an offset, which the SDK
    /// reads as if they were in this server's zone. Re-attach the studio's own offset.
    /// </summary>
    private static DateTimeOffset ToSiteTime(DateTimeOffset raw, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(raw.DateTime, DateTimeKind.Unspecified);
        if (raw.Offset != TimeZoneInfo.Local.GetUtcOffset(wall))
        {
            return TimeZoneInfo.ConvertTime(raw, zone); // a real offset was sent: trust it
        }
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    private static DateTimeOffset DateOnlyParam(DateOnly d) =>
        new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private DateOnly Today(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);

    private static async Task<(List<T> Items, bool Truncated)> ReadPagesAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, info) = await fetch(offset, PageSize);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            var total = info?.TotalResults;
            var more = count > 0 && (total.HasValue ? offset < total.Value : count >= PageSize);
            if (!more) return (all, false);
        }
        return (all, true);
    }

    private static string Key(string userName) => userName.Trim().ToLowerInvariant();

    private static string RequireUser(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new StudioException(HttpStatusCode.Unauthorized, "The signed-in user could not be identified.");
        }
        return userName.Trim();
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        RunAsync(async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var today = Today(zone);
            var start = from ?? today;
            var end = to ?? (from.HasValue ? start.AddDays(7) : today.AddDays(7));
            if (end < start)
            {
                throw StudioException.BadRequest("'to' must not be before 'from'.");
            }
            if (end.DayNumber - start.DayNumber + 1 > MaxClassRangeDays)
            {
                throw StudioException.BadRequest($"The range may cover at most {MaxClassRangeDays} days.");
            }

            var (classes, truncated) = await ReadClassesAsync(start, end, null, null, true, c);
            var now = _time.GetUtcNow();
            var result = new StudioClassListResponse { From = start, To = end, Truncated = truncated };
            foreach (var cl in classes)
            {
                if (!IsOffered(cl, zone, now)) continue;
                result.Classes.Add(ToDto(cl, zone));
            }
            result.Classes = result.Classes.OrderBy(x => x.StartTime).ThenBy(x => x.Id).ToList();
            return result;
        }, ct);

    private Task<(List<Class> Items, bool Truncated)> ReadClassesAsync(DateOnly start, DateOnly end,
        IReadOnlyList<int>? classIds, string? clientId, bool shopperView, CancellationToken ct) =>
        ReadPagesAsync<Class>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestStartDateTime = DateOnlyParam(start),
                RequestEndDateTime = DateOnlyParam(end),
                RequestClassIds = classIds,
                RequestClientId = clientId,
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse);
        });

    private static int SpotsLeft(Class c) =>
        (c.WebCapacity ?? c.MaxCapacity ?? 0) - (c.WebBooked ?? c.TotalBooked ?? 0);

    /// <summary>The one definition of "a class a shopper can attend", used by the list and by booking.</summary>
    private static bool IsOffered(Class c, TimeZoneInfo zone, DateTimeOffset now) =>
        c.Id.HasValue
        && c.StartDateTime.HasValue
        && c.EndDateTime.HasValue
        && c.IsCanceled != true
        && c.Active != false
        && ToSiteTime(c.StartDateTime.Value, zone) > now
        && SpotsLeft(c) > 0;

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = ToSiteTime(c.StartDateTime!.Value, zone),
        EndTime = ToSiteTime(c.EndDateTime!.Value, zone),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = Math.Max(0, SpotsLeft(c)),
    };

    // ------------------------------------------------------------------ 2. session times

    public Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) =>
        RunAsync(async c =>
        {
            if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
            if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
            {
                throw StudioException.BadRequest($"The range may cover at most {MaxSlotRangeDays} days.");
            }

            var zone = await GetSiteZoneAsync(c);
            var type = await RequireAppointmentTypeAsync(sessionTypeId, c);

            var response = await _mb.SendAsync(token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
                new GetActiveSessionTimesOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                }, cancellationToken: c), c);

            var raw = response.SessionTypeActiveSessionTimes?
                          .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? response.ActiveSessionTimes
                      ?? new List<string>();

            var times = raw.Select(ParseTimeOfDay).Where(t => t.HasValue).Select(t => t!.Value)
                .Distinct().OrderBy(t => t).ToList();

            var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (minutes is null or <= 0)
            {
                // The studio states no length: use the spacing of its own start grid.
                minutes = times.Count > 1
                    ? (int)(times[1] - times[0]).TotalMinutes
                    : 60;
            }

            var result = new StudioSlotListResponse { SessionTypeId = sessionTypeId, SessionTypeName = type.Name };
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var t in times)
                {
                    var wall = day.ToDateTime(t);
                    if (zone.IsInvalidTime(wall)) continue; // skipped by a clock change
                    var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                    var endWall = wall.AddMinutes(minutes.Value);
                    var end = new DateTimeOffset(endWall, zone.GetUtcOffset(endWall));
                    result.Slots.Add(new StudioSlotDto { StartTime = start, EndTime = end });
                }
            }
            return result;
        }, ct);

    private static TimeOnly? ParseTimeOfDay(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)) return TimeOnly.FromDateTime(dt);
        return null;
    }

    private async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated) = await ReadPagesAsync<SessionType>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse);
        });

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type == null)
        {
            if (truncated)
            {
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's session types could not be fully read.");
            }
            throw StudioException.NotFound($"Session type {sessionTypeId} is not offered.");
        }
        if (!string.Equals(type.Type, "Appointment", StringComparison.OrdinalIgnoreCase))
        {
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session.");
        }
        return type;
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct) =>
        RunAsync(async c =>
        {
            var (staff, truncated) = await ReadPagesAsync<Staff>(async (offset, limit) =>
            {
                var r = await _mb.SendAsync(token => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: c), c);
                return (r.StaffMembers, r.PaginationResponse);
            });

            // Without enough permission the studio silently returns names only; do not pass that off as complete.
            if (staff.Count > 0 && staff.All(s => string.IsNullOrWhiteSpace(s.Email)
                                                   && string.IsNullOrWhiteSpace(s.MobilePhone)
                                                   && string.IsNullOrWhiteSpace(s.HomePhone)
                                                   && string.IsNullOrWhiteSpace(s.WorkPhone)))
            {
                _logger.LogWarning("Studio returned no contact details for any trainer; the staff user may lack permission");
            }

            return new StudioTrainerListResponse
            {
                Truncated = truncated,
                Trainers = staff.Select(s => new StudioTrainerDto
                {
                    Id = s.Id,
                    Name = s.Name,
                    DisplayName = s.DisplayName,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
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
                    ClassTeacher = s.ClassTeacher,
                    AppointmentInstructor = s.AppointmentInstructor,
                }).ToList(),
            };
        }, ct);

    // ------------------------------------------------------------------ clients

    private async Task<string?> FindClientIdAsync(string userName, CancellationToken ct)
    {
        if (_cache.TryGetValue("studio-client:" + Key(userName), out string? cached) && cached != null)
        {
            return cached;
        }

        var response = await _mb.SendAsync(token => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            Authorization = token,
            SiteId = _mb.SiteId,
            RequestSearchText = userName,
            RequestIncludeInactive = true,
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct);

        var id = response.Clients?
            .FirstOrDefault(cl => string.Equals(cl.Email, userName, StringComparison.OrdinalIgnoreCase))?.Id;
        if (id != null)
        {
            _cache.Set("studio-client:" + Key(userName), id, ClientLinkTtl);
        }
        return id;
    }

    /// <summary>Checks the registration details before anything is written. Returns normalised values.</summary>
    private async Task<ClientRegistrationPlan> ValidateRegistrationAsync(string userName, StudioClientRegistration? reg, CancellationToken ct)
    {
        reg ??= new StudioClientRegistration();
        var missing = new List<string>();
        if (reg.ResolvedHomeLocationId is null) missing.Add("homeLocationId");
        if (reg.ResolvedAddress is null) missing.Add("addressLine1");
        if (reg.City is null || string.IsNullOrWhiteSpace(reg.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(reg.State)) missing.Add("state");
        if (reg.ResolvedPostalCode is null) missing.Add("postalCode");
        if (reg.ResolvedBirthDate is null) missing.Add("birthDate");
        if (reg.ResolvedPhone is null) missing.Add("mobilePhone");
        if (reg.ResolvedReferral is null) missing.Add("referredBy");
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest(
                "This is your first booking, so the studio needs your details to create your client record. Missing: "
                + string.Join(", ", missing) + ".");
        }

        if (!userName.Contains('@'))
        {
            throw StudioException.BadRequest("Your account name must be an email address to become a studio client.");
        }

        if (!DateTimeOffset.TryParse(reg.ResolvedBirthDate, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var birth)
            || birth > _time.GetUtcNow() || birth.Year < 1900)
        {
            throw StudioException.BadRequest("birthDate must be a valid date of birth (for example 1990-05-17).");
        }

        var locations = await ReadPagesAsync<Location>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse);
        });
        var homeId = reg.ResolvedHomeLocationId!.Value;
        if (locations.Items.All(l => l.Id != homeId))
        {
            throw StudioException.BadRequest($"homeLocationId {homeId} is not one of the studio's locations.");
        }

        var referrals = await _mb.SendAsync(token => _mb.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { Authorization = token, SiteId = _mb.SiteId }, cancellationToken: ct), ct);
        var referral = referrals.ReferralTypes?
            .FirstOrDefault(r => string.Equals(r, reg.ResolvedReferral, StringComparison.OrdinalIgnoreCase));
        if (referral == null)
        {
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? new List<string>()) + ".");
        }

        var required = await _mb.SendAsync(token => _mb.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { Authorization = token, SiteId = _mb.SiteId }, cancellationToken: ct), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone", "ReferredBy", "Email",
            "FirstName", "LastName", "HomeLocation", "HomeLocationId",
        };
        var unsupported = (required.RequiredClientFields ?? new List<string>()).Where(f => !supplied.Contains(f)).ToList();
        if (unsupported.Count > 0)
        {
            throw StudioException.BadRequest("The studio also requires: " + string.Join(", ", unsupported)
                + ", which this app cannot collect.");
        }

        var local = userName.Split('@')[0];
        return new ClientRegistrationPlan(
            string.IsNullOrWhiteSpace(reg.FirstName) ? local : reg.FirstName.Trim(),
            string.IsNullOrWhiteSpace(reg.LastName) ? "eShopOnWeb" : reg.LastName.Trim(),
            new DateTimeOffset(birth.UtcDateTime.Date, TimeSpan.Zero),
            homeId, referral, reg);
    }

    private sealed record ClientRegistrationPlan(string FirstName, string LastName, DateTimeOffset BirthDate,
        int HomeLocationId, string Referral, StudioClientRegistration Details);

    private async Task<string> CreateClientAsync(string userName, ClientRegistrationPlan plan, CancellationToken ct)
    {
        try
        {
            var response = await _mb.SendAsync(token => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                Body = new AddClientRequest
                {
                    FirstName = plan.FirstName,
                    LastName = plan.LastName,
                    Email = userName,
                    AddressLine1 = plan.Details.ResolvedAddress,
                    City = plan.Details.City!.Trim(),
                    State = plan.Details.State!.Trim(),
                    PostalCode = plan.Details.ResolvedPostalCode,
                    BirthDate = plan.BirthDate,
                    MobilePhone = plan.Details.ResolvedPhone,
                    ReferredBy = plan.Referral,
                    HomeLocation = new Location { Id = plan.HomeLocationId },
                    SendAccountEmails = false,
                    SendScheduleEmails = false,
                    SendPromotionalEmails = false,
                },
            }, cancellationToken: ct), ct);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not return the new client.", outcomeUnknown: true);
            }
            _cache.Set("studio-client:" + Key(userName), id, ClientLinkTtl);
            _logger.LogInformation("Created studio client {ClientId} for {User}", id, userName);
            return id;
        }
        catch (StudioException ex)
        {
            // The client may exist already (lost answer, or created by an earlier attempt): look it up before failing.
            string? found = null;
            try { found = await FindClientIdAsync(userName, ct); } catch (StudioException) { }
            if (found != null) return found;
            throw ex.OutcomeUnknown
                ? new StudioException(HttpStatusCode.ServiceUnavailable,
                    "The studio could not confirm your client record. Please try again.", ex)
                : ex;
        }
    }

    // ------------------------------------------------------------------ 3. book

    public Task<StudioBookingDto> BookClassAsync(string? userName, StudioClassBookingRequest request, CancellationToken ct)
    {
        var user = RequireUser(userName);
        if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
        return RunLockedAsync(user, async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var clientId = await FindClientIdAsync(user, c);
            ClientRegistrationPlan? plan = null;
            if (clientId == null) plan = await ValidateRegistrationAsync(user, request, c);

            var cl = await FindClassAsync(request.ClassId, clientId, shopperView: true, zone, c);
            if (cl == null)
            {
                throw StudioException.NotFound($"Class {request.ClassId} is not available.");
            }
            var now = _time.GetUtcNow();
            if (!IsOffered(cl, zone, now) || cl.IsAvailable == false)
            {
                // A repeat of an earlier request for a class we have already booked is a success.
                if (clientId != null)
                {
                    var already = await FindClassVisitAsync(clientId, cl, zone, c);
                    if (already != null) return ToBooking(already, cl, zone, clientId, true);
                }
                throw StudioException.Conflict(WhyNotOffered(cl, zone, now));
            }

            clientId ??= await CreateClientAsync(user, plan!, c);
            return await AddToClassAsync(clientId, cl, zone, c);
        }, ct);
    }

    public Task<StudioBookingDto> AdminBookClassAsync(string? shopper, int classId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required.");
        if (classId <= 0) throw StudioException.BadRequest("classId is required.");
        var user = shopper.Trim();
        return RunLockedAsync(user, async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var clientId = await FindClientIdAsync(user, c);
            if (clientId == null)
            {
                throw StudioException.NotFound($"'{user}' is not a studio client yet; the shopper must make a first booking in the app.");
            }

            // The whole timetable: classes outside the shopper scheduling window or marked inactive count too.
            var cl = await FindClassAsync(classId, clientId, shopperView: false, zone, c);
            if (cl == null) throw StudioException.NotFound($"Class {classId} is not in the timetable.");
            var now = _time.GetUtcNow();
            if (cl.IsCanceled == true) throw StudioException.Conflict("That class is cancelled.");
            if (cl.EndDateTime.HasValue && ToSiteTime(cl.EndDateTime.Value, zone) <= now)
            {
                throw StudioException.Conflict("That class has already finished.");
            }
            return await AddToClassAsync(clientId, cl, zone, c);
        }, ct);
    }

    private async Task<Class?> FindClassAsync(int classId, string? clientId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = Today(zone);
        var (classes, _) = await ReadClassesAsync(today.AddDays(-1), today.AddDays(LookAheadDays),
            new[] { classId }, clientId, shopperView, ct);
        return classes.FirstOrDefault(x => x.Id == classId);
    }

    private static string WhyNotOffered(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.IsCanceled == true) return "That class is cancelled.";
        if (c.Active == false) return "That class is not open for booking.";
        if (c.StartDateTime.HasValue && ToSiteTime(c.StartDateTime.Value, zone) <= now) return "That class has already started.";
        if (SpotsLeft(c) <= 0) return "That class is full.";
        return "That class is not available to you.";
    }

    private async Task<StudioBookingDto> AddToClassAsync(string clientId, Class cl, TimeZoneInfo zone, CancellationToken ct)
    {
        var existing = await FindClassVisitAsync(clientId, cl, zone, ct);
        if (existing != null) return ToBooking(existing, cl, zone, clientId, true);

        try
        {
            var response = await _mb.SendAsync(token => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = cl.Id!.Value,
                    Waitlist = false,
                    RequirePayment = false,
                    SendEmail = false,
                },
            }, cancellationToken: ct), ct);

            var visit = response.Visit;
            if (visit?.Id == null || visit.WaitlistEntryId != null)
            {
                throw StudioException.Conflict("The class could not be booked (it is full).");
            }
            _logger.LogInformation("Booked client {ClientId} into class {ClassId}, visit {VisitId}", clientId, cl.Id, visit.Id);
            return new StudioBookingDto
            {
                BookingId = visit.Id.Value,
                Kind = "class",
                ClassId = cl.Id,
                StartTime = ToSiteTime(visit.StartDateTime ?? cl.StartDateTime!.Value, zone),
                EndTime = ToSiteTime(visit.EndDateTime ?? cl.EndDateTime!.Value, zone),
                ClientId = clientId,
            };
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The booking may have landed even though the answer was lost: settle it by looking.
            var found = await FindClassVisitAsync(clientId, cl, zone, ct);
            if (found != null) return ToBooking(found, cl, zone, clientId, false);
            throw new StudioException(HttpStatusCode.ServiceUnavailable,
                "The studio could not confirm the booking. Please try again; a repeat will not double-book.", ex);
        }
    }

    private async Task<Visit?> FindClassVisitAsync(string clientId, Class cl, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(ToSiteTime(cl.StartDateTime!.Value, zone).DateTime);
        var (visits, _) = await ReadVisitsAsync(clientId, day, day, ct);
        return visits.FirstOrDefault(v => v.ClassId == cl.Id && v.LateCancelled != true && v.Id.HasValue);
    }

    private Task<(List<Visit> Items, bool Truncated)> ReadVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        ReadPagesAsync<Visit>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestClientId = clientId,
                RequestStartDate = DateOnlyParam(from),
                RequestEndDate = DateOnlyParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse);
        });

    private static StudioBookingDto ToBooking(Visit v, Class cl, TimeZoneInfo zone, string clientId, bool already) => new()
    {
        BookingId = v.Id!.Value,
        Kind = "class",
        ClassId = cl.Id,
        StartTime = ToSiteTime(v.StartDateTime ?? cl.StartDateTime!.Value, zone),
        EndTime = ToSiteTime(v.EndDateTime ?? cl.EndDateTime!.Value, zone),
        ClientId = clientId,
        AlreadyBooked = already,
    };

    public Task<StudioBookingDto> BookAppointmentAsync(string? userName, StudioAppointmentBookingRequest request, CancellationToken ct)
    {
        var user = RequireUser(userName);
        if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.StartTime == default) throw StudioException.BadRequest("startTime is required.");
        return RunLockedAsync(user, async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var type = await RequireAppointmentTypeAsync(request.SessionTypeId, c);
            if (type.ResourceRequired == true)
            {
                throw StudioException.BadRequest("That session needs a room or resource, which cannot be booked in the app.");
            }

            var start = TimeZoneInfo.ConvertTime(request.StartTime, zone);
            if (start <= _time.GetUtcNow())
            {
                throw StudioException.BadRequest("startTime must be in the future.");
            }

            var clientId = await FindClientIdAsync(user, c);
            ClientRegistrationPlan? plan = null;
            if (clientId == null) plan = await ValidateRegistrationAsync(user, request, c);

            // The time must be one a trainer is actually free for.
            var availability = await FindAvailabilityAsync(request.SessionTypeId, start, request.StaffId, c);

            if (clientId != null)
            {
                var already = await FindAppointmentAsync(clientId, request.SessionTypeId, start, zone, c);
                if (already != null) return ToBooking(already, zone, true);
            }

            clientId ??= await CreateClientAsync(user, plan!, c);

            try
            {
                var response = await _mb.SendAsync(token => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = availability.Location!.Id!.Value,
                        SessionTypeId = request.SessionTypeId,
                        StaffId = availability.Staff!.Id,
                        StartDateTime = new DateTimeOffset(start.DateTime, zone.GetUtcOffset(start.DateTime)),
                        SendEmail = false,
                    },
                }, cancellationToken: c), c);

                var appt = response.Appointment;
                if (appt?.Id == null)
                {
                    throw new StudioException(HttpStatusCode.BadGateway, "The studio did not confirm the appointment.", outcomeUnknown: true);
                }
                _logger.LogInformation("Booked client {ClientId} appointment {AppointmentId}", clientId, appt.Id);
                return ToBooking(appt, zone, false, clientId, request.SessionTypeId, start, type.DefaultTimeLength);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                var found = await FindAppointmentAsync(clientId, request.SessionTypeId, start, zone, c);
                if (found != null) return ToBooking(found, zone, false);
                throw new StudioException(HttpStatusCode.ServiceUnavailable,
                    "The studio could not confirm the booking. Please try again; a repeat will not double-book.", ex);
            }
        }, ct);
    }

    private async Task<Availability> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset start, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, truncated) = await ReadPagesAsync<Availability>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = DateOnlyParam(day),
                RequestEndDate = DateOnlyParam(day),
                RequestStaffIds = staffId.HasValue ? new[] { staffId.Value } : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse);
        });

        // Availability times are the studio's wall-clock; the last allowed start is BookableEndDateTime.
        var wall = DateTime.SpecifyKind(start.DateTime, DateTimeKind.Unspecified);
        var match = items.FirstOrDefault(a =>
            a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null
            && a.StartDateTime.Value.DateTime <= wall
            && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (match == null)
        {
            if (truncated)
            {
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "Availability could not be fully read; try a narrower request.");
            }
            throw StudioException.Conflict("No trainer is free at that time.");
        }
        return match;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var (items, _) = await ReadAppointmentsAsync(clientId, day, day, ct);
        var wall = start.DateTime;
        return items.FirstOrDefault(a => a.Id.HasValue && a.SessionTypeId == sessionTypeId && a.StartDateTime.HasValue
            && a.StartDateTime.Value.DateTime == wall && !IsCancelled(a));
    }

    private Task<(List<Appointment> Items, bool Truncated)> ReadAppointmentsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        ReadPagesAsync<Appointment>(async (offset, limit) =>
        {
            var r = await _mb.SendAsync(token => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                Authorization = token,
                SiteId = _mb.SiteId,
                RequestClientId = clientId,
                RequestStartDate = DateOnlyParam(from),
                RequestEndDate = DateOnlyParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse);
        });

    private static bool IsCancelled(Appointment a)
    {
        var s = a.Status?.ToString();
        return string.Equals(s, "Cancelled", StringComparison.OrdinalIgnoreCase)
               || string.Equals(s, "LateCancelled", StringComparison.OrdinalIgnoreCase);
    }

    private static StudioBookingDto ToBooking(Appointment a, TimeZoneInfo zone, bool already,
        string? clientId = null, int? sessionTypeId = null, DateTimeOffset? fallbackStart = null, int? minutes = null)
    {
        var start = a.StartDateTime.HasValue ? ToSiteTime(a.StartDateTime.Value, zone) : fallbackStart;
        var end = a.EndDateTime.HasValue
            ? ToSiteTime(a.EndDateTime.Value, zone)
            : (start.HasValue && minutes.HasValue ? start.Value.AddMinutes(minutes.Value) : (DateTimeOffset?)null);
        return new StudioBookingDto
        {
            BookingId = a.Id!.Value,
            Kind = "appointment",
            SessionTypeId = a.SessionTypeId ?? sessionTypeId,
            StartTime = start,
            EndTime = end,
            ClientId = a.ClientId ?? clientId,
            AlreadyBooked = already,
        };
    }

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancelDto> CancelClassBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var user = RequireUser(userName);
        return RunLockedAsync(user, async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var clientId = await FindClientIdAsync(user, c);
            if (clientId == null) throw StudioException.NotFound("Booking not found.");

            var tomb = TombstoneKey("class", user, bookingId);
            var today = Today(zone);
            var (visits, _) = await ReadVisitsAsync(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClassId.HasValue);
            if (visit == null)
            {
                if (_cache.TryGetValue(tomb, out _)) return new StudioCancelDto { BookingId = bookingId };
                throw StudioException.NotFound("Booking not found.");
            }
            if (visit.LateCancelled == true) return new StudioCancelDto { BookingId = bookingId };

            try
            {
                await _mb.SendAsync(token => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId!.Value,
                        ClientId = clientId,
                        VisitId = checked((int)bookingId),
                        SendEmail = false,
                    },
                }, cancellationToken: c), c);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                var (after, _) = await ReadVisitsAsync(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var still = after.Any(v => v.Id == bookingId && v.LateCancelled != true);
                if (still)
                {
                    throw new StudioException(HttpStatusCode.ServiceUnavailable,
                        "The studio could not confirm the cancellation. Please try again.", ex);
                }
            }
            _cache.Set(tomb, true, TombstoneTtl);
            _logger.LogInformation("Cancelled class booking {BookingId} for {User}", bookingId, user);
            return new StudioCancelDto { BookingId = bookingId };
        }, ct);
    }

    public Task<StudioCancelDto> CancelAppointmentBookingAsync(string? userName, long bookingId, CancellationToken ct)
    {
        var user = RequireUser(userName);
        return RunLockedAsync(user, async c =>
        {
            var zone = await GetSiteZoneAsync(c);
            var clientId = await FindClientIdAsync(user, c);
            if (clientId == null) throw StudioException.NotFound("Booking not found.");

            var tomb = TombstoneKey("appointment", user, bookingId);
            var today = Today(zone);
            var (items, _) = await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
            var appt = items.FirstOrDefault(a => a.Id == bookingId);
            if (appt == null || (appt.ClientId != null && appt.ClientId != clientId))
            {
                if (_cache.TryGetValue(tomb, out _)) return new StudioCancelDto { BookingId = bookingId };
                throw StudioException.NotFound("Booking not found.");
            }
            if (IsCancelled(appt)) return new StudioCancelDto { BookingId = bookingId };

            try
            {
                await _mb.SendAsync(token => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    Authorization = token,
                    SiteId = _mb.SiteId,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: c), c);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                var (after, _) = await ReadAppointmentsAsync(clientId, today.AddDays(-1), today.AddDays(LookAheadDays), c);
                var still = after.Any(a => a.Id == bookingId && !IsCancelled(a));
                if (still)
                {
                    throw new StudioException(HttpStatusCode.ServiceUnavailable,
                        "The studio could not confirm the cancellation. Please try again.", ex);
                }
            }
            _cache.Set(tomb, true, TombstoneTtl);
            _logger.LogInformation("Cancelled appointment {BookingId} for {User}", bookingId, user);
            return new StudioCancelDto { BookingId = bookingId };
        }, ct);
    }

    private static string TombstoneKey(string kind, string user, long id) => $"studio-cancelled:{kind}:{Key(user)}:{id}";

    private async Task<T> RunLockedAsync<T>(string user, Func<CancellationToken, Task<T>> work, CancellationToken requestCt)
    {
        // Writes are not abandoned when the app gives up waiting: the work finishes and a retry sees its result.
        return await RunAsync(async c =>
        {
            var gate = LockFor(user);
            await gate.WaitAsync(c);
            try
            {
                return await work(c);
            }
            finally
            {
                gate.Release();
            }
        }, requestCt, write: true);
    }
}
