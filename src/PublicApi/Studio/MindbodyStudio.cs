using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A list read page by page. <see cref="Complete"/> is false when a cap stopped the walk, so the caller never mistakes a part for the whole.</summary>
public sealed record Paged<T>(IReadOnlyList<T> Items, bool Complete, int? Total);

/// <summary>
/// Every call this app makes to Mindbody, with the staff token, the site id and the error ladder applied in one place.
/// Reads are retried by the SDK; writes are never replayed here (their outcome is settled by the caller).
/// </summary>
public sealed class MindbodyStudio
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(15);
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 1 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly string _site;
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset Expires, object Value)> _cache = new();

    public MindbodyStudio(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings)
    {
        _client = client;
        _tokens = tokens;
        _site = settings.Value.SiteId!;
    }

    // ---- plumbing -------------------------------------------------------------------------------------------

    private async Task<T> Read<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var auth = await _tokens.GetAsync(ct);
        try
        {
            return await call(auth);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!StudioErrors.IsAuthRefusal(ex)) throw StudioErrors.Translate(ex);
            _tokens.Invalidate(auth);                  // the token may have been revoked: reissue once and replay the read
        }
        auth = await _tokens.GetAsync(ct);
        try
        {
            return await call(auth);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw StudioErrors.Translate(ex);
        }
    }

    private async Task<T> Write<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var auth = await _tokens.GetAsync(ct);
        try
        {
            return await call(auth);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw StudioErrors.Translate(ex);
        }
    }

    private async Task<Paged<T>> Pages<T>(Func<string, int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, pageTotal) = await Read(a => fetch(a, PageSize, offset, ct), ct);
            total = pageTotal ?? total;
            if (items is null || items.Count == 0) return new Paged<T>(all, true, total);
            all.AddRange(items);
            if (total is not null ? all.Count >= total : items.Count < PageSize) return new Paged<T>(all, true, total);
        }
        return new Paged<T>(all, false, total);
    }

    private async Task<T> Cached<T>(string key, Func<Task<T>> load, CancellationToken ct) where T : class
    {
        await _cacheGate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out var hit) && hit.Expires > DateTimeOffset.UtcNow) return (T)hit.Value;
            var value = await load();
            _cache[key] = (DateTimeOffset.UtcNow + ListTtl, value);
            return value;
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    // ---- lists the app offers ------------------------------------------------------------------------------

    public Task<Paged<Class>> GetClasses(DateOnly from, DateOnly to, bool onlyBookable, IReadOnlyList<int>? classIds, CancellationToken ct) =>
        Pages<Class>(async (auth, limit, offset, c) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _site,
                Authorization = auth,
                RequestStartDateTime = SiteClock.DateParam(from),
                RequestEndDateTime = SiteClock.DateParam(to),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = onlyBookable,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<Paged<SessionType>> GetSessionTypes(CancellationToken ct) =>
        Cached("sessiontypes", () => Pages<SessionType>(async (auth, limit, offset, c) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<Paged<Location>> GetLocations(CancellationToken ct) =>
        Cached("locations", () => Pages<Location>(async (auth, limit, offset, c) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) =>
        Cached("referrals", async () =>
        {
            var r = await Read(a => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                SiteId = _site, Authorization = a,
            }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        }, ct);

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) =>
        Cached("requiredfields", async () =>
        {
            var r = await Read(a => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            {
                SiteId = _site, Authorization = a,
            }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
        }, ct);

    /// <summary>The session type's start grid, one time of day per entry; not availability. Not paged for a single session type.</summary>
    public async Task<IReadOnlyList<string>> GetSessionTimeGrid(int sessionTypeId, CancellationToken ct)
    {
        var r = await Read(a => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _site, Authorization = a, RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: ct), ct);
        return r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
    }

    public Task<Paged<Staff>> GetStaff(CancellationToken ct) =>
        Pages<Staff>(async (auth, limit, offset, c) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestIncludeInactive = false, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

    // ---- clients -------------------------------------------------------------------------------------------

    public Task<Paged<ClientWithSuspensionInfo>> FindClientsByEmail(string email, CancellationToken ct) =>
        Pages<ClientWithSuspensionInfo>(async (auth, limit, offset, c) =>
        {
            var r = await _client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestSearchText = email, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<AddClientResponse> AddClient(AddClientRequest body, CancellationToken ct) =>
        Write(a => _client.ClientApi.AddClient(new AddClientOperationRequest { SiteId = _site, Authorization = a, Body = body }, WriteOptions, ct), ct);

    /// <summary>Every visit of a client between two dates, all pages.</summary>
    public Task<Paged<VisitWithWaitlistInfo>> GetClientSchedule(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        Pages<VisitWithWaitlistInfo>(async (auth, limit, offset, c) =>
        {
            var r = await _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(from), RequestEndDate = SiteClock.DateParam(to),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    // ---- classes -------------------------------------------------------------------------------------------

    public Task<AddClientToClassResponse> AddClientToClass(string clientId, int classId, CancellationToken ct) =>
        Write(a => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _site, Authorization = a,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, WriteOptions, ct), ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClass(string clientId, int classId, int visitId, CancellationToken ct) =>
        Write(a => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _site, Authorization = a,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId, LateCancel = false, SendEmail = false },
        }, WriteOptions, ct), ct);

    // ---- appointments --------------------------------------------------------------------------------------

    /// <param name="dayStart">Midnight of the day in the site's own zone: appointment endpoints read the instant in the site's zone, so a plain UTC midnight would name the day before.</param>
    public Task<Paged<Availability>> GetBookableItems(int sessionTypeId, int locationId, long staffId, DateTimeOffset dayStart, CancellationToken ct) =>
        Pages<Availability>(async (auth, limit, offset, c) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestSessionTypeIds = [sessionTypeId], RequestLocationIds = [locationId],
                RequestStaffIds = [staffId], RequestStartDate = dayStart, RequestEndDate = dayStart,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<AddAppointmentResponse> AddAppointment(AddAppointmentRequest body, CancellationToken ct) =>
        Write(a => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest { SiteId = _site, Authorization = a, Body = body }, WriteOptions, ct), ct);

    public Task<Paged<Appointment>> GetStaffAppointments(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        Pages<Appointment>(async (auth, limit, offset, c) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _site, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = SiteClock.DateParam(from), RequestEndDate = SiteClock.DateParam(to),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<UpdateAppointmentResponse> CancelAppointment(long appointmentId, CancellationToken ct) =>
        Write(a => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _site, Authorization = a,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
        }, WriteOptions, ct), ct);
}
