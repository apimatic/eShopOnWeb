using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and caches the staff user token Mindbody wants on every call. The token expires, so it is
/// re-issued shortly before it does (single flight) and dropped when Mindbody rejects it.
/// The app runs for weeks: nothing here is fixed at start-up.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AssumedLifetime = TimeSpan.FromMinutes(30);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptions<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        TimeProvider time, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = _token;
        if (current != null && _expires - _time.GetUtcNow() > RefreshMargin)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token != null && _expires - _time.GetUtcNow() > RefreshMargin)
                return _token;

            var s = _settings.Value;
            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is SdkException)
            {
                _logger.LogError("Could not issue a Mindbody staff token: {Error}", ex.GetType().Name
                    + (ex is ApiException api ? " HTTP " + (int)api.StatusCode : ""));
                throw new StudioException(424, "studio_unavailable",
                    "The studio system could not be reached with the app's credentials. Try again later.", false, ex);
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(424, "studio_unavailable", "The studio system did not issue an access token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? _time.GetUtcNow() + AssumedLifetime;
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:o}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops a token Mindbody rejected, unless it was already replaced.</summary>
    public void Invalidate(string rejectedToken)
    {
        if (string.Equals(_token, rejectedToken, StringComparison.Ordinal))
            _token = null;
    }
}
