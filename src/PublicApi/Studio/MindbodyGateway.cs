using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls the studio: adds the staff token, re-issues it when the studio rejects it, and turns
/// every SDK failure into either a <see cref="StudioException"/> (a status and a reason) or, for a write whose
/// connection failed, <see cref="StudioOutcomeUnknownException"/> so the caller can settle what happened.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Writes are sent at most once by the SDK; the app reconciles instead of resending.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MindbodyTokenService _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.SiteId;
    private readonly MindbodySettings _settings;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, MindbodyTokenService tokens, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>Calls the studio with the staff token (the SDK request records carry it as <c>Authorization</c>).</summary>
    public Task<T> ReadAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, write: false, call, ct);

    public Task<T> WriteAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, write: true, call, ct);

    private async Task<T> RunAsync<T>(string operation, bool write, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        for (var attempt = 0; ; attempt++)
        {
            string token = string.Empty;
            try
            {
                token = await _tokens.GetAsync(ct);
                var result = await call(token, ct);
                _logger.LogInformation("Studio {Operation} ok in {Ms} ms", operation, (int)(DateTime.UtcNow - started).TotalMilliseconds);
                return result;
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // A 401 means nothing was done: drop the token and send once more with a fresh one.
                await _tokens.InvalidateAsync(token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw Translate(operation, write, ex);
            }
        }
    }

    private Exception Translate(string operation, bool write, Exception ex)
    {
        switch (ex)
        {
            case StudioException:
            case StudioOutcomeUnknownException:
                return ex;

            case ApiException<RawError> api:
                return FromStatus(operation, api.StatusCode, Describe(api.Error), ex);

            case ResponseDeserializationException deser when (int)deser.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Studio {Operation} answered with a body that could not be read", operation);
                return write
                    ? new StudioOutcomeUnknownException($"The studio's answer to {operation} could not be read.", ex)
                    : new StudioException(HttpStatusCode.BadGateway, "The studio sent an answer the app could not read.", ex);

            case ApiException apiBase:
                return FromStatus(operation, apiBase.StatusCode, null, ex);

            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio {Operation} got no usable answer", operation);
                return write
                    ? new StudioOutcomeUnknownException($"The studio did not answer {operation} in time.", ex)
                    : new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time. Try again.", ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio connection is not configured.", ex);

            default:
                _logger.LogError(ex, "Studio {Operation} failed unexpectedly", operation);
                return new StudioException(HttpStatusCode.BadGateway, "The studio call failed.", ex);
        }
    }

    private StudioException FromStatus(string operation, HttpStatusCode status, string? reason, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("Studio {Operation} refused with {Status}: {Reason}", operation, code, reason);
        if (code is 401 or 403)
        {
            // Our own credentials or permissions: the shopper can do nothing about it.
            return new StudioException(HttpStatusCode.BadGateway, $"The studio refused the app's access ({reason ?? code.ToString()}).", ex);
        }
        if (code == 429)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is busy. Try again shortly.", ex);
        if (code >= 500)
            return new StudioException(HttpStatusCode.BadGateway, "The studio is unavailable. Try again shortly.", ex);

        var mapped = code switch
        {
            404 => HttpStatusCode.NotFound,
            409 => HttpStatusCode.Conflict,
            _ => (HttpStatusCode)422,
        };
        return new StudioException(mapped, reason ?? "The studio refused the request.", ex);
    }

    public static string? Describe(RawError error)
    {
        try
        {
            var model = error.ReadAsJson<ApiErrorResponseModel>();
            var message = model?.Error?.Message;
            var code = model?.Error?.Code;
            if (!string.IsNullOrWhiteSpace(message))
                return string.IsNullOrWhiteSpace(code) ? message : $"{message} ({code})";
        }
        catch (Exception)
        {
            // not the studio's error shape: fall through
        }
        var text = error.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
    }
}
