using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioLocation(int Id, string Name);

public record StudioSessionType(int Id, string Name, string Kind, int? LengthMinutes);

/// <summary>
/// Facts about the studio site that change rarely: its time zone, locations, referral types and session types.
/// Cached with an expiry so a long-running process still sees changes.
/// </summary>
public class StudioSiteFacts
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly MindbodyGateway _mindbody;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Snapshot? _snapshot;

    public StudioSiteFacts(MindbodyGateway mindbody, TimeProvider? time = null)
    {
        _mindbody = mindbody;
        _time = time ?? TimeProvider.System;
    }

    private sealed record Snapshot(DateTimeOffset LoadedAt, TimeZoneInfo Zone, IReadOnlyList<StudioLocation> Locations,
        IReadOnlyList<string> Referrals, IReadOnlyList<StudioSessionType> SessionTypes);

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct) => (await GetAsync(ct)).Zone;

    public async Task<IReadOnlyList<StudioLocation>> GetLocationsAsync(CancellationToken ct) => (await GetAsync(ct)).Locations;

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => (await GetAsync(ct)).Referrals;

    public async Task<IReadOnlyList<StudioSessionType>> GetSessionTypesAsync(CancellationToken ct) => (await GetAsync(ct)).SessionTypes;

    private async Task<Snapshot> GetAsync(CancellationToken ct)
    {
        var current = _snapshot;
        if (current != null && _time.GetUtcNow() - current.LoadedAt < Lifetime)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            current = _snapshot;
            if (current != null && _time.GetUtcNow() - current.LoadedAt < Lifetime)
                return current;
            _snapshot = await LoadAsync(ct);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        var siteId = _mindbody.SiteId;
        var client = _mindbody.Client;

        var sites = await _mindbody.ReadAsync((token, options, c) => client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = int.TryParse(siteId, out var id) ? new[] { id } : null
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // this operation's request record has no SiteId member, but Mindbody wants the header
            MaxRetries = options?.MaxRetries,
            Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", siteId) }
        }, c), ct);
        var zoneName = sites.Sites?.FirstOrDefault()?.TimeZone;
        var zone = ResolveZone(zoneName);

        var (locations, _) = await _mindbody.ReadAllAsync(
            (token, limit, offset, options, c) => client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = siteId, Authorization = token, RequestLimit = limit, RequestOffset = offset
            }, options, c),
            r => r.Locations, r => r.PaginationResponse, ct);

        var referrals = await _mindbody.ReadAsync((token, options, c) => client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = token }, options, c), ct);

        var (sessionTypes, _) = await _mindbody.ReadAllAsync(
            (token, limit, offset, options, c) => client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset
            }, options, c),
            r => r.SessionTypes, r => r.PaginationResponse, ct);

        return new Snapshot(
            _time.GetUtcNow(),
            zone,
            locations.Where(l => l.Id.HasValue).Select(l => new StudioLocation(l.Id!.Value, l.Name ?? string.Empty)).ToList(),
            referrals.ReferralTypes ?? new List<string>(),
            sessionTypes.Where(s => s.Id.HasValue).Select(s => new StudioSessionType(
                s.Id!.Value, s.Name ?? string.Empty, s.Type?.Value ?? string.Empty, s.DefaultTimeLength ?? s.StaffTimeLength)).ToList());
    }

    private static TimeZoneInfo ResolveZone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(503, "The studio's time zone is not known.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows))
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            throw new StudioException(503, "The studio's time zone could not be resolved.", inner: ex);
        }
    }
}
