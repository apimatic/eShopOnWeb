using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a Mindbody call needs on every request: the site, the staff user token and per-call options.</summary>
public sealed record MbContext(string SiteId, string Authorization, RequestOptions Options, CancellationToken Ct);

/// <summary>
/// The one place Mindbody is called from: supplies the site id and a valid staff user token (issued once, shared,
/// re-issued before it expires), and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly object _tokenLock = new();
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        _clock = TimeProvider.System;
    }

    public MindbodyPublicApiClient Client() => _client;

    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A read: the SDK may retry it; one re-issue of the token and one resend on an auth failure.</summary>
    public async Task<T> Read<T>(Func<MbContext, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var auth = await GetToken(ct);
            try
            {
                return await call(new MbContext(SiteId, auth, new RequestOptions(), ct));
            }
            catch (ApiException ex) when (attempt == 0 && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                Invalidate(auth);
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                throw Translate(ex);
            }
        }
    }

    /// <summary>A write: the SDK never resends it (the caller settles an unknown outcome by finding the record).</summary>
    public async Task<T> Write<T>(Func<MbContext, Task<T>> call, CancellationToken ct)
    {
        var auth = await GetToken(ct);
        try
        {
            return await call(new MbContext(SiteId, auth, new RequestOptions { MaxRetries = 0 }, ct));
        }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
        {
            if (ex is ApiException { StatusCode: HttpStatusCode.Unauthorized })
                Invalidate(auth);
            throw Translate(ex);
        }
    }

    private void Invalidate(string used)
    {
        // only drop the token that failed, not a newer one another caller already fetched
        lock (_tokenLock)
        {
            if (_token == used) _token = null;
        }
    }

    private async Task<string> GetToken(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _tokenExpires - RefreshMargin > _clock.GetUtcNow()) return token;

        await _tokenGate.WaitAsync(ct);
        try
        {
            token = _token;
            if (token != null && _tokenExpires - RefreshMargin > _clock.GetUtcNow()) return token;
            var s = _settings.CurrentValue;
            try
            {
                var issued = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(issued.AccessToken))
                    throw new StudioException(503, "The studio system is not available right now.", true);
                // a missing Expires means no lifetime is promised: use the documented 24h
                var expires = issued.Expires ?? _clock.GetUtcNow().AddHours(24);
                lock (_tokenLock)
                {
                    _token = issued.AccessToken;
                    _tokenExpires = expires;
                }
                _logger.LogInformation("Issued a Mindbody staff user token valid until {Expires}", expires);
                return issued.AccessToken;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not issue a Mindbody staff token");
                throw new StudioException(503, "The studio system is not available right now.", true, ex);
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>Maps an SDK failure onto our own type: caller-safe text, a status that says who can fix it.</summary>
    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, api.Error.ReadAsString(), ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody answer could not be read ({Status})", (int)rde.StatusCode);
                return new StudioException((int)rde.StatusCode >= 400 && (int)rde.StatusCode < 500 ? 422 : 502,
                    "The studio system gave an answer that could not be processed.", true, ex);
            case ApiException api2:
                return FromStatus(api2.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Mindbody did not answer in time");
                return new StudioException(504, "The studio system did not answer in time.", true, ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody could not be reached");
                return new StudioException(503, "The studio system could not be reached.", true, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are missing or unusable");
                return new StudioException(503, "The studio system is not available right now.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio system is not available right now.", true, ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string? body, Exception ex)
    {
        var (code, message) = ReadError(body);
        _logger.LogWarning("Mindbody answered {Status} {Code}: {Message}", (int)status, code, message);
        var n = (int)status;
        if (n == 401 || n == 403 || n == 429 || n >= 500)
            return new StudioException(503, "The studio system is not available right now.", true, ex);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!;
        return new StudioException(n == 404 ? 404 : 422, reason, true, ex);
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Name.Equals("Error", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                    {
                        string? code = null, msg = null;
                        foreach (var q in p.Value.EnumerateObject())
                        {
                            if (q.Name.Equals("Code", StringComparison.OrdinalIgnoreCase)) code = q.Value.ToString();
                            if (q.Name.Equals("Message", StringComparison.OrdinalIgnoreCase) && q.Value.ValueKind == JsonValueKind.String)
                                msg = q.Value.GetString();
                        }
                        return (code, msg);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }
}
