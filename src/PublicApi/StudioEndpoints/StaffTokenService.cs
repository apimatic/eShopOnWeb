using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Holds the studio staff token (24 h lifetime). Re-issues it before it expires, one caller at a time,
/// so the app keeps working for weeks without a restart. Credentials are read per issue.
/// </summary>
public sealed class StaffTokenService
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<StaffTokenService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenService(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string SiteId => _settings.CurrentValue.SiteId!;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (Fresh() is { } t) return t;
        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh() is { } t2) return t2;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Runs a staff call; on a 401 the token is dropped, re-issued once and the call repeated.</summary>
    public async Task<T> WithToken<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (MindbodyPublicApi.Core.Exceptions.ApiException ex) when ((int)ex.StatusCode == 401)
        {
            Invalidate(token);
            return await call(await GetAsync(ct));
        }
    }

    /// <summary>Drops the token the provider refused, unless another caller already replaced it.</summary>
    public void Invalidate(string refused)
    {
        lock (_lock) { if (_token == refused) _token = null; }
    }

    private string? Fresh()
    {
        var t = _token;
        return t != null && _expires - DateTimeOffset.UtcNow > Margin ? t : null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var s = _settings.CurrentValue;
        try
        {
            var r = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrEmpty(r.AccessToken)) throw new InvalidOperationException("no token returned");
            _token = r.AccessToken;
            _expires = r.Expires ?? DateTimeOffset.UtcNow.AddHours(24);
            _logger.LogInformation("Studio staff token issued, expires {Expires:O}", _expires);
            return _token;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not issue the studio staff token");
            throw new StudioException(503, "The studio system is unavailable right now. Please try again shortly.", ex);
        }
    }
}
