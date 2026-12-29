using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// The only place that talks to the PayPal Server SDK. Every call goes through <see cref="Call{T,TErr}"/>, which turns the
/// SDK's exception family into one <see cref="PayPalCallException"/> carrying status, PayPal error identity and debug_id.
/// Request bodies are never logged (they can carry card data).
/// </summary>
public class PayPalApi
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalApi> _log;

    public PayPalApi(PayPalServerSdkClient client, ILogger<PayPalApi> log)
    {
        _client = client; _log = log;
    }

    // ---- error plumbing ------------------------------------------------------------------------------------------

    private static PayPalErrorInfo? From(PayPalServerSdk.Models.Error? e) =>
        e is null ? null : new PayPalErrorInfo(e.Name, e.Message, e.DebugId,
            (e.Details ?? Array.Empty<ErrorDetails>()).Select(d => d.Issue).ToList());

    private static PayPalErrorInfo? From(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new PayPalErrorInfo(e.Name, e.Message, e.DebugId,
            (e.Details ?? Array.Empty<ErrorDetailsPaymentMethodTokens>()).Select(d => d.Issue).ToList());

    private async Task<T> Call<T, TErr>(string op, Func<Task<T>> call, Func<TErr, PayPalErrorInfo?> extract) where TErr : class
    {
        try
        {
            var result = await call();
            _log.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            var info = extract(ex.Error);
            _log.LogWarning("PayPal {Operation} rejected: HTTP {Status} {ErrorName} issues=[{Issues}] debug_id={DebugId}",
                op, (int)ex.StatusCode, info?.Name, info is null ? "" : string.Join(",", info.Issues), info?.DebugId);
            throw new PayPalCallException(op, (int)ex.StatusCode, info, false, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError("PayPal {Operation} returned an unreadable body: HTTP {Status}", op, status);
            throw new PayPalCallException(op, status, null, status is >= 200 and < 300, false, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Operation} timed out after {Timeout}; outcome unknown", op, ex.Timeout);
            throw new PayPalCallException(op, null, null, true, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Operation} connection failure; outcome unknown", op);
            throw new PayPalCallException(op, null, null, true, false, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex.InnerException, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PayPalCallException(op, null, null, false, true, ex);
        }
    }

    // ---- orders --------------------------------------------------------------------------------------------------

    public Task<PayPalServerSdk.Models.Order> CreateAuthorizeOrder(string requestId, string invoiceId, Money amount,
        CardRequest card, CancellationToken ct) =>
        Call("CreateOrder", () => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderRequest
            {
                Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        CustomId = invoiceId,   // invoice_id is deliberately unset: PayPal rejects a reused invoice id per merchant
                        Amount = new AmountWithBreakdown { CurrencyCode = amount.CurrencyCode, Value = amount.Value }
                    }
                },
                PaymentSource = new PayPalServerSdk.Models.PaymentSource { Card = card }
            }
        }, cancellationToken: ct), (CreateOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string requestId, string payPalOrderId, CancellationToken ct) =>
        Call("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId, PayPalRequestId = requestId, Prefer = "return=representation"
        }, cancellationToken: ct), (AuthorizeOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PayPalServerSdk.Models.Order> GetOrder(string payPalOrderId, CancellationToken ct) =>
        Call("GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            (GetOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    // ---- payments ------------------------------------------------------------------------------------------------

    public Task<CapturedPayment> Capture(string requestId, string authorizationId, Money amount, CancellationToken ct) =>
        Call("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId, PayPalRequestId = requestId,
            // return=minimal omits seller_receivable_breakdown (fee / net); representation carries it.
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = amount, FinalCapture = true }
        }, cancellationToken: ct), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Call("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Call("GetCapturedPayment", () => _client.Payments.GetCapturedPayment(
                new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PaymentAuthorization> Reauthorize(string requestId, string authorizationId, Money amount, CancellationToken ct) =>
        Call("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = amount }
        }, cancellationToken: ct), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PaymentAuthorization> Void(string requestId, string authorizationId, CancellationToken ct) =>
        Call("VoidPayment", () => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = "return=representation"
        }, cancellationToken: ct), (VoidPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PayPalServerSdk.Models.Refund> Refund(string requestId, string captureId, Money amount, string customId, CancellationToken ct) =>
        Call("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId, PayPalRequestId = requestId, Prefer = "return=representation",
            Body = new RefundRequest { Amount = amount, CustomId = customId }
        }, cancellationToken: ct), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PayPalServerSdk.Models.Refund> GetRefund(string refundId, CancellationToken ct) =>
        Call("GetRefund", () => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            (GetRefundError e) => e.TryGetError(out var x) ? From(x) : null);

    // ---- vault ---------------------------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, PaymentTokenRequest body, CancellationToken ct) =>
        Call("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            Body = body, PayPalRequestId = requestId
        }, cancellationToken: ct), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);

    public Task<PaymentTokenResponse> GetPaymentToken(string tokenId, CancellationToken ct) =>
        Call("GetPaymentToken", () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
            (GetPaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);

    public Task DeletePaymentToken(string tokenId, CancellationToken ct) =>
        Call<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);

    /// <summary>All tokens PayPal holds for a customer (the API caps this at 5 x 10 pages = 50).</summary>
    public async Task<IReadOnlyList<PaymentTokenResponse>> ListCustomerPaymentTokens(string customerId, CancellationToken ct)
    {
        var all = new List<PaymentTokenResponse>();
        for (var page = 1; page <= 10; page++)
        {
            var r = await Call("ListCustomerPaymentTokens", () => _client.Vault.ListCustomerPaymentTokens(
                    new ListCustomerPaymentTokensRequest { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true },
                    cancellationToken: ct),
                (ListCustomerPaymentTokensError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);
            all.AddRange(r.PaymentTokens ?? Array.Empty<PaymentTokenResponse>());
            if (r.TotalPages is null || page >= r.TotalPages) break;
        }
        return all;
    }

    // ---- reporting -----------------------------------------------------------------------------------------------

    public async Task<SearchResponse> SearchTransactions(string start, string end, int page, CancellationToken ct)
    {
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start, EndDate = end, Page = page, PageSize = 500,
                Fields = "transaction_info", BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            var body = ex.Error.ReadAsString();
            _log.LogWarning("PayPal SearchTransactions rejected: HTTP {Status}", (int)ex.StatusCode);
            throw new PayPalCallException("SearchTransactions", (int)ex.StatusCode,
                new PayPalErrorInfo(null, body.Length > 300 ? body[..300] : body, null, Array.Empty<string>()), false, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PayPalCallException("SearchTransactions", (int)ex.StatusCode, null, false, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PayPalCallException("SearchTransactions", null, null, false, false, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PayPalCallException("SearchTransactions", null, null, false, true, ex);
        }
    }
}
