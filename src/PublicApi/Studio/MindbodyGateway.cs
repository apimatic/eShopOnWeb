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
/// The one class that fronts the Mindbody SDK: the staff token, the total time budget, retry ownership
/// (writes are never resent by the SDK) and the translation of every SDK failure into <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    /// <summary>The whole-request bound: linked to the caller's own cancellation plus the total budget.</summary>
    public static CancellationTokenSource Budget(CancellationToken requestAborted, TimeSpan? budget = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget ?? RequestBudget);
        return cts;
    }

    /// <summary>A read: the SDK may resend it; a refused staff token is re-issued and the read repeated once.</summary>
    public Task<T> Read<T>(Func<string, RequestOptions, Task<T>> call, CancellationToken ct) =>
        Run(call, new RequestOptions { MaxRetries = 2 }, write: false, ct);

    /// <summary>A write: the SDK never resends it (MaxRetries = 0); a failure after sending is an unknown outcome.</summary>
    public Task<T> Write<T>(Func<string, RequestOptions, Task<T>> call, CancellationToken ct) =>
        Run(call, new RequestOptions { MaxRetries = 0 }, write: true, ct);

    private async Task<T> Run<T>(Func<string, RequestOptions, Task<T>> call, RequestOptions options, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = string.Empty;
            try
            {
                token = await _tokens.GetTokenAsync(ct);
                return await call(token, options);
            }
            catch (ApiException ex) when (attempt == 0 && token.Length > 0
                && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                // Mindbody refused our staff token (expired early / revoked): nothing was executed. Re-issue and retry once.
                _logger.LogWarning("Studio refused the staff token (HTTP {Status}); re-issuing", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OutcomeUnknownException)
            {
                throw Translate(ex, write, ct);
            }
        }
    }

    private Exception Translate(Exception ex, bool write, CancellationToken ct)
    {
        switch (ex)
        {
            case OperationCanceledException when ct.IsCancellationRequested:
                return new StudioException(504, "StudioTimeout", "The studio did not answer in time.", ex);

            case ApiException<RawError> api:
                return FromApi(api.StatusCode, api.Error, api);

            case ResponseDeserializationException de when (int)de.StatusCode >= 200 && (int)de.StatusCode < 300:
                _logger.LogWarning("Studio returned an unreadable success body");
                return write
                    ? new OutcomeUnknownException(de)
                    : new StudioException(502, "StudioUnavailable", "The studio returned an unreadable answer.", de);

            case ApiException api:
                // an error body that did not match its type, or an IssueToken refusal
                return FromApi(api.StatusCode, null, api);

            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning("Studio did not answer: {Type}", ex.GetType().Name);
                return write
                    ? new OutcomeUnknownException(ex)
                    : new StudioException(ex is SdkTimeoutException ? 504 : 502, "StudioUnavailable", "The studio did not answer.", ex);

            case AuthSchemeException:
                _logger.LogError(ex, "The studio API key is missing or could not be applied");
                return new StudioException(502, "StudioUnavailable", "The studio is not reachable right now.", ex);

            default:
                return ex;
        }
    }

    private StudioException FromApi(HttpStatusCode status, RawError? raw, Exception inner)
    {
        var code = "StudioRefused";
        var message = "The studio refused the request.";
        if (raw is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.ReadAsBytes());
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? code;
                    if (error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
                }
            }
            catch (JsonException)
            {
                // an HTML/plain body from a gateway: keep the generic reason
            }
        }

        var s = (int)status;
        _logger.LogWarning("Studio answered HTTP {Status} code {Code}", s, code);

        // Our own credentials or quota, or studio trouble: not the caller's fault.
        if (s == 401 || s == 403) return new StudioException(502, "StudioUnavailable", "The studio is not reachable right now.", inner);
        if (s == 429) return new StudioException(503, "StudioUnavailable", "The studio is busy; try again shortly.", inner);
        if (s == 408 || s == 504) return new StudioException(504, "StudioUnavailable", "The studio did not answer in time.", inner);
        if (s >= 500) return new StudioException(502, "StudioUnavailable", "The studio is not reachable right now.", inner);

        // The studio refused the request itself.
        if (s == 404 || code.EndsWith("NotFound", StringComparison.OrdinalIgnoreCase))
            return new StudioException(404, code, message, inner);
        return new StudioException(409, code, message, inner);
    }

    /// <summary>Pages through a list with a page cap; reports whether the walk finished.</summary>
    public static async Task<(List<TItem> Items, bool Complete)> ReadPages<TItem>(
        Func<int, int, Task<(IReadOnlyList<TItem>? Items, int? Total)>> fetchPage, int maxPages, CancellationToken ct, int pageSize = 100)
    {
        var all = new List<TItem>();
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = page * pageSize;
            var (items, total) = await fetchPage(offset, pageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count < pageSize || (total.HasValue && offset + count >= total.Value))
                return (all, true);
        }
        return (all, false);
    }
}
