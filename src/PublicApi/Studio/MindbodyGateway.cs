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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls the Mindbody SDK and turns every SDK failure into a <see cref="StudioException"/>
/// (the same ladder for every call): a provider 4xx stays a 4xx with its reason; our credentials, quota or
/// transport problems become 5xx; a write whose answer was lost is flagged <see cref="StudioFailure.Unknown"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        StaffTokenProvider tokens, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A call that needs no staff token.</summary>
    public async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        try
        {
            return await call(ct).ConfigureAwait(false);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write);
        }
    }

    /// <summary>A call made with the staff token; a rejected token is replaced once and the call repeated.</summary>
    public async Task<T> Staff<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        var token = await _tokens.GetAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                return await call(token, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // The token may have expired or been revoked. The studio system did not process the call.
                _logger.LogWarning("Studio staff token rejected ({Status}); issuing a new one.", (int)ex.StatusCode);
                token = await _tokens.GetAsync(ct, rejected: token).ConfigureAwait(false);
                return await call(token, ct).ConfigureAwait(false);
            }
        }
        catch (SdkException ex)
        {
            throw Translate(ex, write);
        }
    }

    private StudioException Translate(SdkException ex, bool write)
    {
        var lost = write ? StudioFailure.Unknown : StudioFailure.Unavailable;
        switch (ex)
        {
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var (code, message) = ReadError(api);
                _logger.LogWarning("Studio call {Method} {Path} answered {Status} code={Code}",
                    api.Method, api.RequestUri?.AbsolutePath, status, code);
                var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message;
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return new StudioException(502, "The studio system's answer could not be read.", lost, ex);
                if (status is 401 or 403)
                    return new StudioException(503, $"The studio system refused the app's credentials: {reason}",
                        StudioFailure.Unavailable, ex);
                if (status == 429)
                    return new StudioException(503, "The studio system is busy; try again shortly.", StudioFailure.Unavailable, ex);
                if (status is >= 400 and < 500 && status != 408)
                    return new StudioException(status, reason);
                return new StudioException(502, "The studio system is unavailable.", lost, ex);
            }
            case SdkTimeoutException:
                _logger.LogError("Studio call timed out: {Message}", ex.Message);
                return new StudioException(504, "The studio system did not answer in time.", lost, ex);
            case SdkConnectionException:
                _logger.LogError("Studio call could not complete: {Message}", ex.Message);
                return new StudioException(502, "The studio system could not be reached.", lost, ex);
            case AuthSchemeException:
                _logger.LogError("Studio API key is missing: {Message}", ex.Message);
                return new StudioException(503, "The studio system's API key is not configured.", StudioFailure.Unavailable, ex);
            default:
                _logger.LogError(ex, "Unexpected studio SDK failure");
                return new StudioException(502, "The studio system failed.", lost, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    string? Get(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    return (Get("Code"), Get("Message"));
                }
            }
        }
        catch (Exception)
        {
            // an unreadable error body only loses the detail
        }
        return (null, null);
    }
}
