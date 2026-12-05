using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Issues and renews the studio staff user token. The token lives 24 hours, so it is never captured in the
/// client's options: it is kept here, reissued before it expires and after Mindbody refuses it, and a single
/// request at a time performs the reissue.
/// </summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(10);
    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<StaffTokenProvider> logger, TimeProvider? clock = null)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = _token;
        if (token is not null && _clock.GetUtcNow() < _expires - Skew) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _clock.GetUtcNow() < _expires - Skew) return _token;
            return await IssueAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drops the token Mindbody refused, unless another request already replaced it.</summary>
    public void Invalidate(string refused)
    {
        if (string.Equals(_token, refused, StringComparison.Ordinal)) _token = null;
    }

    private async Task<string> IssueAsync(CancellationToken ct)
    {
        var s = _settings.CurrentValue;
        try
        {
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(502, "The studio system did not issue a token.");
            _token = response.AccessToken;
            _expires = response.Expires ?? _clock.GetUtcNow().AddHours(1);
            _logger.LogInformation("Studio staff token issued; it expires {Expires}", _expires);
            return _token;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Studio staff token refused: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio system rejected the app's credentials.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new StudioException(502, "The studio system answered unreadably.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new StudioException(504, "The studio system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new StudioException(502, "The studio API key is not accepted.", ex);
        }
    }
}

/// <summary>
/// One place that runs every SDK call: attaches the staff token, reissues it once after a 401, and turns
/// the SDK's exception family into <see cref="MindbodyRefusal"/> (4xx), <see cref="MindbodyUnknownException"/>
/// (no usable answer) or <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _logger.LogWarning("Studio staff token refused (401); reissuing once");
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                var (code, message) = ReadError(ex.Error);
                _logger.LogWarning("Mindbody answered {Status} {Code}: {Message}", (int)ex.StatusCode, code, message);
                if ((int)ex.StatusCode >= 500)
                    throw new MindbodyUnknownException($"The studio system answered {(int)ex.StatusCode}.", ex);
                throw new MindbodyRefusal(ex.StatusCode, code, message, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Mindbody answered with a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
                if ((int)ex.StatusCode is >= 400 and < 500)
                    throw new MindbodyRefusal(ex.StatusCode, null, "The studio system refused the request.", ex);
                throw new MindbodyUnknownException("The studio system answered unreadably.", ex);
            }
            catch (SdkConnectionException ex)   // includes SdkTimeoutException
            {
                throw new MindbodyUnknownException("The studio system did not answer.", ex);
            }
            catch (AuthSchemeException ex)
            {
                throw new StudioException(502, "The studio API key is not accepted.", ex);
            }
        }
    }

    private static (string? Code, string Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg ?? "The studio system refused the request.");
            }
        }
        catch (JsonException) { }
        return (null, "The studio system refused the request.");
    }
}
