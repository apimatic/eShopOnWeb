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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal, through the PayPal Server SDK. Every SDK failure leaves here as a
/// <see cref="PayPalFailure"/> (status, PayPal issue codes, debug id, whether the outcome is unknown).
/// Request bodies (which carry card data) are never logged.
/// </summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---- Vault ----------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(PaymentTokenRequest body, string? requestId, CancellationToken ct) =>
        Call("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId }, cancellationToken: ct));

    public Task<PaymentTokenResponse> GetPaymentToken(string id, CancellationToken ct) =>
        Call("GetPaymentToken", () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = id }, cancellationToken: ct));

    public Task DeletePaymentToken(string id, CancellationToken ct) =>
        Call("DeletePaymentToken", async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = id }, cancellationToken: ct);
            return true;
        });

    // ---- Orders ---------------------------------------------------------------------------------

    public Task<Order> CreateOrder(OrderRequest body, string requestId, CancellationToken ct) =>
        Call("CreateOrder", () => _client.Orders.CreateOrder(
            new CreateOrderRequest { Body = body, PayPalRequestId = requestId, Prefer = Representation }, cancellationToken: ct));

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string orderId, string requestId, CancellationToken ct) =>
        Call("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest { Id = orderId, PayPalRequestId = requestId, Prefer = Representation }, cancellationToken: ct));

    public Task<Order> GetOrder(string orderId, CancellationToken ct) =>
        Call("GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = orderId }, cancellationToken: ct));

    // ---- Payments -------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Call("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct));

    public Task<PaymentAuthorization> Reauthorize(string authorizationId, Money amount, string requestId, CancellationToken ct) =>
        Call("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(
            new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = amount }
            }, cancellationToken: ct));

    public Task<CapturedPayment> Capture(string authorizationId, string requestId, CancellationToken ct) =>
        Call("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { FinalCapture = true }
            }, cancellationToken: ct));

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Call("GetCapturedPayment", () => _client.Payments.GetCapturedPayment(
            new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct));

    public Task<PaymentAuthorization> Void(string authorizationId, string requestId, CancellationToken ct) =>
        Call("VoidPayment", () => _client.Payments.VoidPayment(
            new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Representation },
            cancellationToken: ct));

    public Task<Refund> RefundCapture(string captureId, Money amount, string requestId, CancellationToken ct) =>
        Call("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = amount }
            }, cancellationToken: ct));

    public Task<Refund> GetRefund(string refundId, CancellationToken ct) =>
        Call("GetRefund", () => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct));

    // ---- Transaction search ----------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize, CancellationToken ct) =>
        Call("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(
            new SearchTransactionsRequest { StartDate = start, EndDate = end, Page = page, PageSize = pageSize }, cancellationToken: ct));

    // ---- Error boundary --------------------------------------------------------------------------

    private async Task<T> Call<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx with an unreadable body: PayPal answered, we cannot see what it did -> unknown outcome.
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw Fail(operation, (int)ex.StatusCode, [], null, ambiguous: ok, ex);
        }
        catch (ApiException ex)
        {
            var (issues, debugId) = Describe(ex);
            var status = (int)ex.StatusCode;
            throw Fail(operation, status, issues, debugId, ambiguous: status >= 500, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            throw Fail(operation, 0, [], null, ambiguous: true, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Fail(operation, 401, ["AUTH_CONFIGURATION"], null, ambiguous: false, ex);
        }
    }

    private PayPalFailure Fail(string operation, int status, IReadOnlyList<string> issues, string? debugId, bool ambiguous, Exception ex)
    {
        // Operation, status and PayPal's debug id only: never the request or ErrorDetails.Value.
        _logger.LogWarning("PayPal {Operation} failed: status {Status}, issues [{Issues}], debug id {DebugId}, ambiguous {Ambiguous}",
            operation, status, string.Join(",", issues), debugId, ambiguous);
        return new PayPalFailure(operation, status, issues, debugId, ambiguous, ex);
    }

    private static (IReadOnlyList<string> Issues, string? DebugId) Describe(ApiException ex)
    {
        static (IReadOnlyList<string>, string?) FromError(Error? e) =>
            e is null ? ([], null) : (e.Details?.Select(d => d.Issue).Append(e.Name).ToList() ?? [e.Name], e.DebugId);
        static (IReadOnlyList<string>, string?) FromVault(ErrorPaymentMethodTokens? e) =>
            e is null ? ([], null) : (e.Details?.Select(d => d.Issue).Append(e.Name).ToList() ?? [e.Name], e.DebugId);

        switch (ex)
        {
            case ApiException<CreateOrderError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<AuthorizeOrderError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<CaptureAuthorizedPaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<ReauthorizePaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<VoidPaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<RefundCapturedPaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<GetAuthorizedPaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<GetCapturedPaymentError> a when a.Error.TryGetError(out var e): return FromError(e);
            case ApiException<CreatePaymentTokenError> a when a.Error.TryGetErrorPaymentMethodTokens(out var e): return FromVault(e);
            default: return ([], null);
        }
    }
}
