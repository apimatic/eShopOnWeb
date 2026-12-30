using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Thin boundary around the Maxio SDK: one error ladder, the retries-off options every write passes,
/// and the call budget. Every SDK call of the app goes through <see cref="Read{T}"/> or <see cref="Write{T}"/>.
/// </summary>
public sealed class MaxioGateway
{
    /// <summary>Every write passes this: the SDK never resends it.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(60) };

    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    // Holder flowing down the async call chain; the client-wide hook stores the body of an error response in it.
    private sealed class ErrorBody { public string? Text; }
    private static readonly AsyncLocal<ErrorBody?> Current = new();

    public static SdkHook CaptureErrorBodyHook() => SdkHook.OnResponse(async (res, _, ct) =>
    {
        var holder = Current.Value;
        if (holder is null || res.IsSuccessStatusCode || res.Content is null) return;
        try { holder.Text = await res.Content.ReadAsStringAsync(ct); } catch { /* reason is best effort */ }
    });

    private readonly ILogger<MaxioGateway> _logger;
    public MaxioAdvancedBillingClient Client { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    /// <summary>Token for reads: the caller's abort token plus the total budget.</summary>
    public static CancellationTokenSource ReadScope(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Token for writes: the budget only, so a hang-up never cuts a write after the provider may have acted.</summary>
    public static CancellationTokenSource WriteScope() => new(Budget);

    public async Task<T> Read<T>(string operation, Func<Task<T>> call)
    {
        var holder = new ErrorBody();
        Current.Value = holder;
        try { return await call(); }
        catch (Exception ex) when (ex is not BillingException) { throw Translate(operation, ex, holder, writeOutcomeUnknown: false); }
    }

    /// <summary>
    /// A write, sent once. After a dropped connection or timeout, <paramref name="reconcile"/> runs once:
    /// a match is the success; no match is a 5xx saying the outcome is unknown.
    /// </summary>
    public async Task<T> Write<T>(string operation, Func<Task<T>> call, Func<Task<T?>>? reconcile) where T : class
    {
        var holder = new ErrorBody();
        Current.Value = holder;
        try { return await call(); }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation}: connection failure on a write, outcome unknown", operation);
            if (reconcile is not null)
            {
                T? found;
                try { found = await Read(operation + ".reconcile", reconcile); }
                catch (BillingException) { found = null; }
                if (found is not null) return found;
            }
            throw new BillingException(502, "The billing provider did not answer; the outcome of the request is unknown. Check the subscription before trying again.", ex);
        }
        catch (Exception ex) when (ex is not BillingException) { throw Translate(operation, ex, holder, writeOutcomeUnknown: true); }
    }

    public async Task<T> WriteOrReread<T>(string operation, Func<Task<T>> call, Func<Task<T?>> reread, Func<BillingException, bool> refusalSaysExists) where T : class
    {
        try { return await Write(operation, call, reread); }
        catch (BillingException ex) when (refusalSaysExists(ex))
        {
            var found = await Read(operation + ".reread", reread);
            if (found is not null) return found;
            throw;
        }
    }

    private BillingException Translate(string operation, Exception ex, ErrorBody holder, bool writeOutcomeUnknown)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                {
                    var status = (int)rde.StatusCode;
                    _logger.LogError(rde, "Maxio {Operation}: unreadable response (HTTP {Status}) trace={Reason}", operation, status, rde.TargetType.Name);
                    if (status is >= 200 and < 300)
                        return new BillingException(502, "The billing provider returned a response that could not be processed" + (writeOutcomeUnknown ? "; the outcome of the request is unknown." : "."), rde);
                    return Map(operation, status, holder, rde);
                }
            case ApiException api:
                return Map(operation, (int)api.StatusCode, holder, api);
            case SdkTimeoutException to:
                _logger.LogError(to, "Maxio {Operation}: timeout", operation);
                return new BillingException(504, "The billing provider did not answer in time.", to);
            case SdkConnectionException conn:
                _logger.LogError(conn, "Maxio {Operation}: provider unreachable", operation);
                return new BillingException(502, "The billing provider is unreachable.", conn);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation}: credentials missing or not applied", operation);
                return new BillingException(502, "The billing provider is not available.", auth);
            case OperationCanceledException when !writeOutcomeUnknown:
                return new BillingException(504, "The request was cancelled or exceeded its time budget.", ex);
            case OperationCanceledException:
                return new BillingException(504, "The request exceeded its time budget; the outcome of the request is unknown.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected failure", operation);
                return new BillingException(500, "Unexpected billing error.", ex);
        }
    }

    private BillingException Map(string operation, int status, ErrorBody holder, Exception inner)
    {
        var reason = Reason(holder.Text);
        // Our credentials or our quota: the caller did nothing wrong and cannot fix it.
        if (status is 401 or 403)
        {
            _logger.LogError("Maxio {Operation}: provider rejected our credentials (HTTP {Status})", operation, status);
            return new BillingException(502, "The billing provider is not available.", inner);
        }
        if (status == 429)
        {
            _logger.LogWarning("Maxio {Operation}: rate limited", operation);
            return new BillingException(503, "The billing provider is temporarily unavailable.", inner);
        }
        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio {Operation}: HTTP {Status} {Reason}", operation, status, reason);
            return new BillingException(status == 404 ? 404 : status, reason ?? $"The billing provider refused the request (HTTP {status}).", inner);
        }
        _logger.LogError("Maxio {Operation}: provider error HTTP {Status} {Reason}", operation, status, reason);
        return new BillingException(502, "The billing provider failed to process the request.", inner);
    }

    private static string? Reason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Collect(doc.RootElement, null, parts);
            if (parts.Count > 0) return Trim(string.Join("; ", parts));
        }
        catch (JsonException) { }
        return null;
    }

    private static void Collect(JsonElement e, string? name, List<string> parts)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(name is null || name == "errors" ? e.GetString()! : $"{name}: {e.GetString()}");
                break;
            case JsonValueKind.Array:
                foreach (var i in e.EnumerateArray()) Collect(i, name, parts);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject()) Collect(p.Value, p.Name, parts);
                break;
        }
    }

    private static string Trim(string s) => s.Length <= 400 ? s : s[..400];
}
