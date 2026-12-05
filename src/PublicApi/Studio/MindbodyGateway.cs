using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Hooks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What one SDK call needs: the staff token, per-call options, and what the wire told us about time formats.</summary>
public sealed class CallContext
{
    public required string Token { get; init; }
    public required RequestOptions Options { get; init; }
    /// <summary>True when a response carried a date-time without a UTC offset (site local wall-clock).</summary>
    public bool WireTimesLackOffset { get; set; }
}

/// <summary>
/// The one place SDK failures become <see cref="StudioException"/>s (4xx with a reason for what the caller can act on,
/// 5xx for what they cannot) and the one place staff tokens, per-call budgets and paging are handled.
/// </summary>
public partial class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    private static readonly Regex WireTime = WireTimeRegex();
    private static readonly Regex HasOffset = HasOffsetRegex();

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly IOptionsMonitor<MindbodySettings> _settings;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The studio site every request addresses (never the SDK's own default of -99).</summary>
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Total budget for one app request (the mobile app retries on its own timeout).</summary>
    public static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    public Task<T> ReadAsync<T>(Func<CallContext, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, write: false, ct);

    /// <summary>A write: never resent by the SDK. Callers use <see cref="IsAmbiguous"/> on failures to settle the outcome.</summary>
    public Task<T> WriteAsync<T>(Func<CallContext, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, write: true, ct);

    private async Task<T> ExecuteAsync<T>(Func<CallContext, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(ct);
            CallContext? context = null;
            context = new CallContext
            {
                Token = token,
                Options = new RequestOptions
                {
                    MaxRetries = write ? 0 : 2,
                    Hooks = [SdkHook.OnResponse(async (response, _, hookCt) =>
                    {
                        if (response.Content is null) return;
                        await response.Content.LoadIntoBufferAsync();
                        var body = await response.Content.ReadAsStringAsync(hookCt);
                        foreach (Match m in WireTime.Matches(body))
                        {
                            if (!HasOffset.IsMatch(m.Groups["v"].Value)) context!.WireTimesLackOffset = true;
                        }
                    })],
                },
            };

            try
            {
                return await call(context, ct);
            }
            catch (ApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // The staff token was refused before anything was processed: take a new one and go again, once.
                _logger.LogWarning("Studio refused the staff token; issuing a new one");
                _tokens.Invalidate(token);
            }
            catch (Exception e) when (e is not StudioException)
            {
                if (write && IsAmbiguous(e, ct))
                    throw new UnknownOutcomeException("The studio may have processed the write.", e);
                throw Translate(e, ct);
            }
        }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(ct);
        }
        catch (Exception e) when (e is not StudioException)
        {
            throw Translate(e, ct);
        }
    }

    /// <summary>Walks every page; never returns a partial list (answers 422 when the range is too large to read in full).</summary>
    public async Task<List<TItem>> ReadAllAsync<TPage, TItem>(
        Func<CallContext, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, int?> total,
        CancellationToken ct,
        Action<CallContext>? onContext = null)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var pages = 0; pages < MaxPages; pages++)
        {
            CallContext? seen = null;
            var page = await ReadAsync((c, t) => { seen = c; return fetch(c, offset, PageSize, t); }, ct);
            if (seen != null) onContext?.Invoke(seen);
            var batch = items(page) ?? [];
            all.AddRange(batch);
            offset += batch.Count;
            var totalResults = total(page);
            if (batch.Count == 0 || (totalResults is int n ? offset >= n : batch.Count < PageSize))
                return all;
        }

        throw new StudioException((HttpStatusCode)422, "That request covers too many results to read in full; narrow it and try again.");
    }

    public StudioException Translate(Exception e, CancellationToken ct)
    {
        switch (e)
        {
            case StudioException s:
                return s;
            case UnknownOutcomeException u:
                return new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.", u);
            case OperationCanceledException when ct.IsCancellationRequested:
                return new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.", e);
            case ApiException api:
                return FromApi(api);
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(e, "Studio did not answer");
                return new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time; try again.", e);
            case AuthSchemeException:
                _logger.LogError(e, "Studio credentials are not usable");
                return new StudioException(HttpStatusCode.InternalServerError, "The studio integration is not configured.", e);
            default:
                _logger.LogError(e, "Unexpected failure calling the studio");
                return new StudioException(HttpStatusCode.BadGateway, "The studio request failed.", e);
        }
    }

    /// <summary>True when the failure leaves a write's outcome unknown (it may have reached the studio).</summary>
    public static bool IsAmbiguous(Exception e, CancellationToken ct) =>
        e is UnknownOutcomeException or SdkTimeoutException or SdkConnectionException
        || (e is OperationCanceledException && ct.IsCancellationRequested)
        || (e is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices })
        || (e is ApiException { StatusCode: >= HttpStatusCode.InternalServerError } and not ResponseDeserializationException)
        || (e is ApiException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests });

    private StudioException FromApi(ApiException api)
    {
        string? code = null;
        string? message = null;
        if (api is ApiException<RawError> raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    code = err.TryGetProperty("Code", out var c) ? c.GetString() : null;
                    message = err.TryGetProperty("Message", out var m) ? m.GetString() : null;
                }
            }
            catch (Exception)
            {
                // body was not the studio's JSON error shape; the status alone decides
            }
        }

        _logger.LogWarning("Studio answered {Status} (code {Code}) for {Method} {Uri}",
            (int)api.StatusCode, code, api.Method, api.RequestUri?.AbsolutePath);

        var status = (int)api.StatusCode;
        return status switch
        {
            // Our credentials/quota, not the caller's mistake.
            401 or 403 => new StudioException(HttpStatusCode.BadGateway, "The studio rejected the integration's credentials.", api),
            429 => new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is busy; try again shortly.", api),
            >= 200 and < 300 => new StudioException(HttpStatusCode.BadGateway, "The studio sent a response that could not be read.", api),
            >= 400 and < 500 => new StudioException(
                status == 404 ? HttpStatusCode.NotFound : status == 409 ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest,
                string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!, api),
            _ => new StudioException(HttpStatusCode.BadGateway, "The studio is unavailable; try again.", api),
        };
    }

    [GeneratedRegex("\"(?:StartDateTime|EndDateTime|BookableEndDateTime)\"\\s*:\\s*\"(?<v>[^\"]*T[^\"]*)\"")]
    private static partial Regex WireTimeRegex();

    [GeneratedRegex("(Z|[+-]\\d{2}:?\\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex HasOffsetRegex();
}
