using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What PayPal told us about a failed call (no card data is ever in here).</summary>
public sealed record FaultInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues)
{
    public static FaultInfo? From(PayPalServerSdk.Models.Error? e) =>
        e == null ? null : new FaultInfo(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());

    public static FaultInfo? From(PayPalServerSdk.Models.ErrorPaymentMethodTokens? e) =>
        e == null ? null : new FaultInfo(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());
}

/// <summary>
/// A PayPal call that did not succeed. <see cref="Answered"/> is true when PayPal answered with an error status;
/// false means the outcome is UNKNOWN (transport failure, timeout, unreadable body) and the write may have landed.
/// </summary>
public sealed class PayPalCallException : Exception
{
    public string Operation { get; }
    public bool Answered { get; }
    public HttpStatusCode? Status { get; }
    public FaultInfo? Fault { get; }

    public PayPalCallException(string operation, bool answered, HttpStatusCode? status, FaultInfo? fault, string message, Exception inner)
        : base(message, inner)
    {
        Operation = operation; Answered = answered; Status = status; Fault = fault;
    }

    public int StatusInt => Status.HasValue ? (int)Status.Value : 0;
    public bool HasIssue(params string[] issues) =>
        Fault != null && Fault.Issues.Any(i => issues.Any(x => string.Equals(i, x, StringComparison.OrdinalIgnoreCase)));
    public string Describe() =>
        $"{Operation}: HTTP {StatusInt} {Fault?.Name} {string.Join(",", Fault?.Issues ?? Array.Empty<string>())} (debug_id {Fault?.DebugId})".Trim();
}

/// <summary>The one place SDK failures become our own exception type, with a whole-call time budget.</summary>
public class PayPalCaller
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<PayPalCaller> _logger;
    public PayPalCaller(ILogger<PayPalCaller> logger) { _logger = logger; }

    public async Task<T> Run<T, TErr>(string operation, Func<TErr, FaultInfo?> readFault, Func<CancellationToken, Task<T>> call)
    {
        // The budget is the only bound on the whole call; it is deliberately not tied to the caller's abort token
        // so a hung-up client cannot cut a write that PayPal is already carrying out.
        using var cts = new CancellationTokenSource(Budget);
        var started = DateTime.UtcNow;
        try
        {
            var r = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} ok in {Ms} ms", operation, (DateTime.UtcNow - started).TotalMilliseconds);
            return r;
        }
        catch (ApiException<TErr> ex)
        {
            var fault = readFault(ex.Error);
            var pe = new PayPalCallException(operation, true, ex.StatusCode, fault, $"{operation} failed with HTTP {(int)ex.StatusCode}", ex);
            _logger.LogWarning("PayPal {Detail}", pe.Describe());
            throw pe;
        }
        catch (ApiException ex)   // ResponseDeserializationException or a mismatching error type
        {
            // 2xx with unreadable body => outcome unknown; otherwise PayPal answered with an error status.
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            var pe = new PayPalCallException(operation, !ok, ex.StatusCode, null, $"{operation} returned an unreadable response (HTTP {(int)ex.StatusCode})", ex);
            _logger.LogWarning("PayPal {Operation} unreadable response HTTP {Status}", operation, (int)ex.StatusCode);
            throw pe;
        }
        catch (SdkException ex)   // timeout / connection / auth
        {
            _logger.LogError("PayPal {Operation} unknown outcome: {Type}", operation, ex.GetType().Name);
            throw new PayPalCallException(operation, false, null, null, $"{operation}: PayPal could not be reached or did not answer ({ex.GetType().Name})", ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new PayPalCallException(operation, false, null, null, $"{operation}: PayPal did not answer within {Budget.TotalSeconds:0}s", ex);
        }
    }

    /// <summary>Case-B operations (RawError).</summary>
    public Task<T> RunRaw<T>(string operation, Func<CancellationToken, Task<T>> call) =>
        Run<T, RawError>(operation, e => new FaultInfo(null, SafeBody(e), null, Array.Empty<string>()), call);

    private static string? SafeBody(RawError e)
    {
        try { var s = e.ReadAsString(); return s.Length > 300 ? s[..300] : s; } catch { return null; }
    }
}
