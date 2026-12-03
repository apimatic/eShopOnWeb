using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls the Mindbody SDK and converts its failures. Every request record gets the configured
/// site id and the staff token (an empty token header makes the SDK throw), writes never retry in the SDK, and
/// every failure kind has one mapping to a caller-facing status.
/// </summary>
public sealed class StudioGateway
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StaffTokenService _tokens;
    private readonly ILogger<StudioGateway> _logger;
    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenService tokens, IOptions<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    /// <summary>A read. <paramref name="call"/> receives the staff token and the per-call options.</summary>
    public Task<T> ReadAsync<T>(Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) => RunAsync(call, null, false, ct);

    /// <summary>A write: the SDK never resends it; a lost connection surfaces as <see cref="StudioAmbiguousWriteException"/>.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions?, Task<T>> call, CancellationToken ct) => RunAsync(call, NoRetry, true, ct);

    /// <summary>For the one site-less operation (GetSites): the site id travels as a header.</summary>
    public RequestOptions WithSiteHeader() => new() { Headers = new[] { new HeaderParam("SiteId", SiteId) } };

    private async Task<T> RunAsync<T>(Func<string, RequestOptions?, Task<T>> call, RequestOptions? options, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, options);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && (int)ex.StatusCode == 401)
            {
                // The token was refused: nothing was processed, so one reissue-and-retry is safe even for a write.
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                string? body = null;
                try { body = ex.Error.ReadAsString(); } catch (Exception) { /* the body is optional */ }
                throw Map((int)ex.StatusCode, body, write, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                if ((int)ex.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError("Mindbody 2xx body could not be read ({Target}).", ex.TargetType.Name);
                    if (write) throw new StudioAmbiguousWriteException("The studio service answered with a response that could not be read.", ex);
                    throw StudioException.Unavailable("The studio service returned a response that could not be processed.", ex);
                }
                throw Map((int)ex.StatusCode, null, write, ex);
            }
            catch (SdkConnectionException ex) // includes SdkTimeoutException
            {
                _logger.LogWarning("Mindbody call failed without an answer: {Type}", ex.GetType().Name);
                if (write) throw new StudioAmbiguousWriteException("The studio service did not answer.", ex);
                throw StudioException.Unavailable("The studio service did not answer in time.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError("Mindbody credentials could not be applied.");
                throw StudioException.Unavailable("The studio service is temporarily unavailable.", ex);
            }
        }
    }

    private Exception Map(int status, string? body, bool write, Exception inner)
    {
        var (code, reason) = ReadError(body);
        _logger.LogWarning("Mindbody refused a call: HTTP {Status} code {Code}", status, code);

        if (status is 401 or 403) return StudioException.Unavailable("The studio service is temporarily unavailable.", inner); // OUR credentials/permissions
        if (status == 429) return StudioException.Unavailable("The studio service is busy, try again shortly.", inner);       // OUR quota
        if (status >= 500)
        {
            if (write) return new StudioAmbiguousWriteException("The studio service failed while processing the request.", inner);
            return StudioException.Unavailable("The studio service is temporarily unavailable.", inner);
        }
        if (status == 404) return StudioException.NotFound(reason ?? "The studio could not find that.");
        return StudioException.Unprocessable(reason ?? "The studio refused the request.");
    }

    private static (string? Code, string? Message) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { /* not JSON (a gateway page): no reason */ }
        return (null, null);
    }
}
