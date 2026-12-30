using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that calls the Maxio SDK and turns every SDK failure into a <see cref="BillingException"/>.
/// Reads keep the client's retries; writes (<see cref="Write{T}"/>) are sent exactly once.
/// </summary>
public sealed class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioAdvancedBillingClient Client { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public Task<T> Read<T>(string op, Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run(op, call, retries: false, ct);

    /// <summary>Every non-GET call goes through here: MaxRetries = 0, and the budget (not the caller's abort) bounds it.</summary>
    public Task<T> Write<T>(string op, Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call)
        => Run(op, call, retries: true, CancellationToken.None);

    private async Task<T> Run<T>(string op, Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call, bool retries, CancellationToken ct)
    {
        bool isWrite = retries;
        string? errorBody = null;
        string? requestId = null;
        var options = new RequestOptions
        {
            MaxRetries = isWrite ? 0 : null,
            Hooks =
            [
                SdkHook.OnResponse(async (res, _, token) =>
                {
                    if (res.Headers.TryGetValues("X-Request-Id", out var ids)) requestId = string.Join(",", ids);
                    if (!res.IsSuccessStatusCode && res.Content != null)
                    {
                        errorBody = await res.Content.ReadAsStringAsync(token);
                    }
                })
            ]
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var started = DateTime.UtcNow;
        try
        {
            var result = await call(Client, options, cts.Token);
            _logger.LogInformation("Maxio {Operation} ok in {Ms} ms", op, (DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Describe(errorBody, status);
            _logger.LogWarning("Maxio {Operation} answered {Status} (request {RequestId}): {Reason}", op, status, requestId, reason);
            // 2xx with an unreadable body: the write may have landed.
            if (status is >= 200 and < 300 || ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, $"Maxio answered but the result could not be read; the outcome of {op} is unknown.", isWrite, ex);
            if (status is 401 or 403)
                throw new BillingException(502, "The billing system is unavailable.", false, ex);
            if (status == 429)
                throw new BillingException(503, "The billing system is busy; try again shortly.", false, ex);
            if (status is >= 400 and < 500)
                throw new BillingException(status, reason, false, ex);
            throw new BillingException(502, "The billing system failed to carry out the request.", isWrite && status >= 500, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", op);
            throw new BillingException(504, isWrite ? $"The billing system did not answer; the outcome of {op} is unknown." : "The billing system did not answer in time.", isWrite, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failure", op);
            throw new BillingException(502, isWrite ? $"The billing system could not be reached; the outcome of {op} is unknown." : "The billing system could not be reached.", isWrite, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new BillingException(502, "The billing system is unavailable.", false, ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BillingException(504, isWrite ? $"The billing system did not answer; the outcome of {op} is unknown." : "The billing system did not answer in time.", isWrite);
        }
    }

    /// <summary>Pulls Maxio's own error text out of an error body; never an SDK type name.</summary>
    private static string Describe(string? body, int status)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var parts = new List<string>();
                Collect(doc.RootElement, parts);
                if (parts.Count > 0) return string.Join("; ", parts);
            }
            catch (JsonException) { }
            if (body.Length < 300 && !body.TrimStart().StartsWith('<')) return body.Trim();
        }
        return status switch
        {
            404 => "not found in the billing system",
            422 => "the billing system refused the request",
            _ => $"the billing system refused the request ({status})"
        };
    }

    private static void Collect(JsonElement e, List<string> parts)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                if (!string.IsNullOrWhiteSpace(e.GetString())) parts.Add(e.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var i in e.EnumerateArray()) Collect(i, parts);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Object || p.Value.ValueKind == JsonValueKind.Array)
                    {
                        var sub = new List<string>();
                        Collect(p.Value, sub);
                        var prefix = p.Name is "errors" or "error" ? "" : p.Name + ": ";
                        foreach (var s in sub) parts.Add(prefix + s);
                    }
                    else if (p.Value.ValueKind == JsonValueKind.String) Collect(p.Value, parts);
                }
                break;
        }
    }
}
