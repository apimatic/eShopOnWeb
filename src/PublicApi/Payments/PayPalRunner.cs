using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure presented to our own caller: carries a caller-safe message, never SDK text or card data.</summary>
public class PaymentException : Exception
{
    public int Status { get; }
    public PaymentException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

/// <summary>A PayPal-side failure. <see cref="OutcomeUnknown"/> means the write may still have landed.</summary>
public sealed class PayPalFailure : PaymentException
{
    public int? PayPalStatus { get; }
    public string? DebugId { get; }
    public bool OutcomeUnknown { get; }
    /// <summary>Provider error name and issue codes (never card data).</summary>
    public string? Detail { get; }
    public PayPalFailure(int callerStatus, string message, int? payPalStatus, string? debugId, bool unknown, Exception? inner, string? detail = null)
        : base(callerStatus, message, inner)
    {
        PayPalStatus = payPalStatus; DebugId = debugId; OutcomeUnknown = unknown; Detail = detail;
    }
}

/// <summary>Single home for the call budget and for turning SDK exceptions into <see cref="PayPalFailure"/>.</summary>
public sealed partial class PayPalRunner
{
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private readonly ILogger<PayPalRunner> _logger;

    public PayPalRunner(ILogger<PayPalRunner> logger) { _logger = logger; }

    /// <summary>A read: also stops when the caller hangs up.</summary>
    public Task<T> Read<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct) =>
        Run(operation, call, write: false, ct);

    /// <summary>A write: runs on the budget alone, so a hang-up never cuts it after PayPal may have acted.</summary>
    public Task<T> Write<T>(string operation, Func<CancellationToken, Task<T>> call) =>
        Run(operation, call, write: true, CancellationToken.None);

    private async Task<T> Run<T>(string operation, Func<CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex)          // ApiException<TError> and ResponseDeserializationException
        {
            var status = (int)ex.StatusCode;
            var debugId = ex.Headers is { } h && h.TryGetValues("Paypal-Debug-Id", out var v) ? v.FirstOrDefault() : null;
            var isDeserialization = ex is ResponseDeserializationException;
            var unknown = write && status is >= 200 and < 300;
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status}, debug_id {DebugId}{Deser}", operation, status, debugId, isDeserialization ? " (unreadable body)" : "");
            // 401/403 = our credentials, 429 = our quota: not the caller's problem.
            var caller = status switch
            {
                400 or 409 or 422 => status,
                401 or 403 => 502,
                429 => 503,
                _ => 502
            };
            var detail = ExtractDetail(ex);
            _logger.LogWarning("PayPal {Operation} detail: {Detail}", operation, detail);
            var msg = caller is 400 or 409 or 422
                ? $"PayPal refused the request ({operation}, HTTP {status}){(detail != null ? ": " + detail : "")}."
                : "The payment provider is unavailable or returned an unreadable answer.";
            throw new PayPalFailure(caller, msg, status, debugId, unknown, ex, detail);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out", operation);
            throw new PayPalFailure(504, "The payment provider did not answer in time." + (write ? " The outcome is unknown; repeat the request." : ""), null, null, write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failure", operation);
            throw new PayPalFailure(502, "The payment provider could not be reached." + (write ? " The outcome is unknown; repeat the request." : ""), null, null, write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were rejected or missing");
            throw new PayPalFailure(502, "The payment provider rejected this application's credentials.", null, null, false, ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new PayPalFailure(504, "The payment provider did not answer within the call budget." + (write ? " The outcome is unknown; repeat the request." : ""), null, null, write, null);
        }
    }
}

/// <summary>Callers of one key take turns inside this process. Nothing is stored, so nothing can go stale.</summary>
public sealed class KeyedTurns
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<IDisposable> Wait(string key, CancellationToken ct)
    {
        var s = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await s.WaitAsync(ct);
        return new Releaser(s);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _s;
        public Releaser(SemaphoreSlim s) { _s = s; }
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }
}
