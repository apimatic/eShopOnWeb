using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>A request this app cannot carry out: becomes a 4xx (or 5xx for provider trouble) with a reason.</summary>
public sealed class MaxioFailure : Exception
{
    public MaxioFailure(int status, string reason, bool unknownOutcome = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Reason = reason;
        UnknownOutcome = unknownOutcome;
    }

    public int Status { get; }
    public string Reason { get; }

    /// <summary>True when the write may have been applied by Maxio (timeout, dropped connection, 5xx).</summary>
    public bool UnknownOutcome { get; }
}

/// <summary>
/// The only place that calls the Maxio SDK. Applies one 30 s budget per request, at most 4 concurrent calls
/// (Maxio's per-site limit) and translates every SDK failure into a <see cref="MaxioFailure"/>.
/// </summary>
public class MaxioGateway : IDisposable
{
    private static readonly SemaphoreSlim Concurrency = new(4);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly IHttpContextAccessor _http;
    private readonly CancellationTokenSource _budget = new(Budget);

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger, IHttpContextAccessor http)
    {
        _client = client;
        _logger = logger;
        _http = http;
    }

    public void Dispose() => _budget.Dispose();

    /// <summary>Calls an operation whose error case is RawError (no typed error body).</summary>
    public Task<T> CallAsync<T>(string operation, Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call) =>
        RunAsync(operation, call, TranslateApi<RawError>(_ => null));

    /// <summary>Calls an operation with a typed error; <paramref name="body"/> picks the typed body that explains a refusal.</summary>
    public Task<T> CallAsync<T, TError>(string operation, Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<TError, object?> body) where TError : ApiError =>
        RunAsync(operation, call, TranslateApi(body));

    private async Task<T> RunAsync<T>(string operation, Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<Exception, MaxioFailure?> translate)
    {
        var requestAborted = _http.HttpContext?.RequestAborted ?? CancellationToken.None;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, requestAborted);
        try
        {
            await Concurrency.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioFailure(504, "Maxio did not answer in time.");
        }

        try
        {
            return await call(_client, linked.Token);
        }
        catch (OperationCanceledException) when (_budget.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded its time budget", operation);
            throw new MaxioFailure(504, "Maxio did not answer in time.", true);
        }
        catch (Exception ex) when (ex is not MaxioFailure && translate(ex) is { } failure)
        {
            if (failure.Status >= 500) _logger.LogError(ex, "Maxio {Operation} failed ({Status})", operation, failure.Status);
            else _logger.LogWarning("Maxio {Operation} refused: {Status} {Reason}", operation, failure.Status, failure.Reason);
            throw failure;
        }
        finally
        {
            Concurrency.Release();
        }
    }

    private static Func<Exception, MaxioFailure?> TranslateApi<TError>(Func<TError, object?> body) =>
        ex => ex switch
        {
            ApiException<TError> api => FromStatus((int)api.StatusCode, Describe(api, body), false),
            ResponseDeserializationException de => FromStatus((int)de.StatusCode, null, (int)de.StatusCode is >= 200 and < 300),
            SdkTimeoutException t => new MaxioFailure(504, "Maxio did not answer in time.", true, t),
            SdkConnectionException c => new MaxioFailure(503, "Maxio is unreachable.", true, c),
            AuthSchemeException a => new MaxioFailure(502, "The billing service credentials were not accepted.", false, a),
            _ => null,
        };

    private static string? Describe<TError>(ApiException<TError> api, Func<TError, object?> body)
    {
        try
        {
            var typed = body(api.Error);
            switch (typed)
            {
                case ErrorListResponse1 list when list.Errors.Count > 0:
                    return string.Join("; ", list.Errors);
                case ErrorArrayMapResponse1 map when map.Errors is { Count: > 0 }:
                    return string.Join("; ", map.Errors.SelectMany(kv => kv.Value.ValueKind == JsonValueKind.Array
                        ? kv.Value.EnumerateArray().Select(v => $"{kv.Key}: {v.GetString()}")
                        : new[] { $"{kv.Key}: {kv.Value}" }).Distinct());
                case not null:
                    return Truncate(JsonSerializer.Serialize(typed, typed.GetType()));
            }

            if (api.Error is RawError raw) return Truncate(raw.ReadAsString());
            if (api.Error is ApiError ae && ae.TryGetRawError(out var r)) return Truncate(r.ReadAsString());
        }
        catch (Exception)
        {
            // the reason is best-effort; the status still tells the caller what happened
        }
        return null;
    }

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static MaxioFailure FromStatus(int status, string? detail, bool successBodyUnreadable)
    {
        if (successBodyUnreadable)
            return new MaxioFailure(502, "Maxio answered, but the response could not be read.", true);

        return status switch
        {
            404 => new MaxioFailure(404, detail ?? "Maxio does not know that resource."),
            422 => new MaxioFailure(422, detail ?? "Maxio refused the request."),
            400 or 409 or 410 => new MaxioFailure(status, detail ?? "Maxio refused the request."),
            401 or 403 => new MaxioFailure(502, "The billing service credentials were not accepted."),
            429 => new MaxioFailure(503, "The billing service is busy; try again shortly."),
            >= 500 => new MaxioFailure(502, "The billing service failed.", true),
            _ => new MaxioFailure(502, "The billing service refused the request."),
        };
    }
}
