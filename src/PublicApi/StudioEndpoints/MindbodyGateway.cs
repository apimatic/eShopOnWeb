using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What one Mindbody call needs: the client, the configured site, the staff token and per-call options.</summary>
public readonly record struct MindbodyCall(MindbodyPublicApiClient Client, string SiteId, string Token, RequestOptions Options, CancellationToken Ct);

/// <summary>
/// The one place Mindbody calls are made and Mindbody/SDK failures become <see cref="StudioException"/>s.
/// A rejected token is replaced once; writes are never resent by the SDK.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IConfiguration configuration, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _configuration = configuration;
        _logger = logger;
    }

    public Task<T> Read<T>(Func<MindbodyCall, Task<T>> operation, CancellationToken ct) => Run(operation, write: false, ct);

    public Task<T> Write<T>(Func<MindbodyCall, Task<T>> operation, CancellationToken ct) => Run(operation, write: true, ct);

    private async Task<T> Run<T>(Func<MindbodyCall, Task<T>> operation, bool write, CancellationToken ct)
    {
        var retriedAuth = false;
        while (true)
        {
            var token = await _tokens.GetAsync(ct);
            var siteId = MindbodySettings.Read(_configuration).SiteId!;
            // Writes are POSTs the SDK would resend on 408/425/429/503; the app's own claims own write retries.
            var options = write ? new RequestOptions { MaxRetries = 0 } : new RequestOptions();
            try
            {
                return await operation(new MindbodyCall(_client, siteId, token, options, ct));
            }
            catch (ApiException ex) when (!retriedAuth && (int)ex.StatusCode is 401 or 403)
            {
                retriedAuth = true;
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                _logger.LogWarning("Mindbody call failed: {Failure}", Describe(ex));
                throw Translate(ex, write);
            }
        }
    }

    internal static string Describe(Exception ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            var (code, message) = ReadError(raw.Error);
            return $"HTTP {(int)raw.StatusCode} code={code} message={message}";
        }
        if (ex is ApiException api) return $"HTTP {(int)api.StatusCode} ({api.GetType().Name})";
        return ex.GetType().Name;
    }

    internal static StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus((int)raw.StatusCode, ReadError(raw.Error).Message, write, ex);
            case ApiException api:
                // Includes ResponseDeserializationException: a 2xx with an unreadable body may still have succeeded.
                return FromStatus((int)api.StatusCode, null, write, ex);
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time.", write, ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio system could not be reached.", write, ex);
            case AuthSchemeException:
                return new StudioException(502, "The studio integration is not configured.", false, ex);
            case OperationCanceledException:
                return new StudioException(504, "The studio request ran out of time.", write, ex);
            default:
                return new StudioException(502, "The studio system failed to process the request.", write, ex);
        }
    }

    private static StudioException FromStatus(int status, string? message, bool write, Exception inner)
    {
        if (status is >= 200 and < 300)
            return new StudioException(502, "The studio system returned a response that could not be read.", write, inner);
        if (status is 401 or 403)
            return new StudioException(502, "The studio system refused this application's credentials or permissions.", false, inner);
        if (status is 408 or 429)
            return new StudioException(503, "The studio system is busy; try again shortly.", write, inner);
        if (status >= 500)
            return new StudioException(502, "The studio system failed to process the request.", write, inner);
        // Any other 4xx: Mindbody refused this request; hand its reason back.
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!;
        return new StudioException(status == 404 ? 404 : status == 409 ? 409 : 422, reason, false, inner);
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}
