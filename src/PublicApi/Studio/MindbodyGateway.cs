using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one door to Mindbody: supplies the staff token and site id, owns the single error
/// translation, and keeps writes from being resent by the SDK.
/// </summary>
public class MindbodyGateway
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Read from the live configuration on every call, so a rotated value needs no restart.</summary>
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>A read: the SDK may resend it; a 401 re-issues the token once.</summary>
    public async Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct);
        try
        {
            try
            {
                return await call(token, null, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Mindbody rejected the staff token; issuing a new one");
                token = await _tokens.GetTokenAsync(ct, token);
                return await call(token, null, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(ex, write: false);
        }
    }

    /// <summary>A write: never resent by the SDK; an unclear outcome is reported so the caller can settle it.</summary>
    public async Task<T> WriteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct);
        try
        {
            return await call(token, NoRetry, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(ex, write: true);
        }
    }

    public StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                {
                    var status = (int)api.StatusCode;
                    var (code, message) = ReadError(api);
                    _logger.LogWarning("Mindbody refused a call with status {Status} code {Code}", status, code);
                    if (status >= 500) return write
                        ? new StudioUnknownOutcomeException("The studio service did not confirm the request.", ex)
                        : new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.", ex);
                    // our own credentials or quota: the caller did nothing wrong and cannot fix it
                    if (status is 401 or 403 or 429)
                        return new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.", ex);
                    if (api is ResponseDeserializationException && status < 400)
                        return write
                            ? new StudioUnknownOutcomeException("The studio service gave an unreadable answer.", ex)
                            : new StudioException(503, "upstream_unavailable", "The studio service gave an unreadable answer.", ex);
                    var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
                    return status switch
                    {
                        404 => new StudioException(404, code ?? "not_found", reason, ex),
                        409 => new StudioException(409, code ?? "conflict", reason, ex),
                        _ => new StudioException(422, code ?? "studio_refused", reason, ex),
                    };
                }
            case SdkConnectionException conn:
                _logger.LogWarning("Mindbody did not answer: {Kind}", conn.GetType().Name);
                return write
                    ? new StudioUnknownOutcomeException("The studio service did not answer.", ex)
                    : new StudioException(503, "upstream_timeout", "The studio service did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError("Mindbody credentials are missing or unusable");
                return new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(503, "upstream_unavailable", "The studio service is temporarily unavailable.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    string? msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code, msg);
                }
            }
        }
        catch (Exception) { /* a body that is not JSON carries no detail */ }
        return (null, null);
    }

    /// <summary>Walks pages of a read; reports whether the walk stopped at the page cap.</summary>
    public async Task<(List<T> Items, int? Total, bool Truncated)> PagedAsync<T>(
        Func<string, int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page,
        int maxPages, CancellationToken ct)
    {
        const int Limit = 100;
        var all = new List<T>();
        int? total = null;
        for (var i = 0; i < maxPages; i++)
        {
            var offset = i * Limit;
            var (items, t) = await ReadAsync((token, _, c) => page(token, Limit, offset, c), ct);
            total = t ?? total;
            if (items == null || items.Count == 0) return (all, total, false);
            all.AddRange(items);
            if (total.HasValue ? all.Count >= total.Value : items.Count < Limit) return (all, total, false);
        }
        return (all, total, true);
    }
}
