using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Holds the staff user token every Mindbody call needs. The token is cached, replaced shortly before it
/// expires (so the app keeps working for weeks) and dropped when Mindbody rejects it. Credentials are re-read
/// from configuration each time a token is issued.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(12);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public string SiteId => _options.CurrentValue.SiteId!;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _time.GetUtcNow() < _expires - Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _time.GetUtcNow() < _expires - Margin) return _token;
            var o = _options.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = o.SiteId!,
                    Body = new IssueRequest { Username = o.Username, Password = o.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "The studio service did not issue a token.");
                _token = response.AccessToken;
                _expires = response.Expires ?? _time.GetUtcNow() + DefaultLifetime;
                _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:O}.", _expires);
                return _token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw MindbodyErrors.Translate(ex, false, _logger);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops <paramref name="rejected"/> (if it is still the cached one) so the next call issues a new token.</summary>
    public void Invalidate(string rejected)
    {
        if (_token == rejected) _token = null;
    }
}
