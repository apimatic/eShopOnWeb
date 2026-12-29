using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure with a caller-meaningful HTTP status (mapped by ExceptionMiddleware).</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }
    public PaymentException(int statusCode, string message, string? code = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>Callers of one key take turns inside this process; PayPal's own records (and request ids) settle the rest.</summary>
public sealed class KeyedTurns
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> body)
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try { return await body(); }
        finally { turn.Release(); }
    }
}

public static class PayPalCall
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Runs one PayPal operation on its own total budget (never the caller's abort token, so a hung-up caller does
    /// not cut a write PayPal is already carrying out). A write whose connection drops is replayed once with the
    /// same PayPal-Request-Id, which PayPal answers with the original result.
    /// </summary>
    public static async Task<T> RunAsync<T>(ILogger logger, string operation, bool write, Func<CancellationToken, Task<T>> call)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var cts = new CancellationTokenSource(Budget);
            try
            {
                return await call(cts.Token);
            }
            catch (SdkConnectionException ex) when (write && attempt == 1)
            {
                logger.LogWarning("PayPal {Operation}: connection failed ({Reason}); outcome unknown, replaying with the same request id", operation, ex.GetType().Name);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentException(504, $"PayPal {operation}: no usable response ({ex.GetType().Name}); the outcome is unknown, repeat the same request.", "PAYPAL_UNAVAILABLE", ex);
            }
            catch (AuthSchemeException ex)
            {
                logger.LogError(ex, "PayPal {Operation}: credentials rejected or missing", operation);
                throw new PaymentException(502, "Payment provider is unavailable.", "PAYPAL_AUTH", ex);
            }
            catch (ResponseDeserializationException ex)
            {
                logger.LogError("PayPal {Operation}: unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
                throw new PaymentException(502, "The payment provider returned a response that could not be processed.", "PAYPAL_BAD_RESPONSE", ex);
            }
            catch (ApiException ex)
            {
                var err = Extract(ex);
                var status = (int)ex.StatusCode;
                logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} {DebugId}", operation, status, err?.Name, err?.DebugId);
                var issue = err?.Details is { Count: > 0 } d ? d[0].Issue : null;
                var code = issue ?? err?.Name;
                var msg = err is null ? $"PayPal {operation} failed (HTTP {status})." : $"PayPal {operation} failed: {err.Message} ({code})";
                var mapped = status is 401 or 403 or >= 500 ? 502 : status == 429 ? 503 : status == 404 ? 404 : status == 409 ? 409 : 422;
                throw new PaymentException(mapped, msg, code, ex);
            }
        }
    }

    /// <summary>The typed PayPal error body of the operations whose refusals we inspect.</summary>
    public static PayPalServerSdk.Models.Error? Extract(ApiException ex)
    {
        PayPalServerSdk.Models.Error? e = null;
        _ = ex switch
        {
            ApiException<CreateOrderError> a => a.Error.TryGetError(out e),
            ApiException<AuthorizeOrderError> a => a.Error.TryGetError(out e),
            ApiException<CaptureAuthorizedPaymentError> a => a.Error.TryGetError(out e),
            ApiException<ReauthorizePaymentError> a => a.Error.TryGetError(out e),
            ApiException<VoidPaymentError> a => a.Error.TryGetError(out e),
            ApiException<RefundCapturedPaymentError> a => a.Error.TryGetError(out e),
            ApiException<GetAuthorizedPaymentError> a => a.Error.TryGetError(out e),
            ApiException<GetCapturedPaymentError> a => a.Error.TryGetError(out e),
            ApiException<GetOrderError> a => a.Error.TryGetError(out e),
            ApiException<GetRefundError> a => a.Error.TryGetError(out e),
            _ => false,
        };
        return e;
    }

    public static bool Is(HttpStatusCode s, params int[] codes) => Array.IndexOf(codes, (int)s) >= 0;
}
