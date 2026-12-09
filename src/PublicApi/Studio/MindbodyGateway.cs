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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody calls go through: supplies the staff token and site id, applies the
/// retry policy (reads may be resent by the SDK, writes never are) and turns every SDK failure into
/// a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public sealed class MindbodyGateway
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StaffTokenProvider _tokens;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IConfiguration configuration, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _configuration = configuration;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The configured site id, read from configuration rather than baked into code.</summary>
    public string SiteId => _configuration[$"{MindbodyOptions.SectionName}:SiteId"]!;

    public Task<T> ReadAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, call, null, write: false, ct);

    /// <summary>A write: never resent by the SDK; a lost connection surfaces as <see cref="StudioUnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, call, NoRetry, write: true, ct);

    private async Task<T> RunAsync<T>(string operation, Func<string, RequestOptions?, Task<T>> call,
        RequestOptions? options, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, options);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && ((int)ex.StatusCode == 401 || (int)ex.StatusCode == 403))
            {
                // The token was rejected before the request was processed: mint a new one and send once more.
                _logger.LogWarning("{Operation}: staff token rejected (HTTP {Status}); re-issuing", operation, (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(operation, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "{Operation}: unreadable response (HTTP {Status})", operation, (int)ex.StatusCode);
                if (write && (int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
                    throw new StudioUnknownOutcomeException($"{operation}: response unreadable", ex);
                throw new StudioException(502, "The studio system returned a response that could not be processed.", inner: ex);
            }
            catch (SdkConnectionException ex)   // includes SdkTimeoutException
            {
                _logger.LogError(ex, "{Operation}: no usable answer from the studio system", operation);
                if (write)
                    throw new StudioUnknownOutcomeException($"{operation}: outcome unknown", ex);
                throw new StudioException(ex is SdkTimeoutException ? 504 : 503, "The studio system did not answer in time.", inner: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "{Operation}: studio credentials are not usable", operation);
                throw new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
            }
        }
    }

    private StudioException Translate(string operation, ApiException<RawError> ex)
    {
        var status = (int)ex.StatusCode;
        string? code = null, message = null;
        try
        {
            using var doc = JsonDocument.Parse(ex.Error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                if (err.TryGetProperty("Code", out var c)) code = c.ToString();
                if (err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
            }
        }
        catch (JsonException) { /* body was not JSON: use the generic reason */ }

        _logger.LogWarning("{Operation}: Mindbody answered HTTP {Status}, error code {Code}", operation, status, code);

        if (status == 401 || status == 403 || status == 429 || status >= 500)
            return new StudioException(status == 429 ? 503 : 502, "The studio system is temporarily unavailable.", code, ex);
        if (status == 404)
            return new StudioException(404, message ?? "The studio could not find that item.", code, ex);

        return new StudioException(422, message ?? "The studio system refused the request.", code, ex);
    }
}
