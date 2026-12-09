using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio offers: locations, online session types, legal referral sources, required client fields.
/// Each list is read completely (never a partial page) and cached briefly.</summary>
public sealed class StudioReference
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int MaxPages = 20;

    private readonly MindbodyGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioReference(MindbodyGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, Ttl);
        return value;
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) => Cached("studio:locations", async () =>
    {
        var (items, complete) = await MindbodyGateway.PageAllAsync<Location>((offset, limit) =>
            _gateway.CallAsync("GetLocations", async token =>
            {
                var r = await _gateway.Client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse?.TotalResults);
            }, ct), MaxPages);
        if (!complete) throw new StudioException(503, "The studio's locations could not be read completely. Please try again.");
        return (IReadOnlyList<Location>)items;
    });

    /// <summary>Session types that can be booked online.</summary>
    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached("studio:sessiontypes", async () =>
    {
        var (items, complete) = await MindbodyGateway.PageAllAsync<SessionType>((offset, limit) =>
            _gateway.CallAsync("GetSessionTypes", async token =>
            {
                var r = await _gateway.Client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestOnlineOnly = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: ct);
                return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
            }, ct), MaxPages);
        if (!complete) throw new StudioException(503, "The studio's session types could not be read completely. Please try again.");
        return (IReadOnlyList<SessionType>)items;
    });

    /// <summary>The session type, when it is a one-to-one (appointment) type the studio offers online.</summary>
    public async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await GetSessionTypesAsync(ct);
        var found = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type?.Value == "Appointment");
        return found ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
    }

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => Cached("studio:referrals", async () =>
    {
        var r = await _gateway.CallAsync("GetClientReferralTypes", token => _gateway.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
            }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []).ToList();
    });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => Cached("studio:requiredfields", async () =>
    {
        var r = await _gateway.CallAsync("GetRequiredClientFields", token => _gateway.Client.ClientApi.GetRequiredClientFields(
            new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
            }, cancellationToken: ct), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []).ToList();
    });
}
