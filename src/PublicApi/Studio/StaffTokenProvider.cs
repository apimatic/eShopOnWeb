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
/// Holds the staff access token all Mindbody calls run under. Tokens expire after about 24 hours, so the
/// token is reissued well before it expires (and when Mindbody answers 401), never cached forever.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromHours(2);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile TokenState? _state;

    private sealed record TokenState(string Token, DateTimeOffset Expires);

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var s = _state;
        if (s is not null && s.Expires - DateTimeOffset.UtcNow > RefreshMargin)
            return s.Token;

        await _gate.WaitAsync(ct);
        try
        {
            s = _state;
            if (s is not null && s.Expires - DateTimeOffset.UtcNow > RefreshMargin)
                return s.Token;

            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
            {
                _logger.LogError("Could not issue the Mindbody staff token: {Failure}", ex.GetType().Name);
                throw MindbodyErrors.Translate("IssueToken", ex, ct, _logger);
            }

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio service did not issue an access token.");

            var expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(23);
            _state = new TokenState(response.AccessToken!, expires);
            _logger.LogInformation("Issued a Mindbody staff token valid until {Expires:o}", expires);
            return response.AccessToken!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token when Mindbody refused it, so the next call issues a new one.</summary>
    public void Invalidate(string used)
    {
        var s = _state;
        if (s is not null && s.Token == used)
            _state = null;
    }
}
