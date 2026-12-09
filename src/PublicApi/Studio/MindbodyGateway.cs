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
/// The one place that calls Mindbody with the staff token and turns SDK failures into
/// <see cref="StudioException"/>s (one ladder for every call).
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StudioTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The configured site; every request record must carry it (the SDK defaults to -99).</summary>
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A read: every failure is reported as a <see cref="StudioException"/>.</summary>
    public async Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await WriteAsync(call, ct);
        }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// A write: SDK exceptions are thrown raw so the caller can tell an unknown outcome from a refusal.
    /// A 401 (token refused, nothing executed) is retried once with a fresh token.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Studio refused the staff token (HTTP 401); re-issuing");
            _tokens.Invalidate(token);
            token = await _tokens.GetAsync(ct);
            return await call(token);
        }
    }

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                string? message = null;
                if (api is ApiException<RawError> raw)
                    message = ReadMessage(raw.Error);
                _logger.LogWarning("Studio call {Method} {Uri} failed with HTTP {Status}: {Message}",
                    api.Method, api.RequestUri, status, message);

                if (status == 401 || (status == 403 && message == null))
                    return new StudioException(502, "The studio service rejected this application's credentials.", ex);
                if (status == 429)
                    return new StudioException(503, "The studio service is busy, please try again shortly.", ex);
                if (status == 404)
                    return new StudioException(404, message ?? "The studio does not know that item.", ex);
                if (status is >= 400 and < 500)
                    return new StudioException(status == 400 ? 400 : 422, message ?? "The studio refused the request.", ex);
                return new StudioException(502, "The studio service failed to process the request.", ex);
            }
            case SdkTimeoutException:
                return new StudioException(503, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(503, "The studio service is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return new StudioException(503, "The studio service is not configured correctly.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio");
                return new StudioException(502, "The studio service failed to process the request.", ex);
        }
    }

    public static string? ReadMessage(RawError error)
    {
        try
        {
            var body = error.ReadAsJson<MindbodyPublicApi.Models.ApiErrorResponseModel>();
            var m = body?.Error?.Message;
            if (!string.IsNullOrWhiteSpace(m)) return m;
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return null;
    }
}
