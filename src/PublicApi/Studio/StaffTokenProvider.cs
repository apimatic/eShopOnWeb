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
/// Holds the studio's service staff token. The token lives 24 hours; this issues a new one shortly before
/// it expires (and on demand after a 401/403), so the process can run for weeks.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private string? _issuedFor;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options,
        ILogger<StaffTokenProvider> logger, TimeProvider? time = null)
    {
        _client = client;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var o = _options.CurrentValue;
            var identity = $"{o.SiteId}|{o.Username}|{o.Password}";
            if (rejected is not null && rejected == _token) _token = null;
            if (_token is not null && _issuedFor == identity && _time.GetUtcNow() < _expires - Margin)
                return _token;

            var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new IssueRequest { Username = o.Username, Password = o.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new InvalidOperationException("Mindbody issued no access token.");
            _token = issued.AccessToken;
            _expires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
            _issuedFor = identity;
            _logger.LogInformation("Issued a new Mindbody staff token valid until {Expires:u}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}
