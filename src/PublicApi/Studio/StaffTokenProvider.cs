using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token (24 h). Re-issued (not renewed) when under 10 minutes remain, one issue in flight at a time,
/// so an app that runs for weeks never carries an expired token.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, Microsoft.Extensions.Options.IOptions<MindbodySettings> settings)
    {
        _client = client;
        _settings = settings.Value;
        _time = TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _expires - _time.GetUtcNow() > Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _expires - _time.GetUtcNow() > Margin) return _token;
            try
            {
                var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, new RequestOptions { MaxRetries = 1 }, ct);
                if (string.IsNullOrWhiteSpace(issued.AccessToken))
                    throw new StudioException(502, "StudioAuth", "The studio did not issue a token.");
                _expires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
                _token = issued.AccessToken;
                return issued.AccessToken;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
            {
                throw StudioErrors.Translate(ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drop a token the studio refused, unless someone already replaced it.</summary>
    public void Invalidate(string used)
    {
        if (_token == used) _token = null;
    }
}
