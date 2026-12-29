using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A PayPal failure translated for the caller; keeps what PayPal said for flow decisions.</summary>
public sealed class PayPalApiException : PaymentException
{
    public PayPalApiException(int callerStatus, string message, int? providerStatus, IReadOnlyList<string> issues, Exception inner)
        : base(callerStatus, message, issues.Count > 0 ? issues[0] : null, inner)
    {
        ProviderStatus = providerStatus;
        Issues = issues;
    }

    public int? ProviderStatus { get; }
    public IReadOnlyList<string> Issues { get; }
    public bool Unknown404 => ProviderStatus == 404;
}

/// <summary>
/// The one place SDK failures become <see cref="PaymentException"/>s, and the one place a call gets its total time budget.
/// Reads are bounded by the request abort token; writes run on the budget alone, so a caller hanging up
/// never cuts a write PayPal may already be carrying out. A write whose connection dies is sent once more with the
/// same PayPal-Request-Id, which PayPal answers with the original outcome.
/// </summary>
public sealed class PayPalCaller
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<PayPalCaller> _logger;

    public PayPalCaller(ILogger<PayPalCaller> logger) => _logger = logger;

    public Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken requestAborted = default)
        => RunAsync(operation, call, requestAborted, retryOnUnknownOutcome: false);

    /// <summary>For writes that carry a PayPal-Request-Id (so a resend is answered with the original result).</summary>
    public Task<T> WriteAsync<T>(string operation, Func<CancellationToken, Task<T>> call)
        => RunAsync(operation, call, CancellationToken.None, retryOnUnknownOutcome: true);

    private async Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken outer, bool retryOnUnknownOutcome)
    {
        var scope = PayPalCallScope.Begin();
        for (var attempt = 1; ; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            cts.CancelAfter(Budget);
            try
            {
                return await call(cts.Token);
            }
            catch (ApiException ex)
            {
                // includes ApiException<TError> for every operation and ResponseDeserializationException
                throw Translate(operation, ex, scope.LastFailure);
            }
            catch (SdkConnectionException ex) when (retryOnUnknownOutcome && attempt == 1 && !outer.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "PayPal {Operation}: connection lost, outcome unknown; resending with the same request id", operation);
            }
            catch (SdkTimeoutException ex)
            {
                throw new PayPalApiException(504, $"PayPal did not answer in time ({operation}); the outcome may be unknown, repeat the request.", null, Array.Empty<string>(), ex);
            }
            catch (SdkConnectionException ex)
            {
                throw new PayPalApiException(502, $"PayPal could not be reached ({operation}); the outcome may be unknown, repeat the request.", null, Array.Empty<string>(), ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "PayPal credentials were rejected or missing");
                throw new PayPalApiException(502, "The payment provider rejected this application's credentials.", null, Array.Empty<string>(), ex);
            }
            catch (OperationCanceledException ex) when (!outer.IsCancellationRequested)
            {
                throw new PayPalApiException(504, $"PayPal call {operation} exceeded its time budget; the outcome may be unknown, repeat the request.", null, Array.Empty<string>(), ex);
            }
        }
    }

    private PayPalApiException Translate(string operation, ApiException ex, PayPalFailureInfo? info)
    {
        var provider = (int)ex.StatusCode;
        var issues = (IReadOnlyList<string>?)info?.Issues ?? Array.Empty<string>();
        var detail = info == null ? string.Empty
            : $" ({info.Name}{(issues.Count > 0 ? ": " + string.Join(", ", issues) : string.Empty)}{(string.IsNullOrEmpty(info.Message) ? string.Empty : " - " + info.Message)}; PayPal debug id {info.DebugId})";

        _logger.LogWarning("PayPal {Operation} failed with provider status {Status}{Detail}", operation, provider, detail);

        var (status, text) = provider switch
        {
            401 or 403 => (502, "The payment provider rejected this application's request (credentials or permissions)."),
            429 => (503, "The payment provider is rate limiting; try again shortly."),
            409 => (409, $"PayPal refused the operation because of the payment's current state{detail}."),
            404 => (404, $"PayPal does not know the referenced payment object{detail}."),
            400 => (400, $"PayPal rejected the request{detail}."),
            422 => (422, $"PayPal declined the operation{detail}."),
            >= 500 => (502, $"The payment provider failed{detail}."),
            _ => (502, $"The payment provider returned an unexpected answer ({provider}){detail}.")
        };
        // an unreadable 2xx body means the outcome is unknown
        if (ex is ResponseDeserializationException && provider is >= 200 and < 300)
            (status, text) = (502, $"PayPal answered {operation} but the answer could not be read; the outcome is unknown.");
        return new PayPalApiException(status, text, provider, issues, ex);
    }
}
