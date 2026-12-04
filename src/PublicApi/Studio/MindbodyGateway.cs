using System;
using System.Collections.Generic;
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
/// The one place Mindbody calls go through: supplies SiteId and the staff token, renews a rejected
/// token once, and turns every SDK failure into a <see cref="StudioException"/> with a 4xx/5xx and a reason.
/// </summary>
public class MindbodyGateway
{
    private const int MaxPages = 20;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
    }

    /// <summary>Runs one Mindbody call. For a write, a lost connection raises <see cref="StudioUnknownOutcomeException"/>.</summary>
    public async Task<T> CallAsync<T>(Func<MindbodyPublicApiClient, string, string, CancellationToken, Task<T>> call,
        bool isWrite, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(ct, rejected);
                return await call(_client, _options.CurrentValue.SiteId!, token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode is HttpStatusCode.Unauthorized && attempt == 0 && token is not null)
            {
                // The staff token was refused before anything was done: renew it and try once more.
                _logger.LogWarning("Mindbody rejected the staff token (HTTP {Status}); renewing it", (int)ex.StatusCode);
                rejected = token;
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate((int)ex.StatusCode, ex.Error.ReadAsString(), ex);
            }
            catch (ResponseDeserializationException ex)
            {
                var status = (int)ex.StatusCode;
                _logger.LogError(ex, "Mindbody returned an unreadable body (HTTP {Status})", status);
                if (status is >= 200 and < 300)
                {
                    if (isWrite) throw new StudioUnknownOutcomeException(ex);
                    throw new StudioException(503, "The studio returned a response that could not be read.", "BadResponse", ex);
                }
                throw Translate(status, null, ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Mindbody could not be reached or timed out");
                if (isWrite) throw new StudioUnknownOutcomeException(ex);
                throw new StudioException(503, "The studio system is not answering. Please try again shortly.", "Unavailable", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are missing or were refused");
                throw new StudioException(503, "The studio system is temporarily unavailable.", "Unavailable", ex);
            }
        }
    }

    /// <summary>Reads every page (bounded). <paramref name="partial"/> is true when the page cap stopped the walk.</summary>
    public async Task<(List<TItem> Items, int Total, bool Partial)> ReadAllAsync<TItem>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<TItem>? Items, int? Total)>> page,
        CancellationToken ct, int limit = 100)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(offset, limit, ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += count;
            if (count == 0 || (total is not null && offset >= total.Value))
                return (all, total ?? all.Count, false);
        }
        _logger.LogWarning("A Mindbody list was cut short after {Pages} pages", MaxPages);
        return (all, Math.Max(all.Count + 1, 0), true);
    }

    private StudioException Translate(int status, string? body, Exception inner)
    {
        string? code = null, message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    if (e.TryGetProperty("Code", out var c)) code = c.ToString();
                    if (e.TryGetProperty("Message", out var m)) message = m.GetString();
                }
            }
            catch (JsonException) { /* not JSON (e.g. a gateway page) */ }
        }
        _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}, message {Message}", status, code, message);

        if (status is 401 or 403 or 429 || status >= 500)
            return new StudioException(503, "The studio system is temporarily unavailable.", code ?? "Unavailable", inner);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio could not carry out this request." : message!;
        return status switch
        {
            404 => new StudioException(404, reason, code, inner),
            409 => new StudioException(409, reason, code, inner),
            400 or 422 => new StudioException(422, reason, code, inner),
            _ => new StudioException(status is >= 400 and < 500 ? status : 502, reason, code, inner),
        };
    }
}
