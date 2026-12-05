using System;
using System.Collections.Generic;
using System.Linq;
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
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place every Mindbody call goes through. It adds the staff token, bounds each call with a total
/// budget, and turns every SDK failure into a <see cref="StudioException"/> (a 4xx with a reason where the
/// request cannot be carried out, 5xx only for faults on our side or on Mindbody's).
/// </summary>
public class MindbodyGateway
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    public const int PageSize = 100;
    public const int MaxPages = 20;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StudioTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens, IOptions<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        Client = client;
        SiteId = settings.Value.SiteId!;
        _tokens = tokens;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, null, ReadBudget, ct, write: false);

    /// <summary>A write: never resent by the SDK; a failure after the bytes left is reported as an unknown outcome.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, NoRetry, WriteBudget, ct, write: true);

    /// <summary>A read that settles an unknown outcome. It does not stop when the caller has gone away.</summary>
    public Task<T> SettleReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call) =>
        RunAsync(call, null, SettleBudget, CancellationToken.None, write: false);

    private async Task<T> RunAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, RequestOptions? options,
        TimeSpan budget, CancellationToken ct, bool write)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await _tokens.GetAsync(cts.Token);
                try
                {
                    return await call(token, options, cts.Token);
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    // The staff token was refused (expired or revoked early): renew once and send again.
                    _logger.LogWarning("Mindbody refused the staff token on {Method} {Uri}; renewing", ex.Method, ex.RequestUri?.AbsolutePath);
                    _tokens.Invalidate(token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Mindbody call exceeded its {Budget}s budget", budget.TotalSeconds);
            throw new StudioException(503, "The studio did not answer in time.", outcomeUnknown: write);
        }
        catch (StudioException)
        {
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Mindbody answered {Status} with a body that could not be read", status);
            if (status is >= 200 and < 300)
                throw new StudioException(503, "The studio's answer could not be read.", outcomeUnknown: write, inner: ex);
            throw FromStatus(status, null, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Mindbody call timed out: {Message}", ex.Message);
            throw new StudioException(503, "The studio did not answer in time.", outcomeUnknown: write, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("Mindbody call failed: {Message}", ex.Message);
            throw new StudioException(503, "The studio could not be reached.", outcomeUnknown: write, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials are missing or unusable");
            throw new StudioException(503, "The studio integration is not available.", inner: ex);
        }
    }

    private StudioException Translate(ApiException<RawError> ex)
    {
        string? code = null, message = null;
        try
        {
            using var doc = JsonDocument.Parse(ex.Error.ReadAsBytes());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            }
        }
        catch (JsonException)
        {
            // not JSON (a gateway page): only the status is known
        }

        _logger.LogWarning("Mindbody answered {Status} for {Method} {Uri}: code {Code}", (int)ex.StatusCode, ex.Method,
            ex.RequestUri?.AbsolutePath, code);
        return FromStatus((int)ex.StatusCode, code, message);
    }

    private static StudioException FromStatus(int status, string? code, string? message)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        switch (status)
        {
            case 401:
            case 403:
                // Our own credentials or permissions: the caller did nothing wrong and cannot fix it.
                return new StudioException(502, "The studio integration is not authorised.");
            case 408:
            case 425:
            case 429:
                return new StudioException(503, "The studio is busy, try again shortly.");
            case 404:
                return new StudioException(404, reason ?? "Not found at the studio.");
            case 409:
                return new StudioException(409, reason ?? "Conflicts with the studio's records.");
            case >= 400 and < 500:
                var already = code != null && (code.Contains("Already", StringComparison.OrdinalIgnoreCase) ||
                                               code.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));
                return new StudioException(already ? 409 : status, reason ?? "The studio refused the request.");
            case 503:
                return new StudioException(503, "The studio is unavailable.");
            default:
                return new StudioException(502, "The studio failed to process the request.");
        }
    }

    /// <summary>
    /// Reads every page (limit/offset) up to <see cref="MaxPages"/>. <c>Truncated</c> says the cap cut the list short.
    /// </summary>
    public async Task<(List<TItem> Items, bool Truncated)> ReadAllAsync<TPage, TItem>(
        Func<string, int, int, RequestOptions?, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, PaginationResponse?> pagination,
        CancellationToken ct)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var currentOffset = offset;
            var response = await ReadAsync((token, options, c) => fetch(token, PageSize, currentOffset, options, c), ct);
            var batch = items(response) ?? Array.Empty<TItem>();
            all.AddRange(batch);
            var total = pagination(response)?.TotalResults;
            offset += PageSize;
            var finished = batch.Count == 0 || (total.HasValue ? all.Count >= total.Value : batch.Count < PageSize);
            if (finished)
                return (all, false);
        }

        return (all, true);
    }
}
