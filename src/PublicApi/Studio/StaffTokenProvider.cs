using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues, caches and refreshes the studio staff user token (it expires after 24 hours; the app runs for weeks).
/// Credentials are read from the options monitor at every refresh so rotated values are picked up.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && DateTimeOffset.UtcNow < _expires - Margin) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - Margin) return _token;
            return await IssueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody refused (revoked or expired early).</summary>
    public void Invalidate(string refused)
    {
        if (_token == refused) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var o = _options.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
            {
                SiteId = o.SiteId!,
                Body = new MindbodyPublicApi.Models.IssueRequest { Username = o.Username, Password = o.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio service is unavailable.") { ProviderAuthFailure = true };

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires}", _expires);
            return _token;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _token = null;
            _logger.LogError("Could not issue a Mindbody staff token (check Mindbody:Username/Password/SiteId)");
            throw MindbodyErrors.Translate(ex, "IssueToken", _logger);
        }
    }
}
