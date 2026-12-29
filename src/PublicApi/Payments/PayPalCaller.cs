using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What PayPal said went wrong; carries identifiers only - never request bodies or card data.</summary>
public sealed record ErrorInfo(string? Name, string? Message, string? DebugId, string? Issue);

/// <summary>A PayPal call that did not succeed. <see cref="UnknownOutcome"/> means PayPal may have acted.</summary>
public sealed class PayPalFailure : Exception
{
    public int? Status { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public bool UnknownOutcome { get; }
    public string Operation { get; }

    public PayPalFailure(string operation, int? status, ErrorInfo? info, bool unknownOutcome, Exception? inner)
        : base($"PayPal {operation} failed" + (status is null ? "" : $" with HTTP {status}") + (info?.Issue is null ? "" : $" ({info.Issue})"), inner)
    {
        Operation = operation;
        Status = status;
        Issue = info?.Issue;
        DebugId = info?.DebugId;
        UnknownOutcome = unknownOutcome;
    }

    public bool IsAuthOrConfig => Status is 401 or 403 || Inner is AuthSchemeException;
    private Exception? Inner => InnerException;

    public bool IssueContains(string text) =>
        Issue?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// The single place SDK exceptions become our own failure type, so every call site handles failures the same way.
/// </summary>
public sealed class PayPalCaller
{
    private readonly ILogger<PayPalCaller> _log;

    public PayPalCaller(ILogger<PayPalCaller> log) => _log = log;

    public static ErrorInfo? Info(PayPalServerSdk.Models.Error? e) => e is null ? null
        : new ErrorInfo(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    public static ErrorInfo? Info(PayPalServerSdk.Models.ErrorPaymentMethodTokens? e) => e is null ? null
        : new ErrorInfo(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    /// <summary>Run an operation whose error is the typed <typeparamref name="TErr"/> (Case A).</summary>
    public async Task<T> Run<T, TErr>(string op, Func<Task<T>> call, Func<TErr, ErrorInfo?> info, CancellationToken ct)
        where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            throw Failed(op, (int)ex.StatusCode, info(ex.Error), false, ex);
        }
        catch (Exception ex) when (ex is not ApiException<TErr>)
        {
            throw Translate(op, ex, ct);
        }
    }

    /// <summary>Run an operation that throws <c>ApiException&lt;RawError&gt;</c> (Case B).</summary>
    public async Task<T> RunRaw<T>(string op, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Failed(op, (int)ex.StatusCode, null, false, ex);
        }
        catch (Exception ex)
        {
            throw Translate(op, ex, ct);
        }
    }

    private PayPalFailure Translate(string op, Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case PayPalFailure pf:
                return pf;
            case ResponseDeserializationException rde:
                // 2xx: the call may have succeeded and its result cannot be read -> unknown outcome.
                return Failed(op, (int)rde.StatusCode, null, (int)rde.StatusCode is >= 200 and < 300, rde);
            case ApiException api:
                return Failed(op, (int)api.StatusCode, null, false, api);
            case SdkConnectionException conn: // includes SdkTimeoutException
                return Failed(op, null, null, true, conn);
            case AuthSchemeException auth:
                return Failed(op, 401, null, false, auth);
            case OperationCanceledException oce when ct.IsCancellationRequested:
                return Failed(op, null, null, true, oce);
            default:
                throw ex is OperationCanceledException ? ex : new InvalidOperationException($"Unexpected failure calling PayPal {op}.", ex);
        }
    }

    private PayPalFailure Failed(string op, int? status, ErrorInfo? info, bool unknown, Exception inner)
    {
        // Identifiers only: never log request bodies, card fields or links.
        _log.LogWarning("PayPal {Operation} failed: status={Status} issue={Issue} debugId={DebugId} unknownOutcome={Unknown}",
            op, status, info?.Issue, info?.DebugId, unknown);
        return new PayPalFailure(op, status, info, unknown, inner);
    }

    /// <summary>Caller-safe exception for a PayPal failure the operation cannot settle.</summary>
    public static PaymentException ToPaymentException(PayPalFailure f, string what)
    {
        if (f.UnknownOutcome)
            return new PaymentException(504, "paypal_outcome_unknown",
                $"{what}: PayPal did not answer in time, so the outcome is not known yet. Repeat the same request; it is safe to repeat.", f);
        if (f.IsAuthOrConfig)
            return new PaymentException(502, "paypal_unavailable", $"{what}: the payment provider is unavailable.", f);
        if (f.Status is 429 or >= 500 or null)
            return new PaymentException(503, "paypal_unavailable", $"{what}: the payment provider is temporarily unavailable.", f);
        if (f.Status == 404)
            return new PaymentException(409, "paypal_not_found", $"{what}: PayPal has no record of it ({f.Issue}).", f);
        return new PaymentException(422, "paypal_rejected", $"{what}: PayPal rejected the request ({f.Issue ?? "see debug id " + f.DebugId}).", f);
    }
}
