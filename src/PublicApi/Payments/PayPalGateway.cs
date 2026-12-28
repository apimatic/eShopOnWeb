using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Sdk = PayPalServerSdk.Requests;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The one place that talks to PayPal through the PayPal Server SDK. Every failure leaves as a
/// <see cref="ProviderFailure"/> with a caller-safe message. Card data is only ever held in the request records
/// passed straight into the SDK; nothing here logs a request.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error plumbing

    private readonly record struct Info(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static Info Read(PayPalServerSdk.Models.Error? e) =>
        e is null ? default : new Info(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => i != null).Select(i => i!).ToList());

    private static Info Read(ErrorPaymentMethodTokens? e) =>
        e is null ? default : new Info(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => i != null).Select(i => i!).ToList());

    /// <summary>
    /// Writes run on the call budget alone (a caller that hangs up must not cut a write PayPal is carrying out);
    /// reads also stop when the caller goes away.
    /// </summary>
    private async Task<T> Call<T, TError>(string op, bool write, CancellationToken ct,
        Func<CancellationToken, Task<T>> call, Func<TError, Info> read)
        where TError : ApiError
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var info = read(ex.Error);
            Log(op, (int)ex.StatusCode, info);
            throw new ProviderFailure(op, (int)ex.StatusCode, info.Name, info.Message, info.DebugId, info.Issues, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var s = (int)ex.StatusCode;
            // an unreadable 2xx means the call may have succeeded: outcome unknown, never a plain failure
            _logger.LogWarning("PayPal {Operation}: unreadable response (status {Status})", op, s);
            throw new ProviderFailure(op, s, null, null, null, null, s is >= 200 and < 300, ex);
        }
        catch (ApiException ex)
        {
            var s = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {Operation}: status {Status}", op, s);
            throw new ProviderFailure(op, s, null, null, null, null, false, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning("PayPal {Operation}: no usable response ({Kind})", op, ex.GetType().Name);
            throw new ProviderFailure(op, null, null, null, null, null, write, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested || write)
        {
            _logger.LogWarning("PayPal {Operation}: call budget exhausted", op);
            throw new ProviderFailure(op, null, null, null, null, null, write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials missing or rejected", op);
            throw new ProviderFailure(op, 401, null, null, null, null, false, ex);
        }
    }

    private void Log(string op, int status, Info info) =>
        _logger.LogWarning("PayPal {Operation} refused: status {Status} name {Name} issues [{Issues}] debug_id {DebugId}",
            op, status, info.Name, string.Join(",", info.Issues), info.DebugId);

    // ---------------------------------------------------------------- orders

    public virtual Task<PayPalServerSdk.Models.Order> CreateOrder(string requestId, string amount, string currency, string customId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Order, CreateOrderError>("create order", true, ct, t => _client.Orders.CreateOrder(
            new Sdk.Orders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amount }
                        }
                    ]
                }
            }, NoRetry, t), e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<OrderAuthorizeResponse> AuthorizeOrder(string payPalOrderId, string requestId, CardRequest card, CancellationToken ct) =>
        Call<OrderAuthorizeResponse, AuthorizeOrderError>("authorize order", true, ct, t => _client.Orders.AuthorizeOrder(
            new Sdk.Orders.AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
            }, NoRetry, t), e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<PayPalServerSdk.Models.Order> GetOrder(string payPalOrderId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Order, GetOrderError>("get order", false, ct,
            t => _client.Orders.GetOrder(new Sdk.Orders.GetOrderRequest { Id = payPalOrderId }, cancellationToken: t),
            e => Read(e.TryGetError(out var x) ? x : null));

    // ---------------------------------------------------------------- payments

    public virtual Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Call<PaymentAuthorization, GetAuthorizedPaymentError>("get authorization", false, ct,
            t => _client.Payments.GetAuthorizedPayment(new Sdk.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<PaymentAuthorization> Reauthorize(string authorizationId, string requestId, string amount, string currency, CancellationToken ct) =>
        Call<PaymentAuthorization, ReauthorizePaymentError>("reauthorize payment", true, ct, t => _client.Payments.ReauthorizePayment(
            new Sdk.Payments.ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = amount } }
            }, NoRetry, t), e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<CapturedPayment> Capture(string authorizationId, string requestId, string amount, string currency, string invoiceId, CancellationToken ct) =>
        Call<CapturedPayment, CaptureAuthorizedPaymentError>("capture payment", true, ct, t => _client.Payments.CaptureAuthorizedPayment(
            new Sdk.Payments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = amount },
                    InvoiceId = invoiceId,
                    FinalCapture = true
                }
            }, NoRetry, t), e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Call<CapturedPayment, GetCapturedPaymentError>("get capture", false, ct,
            t => _client.Payments.GetCapturedPayment(new Sdk.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task Void(string authorizationId, string requestId, CancellationToken ct) =>
        Call<PaymentAuthorization?, VoidPaymentError>("void authorization", true, ct, async t =>
        {
            // PayPal answers a void with an empty body; the SDK types it as an authorization, so an
            // unreadable 2xx is settled by the caller re-reading the authorization.
            return await _client.Payments.VoidPayment(
                new Sdk.Payments.VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = "return=representation" },
                NoRetry, t);
        }, e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<PayPalServerSdk.Models.Refund> Refund(string captureId, string requestId, string amount, string currency,
        string customId, string? note, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("refund capture", true, ct, t => _client.Payments.RefundCapturedPayment(
            new Sdk.Payments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = amount },
                    CustomId = customId,
                    NoteToPayer = note
                }
            }, NoRetry, t), e => Read(e.TryGetError(out var x) ? x : null));

    public virtual Task<PayPalServerSdk.Models.Refund> GetRefund(string refundId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Refund, GetRefundError>("get refund", false, ct,
            t => _client.Payments.GetRefund(new Sdk.Payments.GetRefundRequest { RefundId = refundId }, cancellationToken: t),
            e => Read(e.TryGetError(out var x) ? x : null));

    // ---------------------------------------------------------------- vault

    public virtual Task<PaymentTokenResponse> CreatePaymentToken(string requestId, string merchantCustomerId, PaymentTokenRequestCard card, CancellationToken ct) =>
        Call<PaymentTokenResponse, CreatePaymentTokenError>("save card", true, ct, t => _client.Vault.CreatePaymentToken(
            new Sdk.Vault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new PayPalServerSdk.Models.Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource { Card = card }
                }
            }, NoRetry, t), e => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));

    public virtual Task<PaymentTokenResponse> GetPaymentToken(string tokenId, CancellationToken ct) =>
        Call<PaymentTokenResponse, GetPaymentTokenError>("get saved card", false, ct,
            t => _client.Vault.GetPaymentToken(new Sdk.Vault.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t),
            e => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));

    public virtual Task DeletePaymentToken(string tokenId, CancellationToken ct) =>
        Call<bool, DeletePaymentTokenError>("delete saved card", true, ct, async t =>
        {
            await _client.Vault.DeletePaymentToken(new Sdk.Vault.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t);
            return true;
        }, e => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));

    // ---------------------------------------------------------------- transaction search (Case B: RawError)

    public virtual async Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new Sdk.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = pageSize,
                BalanceAffectingRecordsOnly = "N",
                Fields = "transaction_info"
            }, cancellationToken: cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal transaction search refused: status {Status}", (int)ex.StatusCode);
            throw new ProviderFailure("transaction search", (int)ex.StatusCode, null, null, null, null, false, ex);
        }
        catch (ApiException ex)
        {
            throw new ProviderFailure("transaction search", (int)ex.StatusCode, null, null, null, null, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new ProviderFailure("transaction search", null, null, null, null, null, false, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new ProviderFailure("transaction search", 401, null, null, null, null, false, ex);
        }
    }
}
