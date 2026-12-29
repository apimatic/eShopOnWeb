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
/// The only place that talks to PayPal. Every operation goes through <see cref="Invoke{T,TErr}"/>, the single
/// catch ladder that turns SDK failures into <see cref="PayPalCallException"/>. Card data passes through the
/// request objects and is never logged.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    private static string? FirstIssue(string? issue, string? field) => issue is null ? null : field is null ? issue : $"{issue} [{field}]";

    private record Detail(string? Name, string? Issue, string? Message, string? DebugId);

    private static Detail FromError(Error? e) =>
        e is null ? new Detail(null, null, null, null) : new Detail(e.Name, FirstIssue(e.Details?.FirstOrDefault()?.Issue, e.Details?.FirstOrDefault()?.Field), e.Message, e.DebugId);

    private static Detail FromTokens(ErrorPaymentMethodTokens? e) =>
        e is null ? new Detail(null, null, null, null) : new Detail(e.Name, FirstIssue(e.Details?.FirstOrDefault()?.Issue, e.Details?.FirstOrDefault()?.Field), e.Message, e.DebugId);

    private async Task<T> Invoke<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, Detail> pick, CancellationToken ct)
        where TErr : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(WriteBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var d = pick(ex.Error);
            _logger.LogWarning("PayPal {Op} refused: status={Status} name={Name} issue={Issue} debugId={DebugId}", op, (int)ex.StatusCode, d.Name, d.Issue, d.DebugId);
            throw new PayPalCallException($"{op} refused by PayPal ({(int)ex.StatusCode} {d.Name} {d.Issue}): {d.Message}", (int)ex.StatusCode, d.Name, d.Issue, d.DebugId, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogWarning("PayPal {Op} returned an unreadable body, status={Status}", op, (int)ex.StatusCode);
            throw new PayPalCallException($"{op}: unreadable PayPal response", (int)ex.StatusCode, null, null, null, success, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning("PayPal {Op} outcome unknown: {Type}", op, ex.GetType().Name);
            throw new PayPalCallException($"{op}: PayPal did not answer", null, null, null, null, true, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PayPalCallException($"{op}: timed out", null, null, null, null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal credentials missing or rejected for {Op}", op);
            throw new PayPalCallException("PayPal credentials missing or rejected", 401, null, null, null, false, ex);
        }
    }

    private const string Rep = "return=representation";

    // ----- Orders -----
    public Task<PayPalServerSdk.Models.Order> CreateOrder(string requestId, string currency, string value, string invoiceId, string customId, CancellationToken ct) =>
        Invoke<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", t => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new OrderRequest
            {
                Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new List<PurchaseUnitRequest>
                {
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = value },
                        InvoiceId = invoiceId,
                        CustomId = customId,
                    }
                }
            }
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string requestId, string paypalOrderId, CardRequest card, CancellationToken ct) =>
        Invoke<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = paypalOrderId,
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PayPalServerSdk.Models.Order> GetOrder(string paypalOrderId, CancellationToken ct) =>
        Invoke<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", t => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: t),
            e => FromError(e.TryGetError(out var x) ? x : null), ct);

    // ----- Payments -----
    public Task<PaymentAuthorization> GetAuthorizedPayment(string authId, CancellationToken ct) =>
        Invoke<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", t => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: t),
            e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PaymentAuthorization> ReauthorizePayment(string requestId, string authId, string currency, string value, CancellationToken ct) =>
        Invoke<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authId,
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = value } }
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<CapturedPayment> CaptureAuthorizedPayment(string requestId, string authId, string currency, string value, string invoiceId, CancellationToken ct) =>
        Invoke<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authId,
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = value },
                InvoiceId = invoiceId,
                FinalCapture = true,
            }
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PaymentAuthorization> VoidPayment(string requestId, string authId, CancellationToken ct) =>
        Invoke<PaymentAuthorization, VoidPaymentError>("VoidPayment", t => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authId,
            PayPalRequestId = requestId,
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PayPalServerSdk.Models.Refund> RefundCapturedPayment(string requestId, string captureId, string currency, string value, string customId, string invoiceId, CancellationToken ct) =>
        Invoke<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment", t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = value },
                CustomId = customId,
                InvoiceId = invoiceId,
            }
        }, cancellationToken: t), e => FromError(e.TryGetError(out var x) ? x : null), ct);

    public Task<CapturedPayment> GetCapturedPayment(string captureId, CancellationToken ct) =>
        Invoke<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            e => FromError(e.TryGetError(out var x) ? x : null), ct);

    // ----- Vault -----
    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, string customerId, PaymentTokenRequestCard card, CancellationToken ct) =>
        Invoke<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                Customer = new Customer { Id = customerId, MerchantCustomerId = customerId },
            }
        }, cancellationToken: t), e => FromTokens(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    public Task<PaymentTokenResponse> GetPaymentToken(string tokenId, CancellationToken ct) =>
        Invoke<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t),
            e => FromTokens(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    public Task DeletePaymentToken(string tokenId, CancellationToken ct) =>
        Invoke<bool, DeletePaymentTokenError>("DeletePaymentToken", async t =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t);
            return true;
        }, e => FromTokens(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    // ----- Transaction search (Case B: ApiException<RawError>) -----
    public async Task<SearchResponse> SearchTransactions(string startDate, string endDate, int page, CancellationToken ct)
    {
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = startDate,
                EndDate = endDate,
                Page = page,
                PageSize = 500,
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
            }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal SearchTransactions refused: status={Status}", (int)ex.StatusCode);
            throw new PayPalCallException($"SearchTransactions refused by PayPal ({(int)ex.StatusCode}): {Truncate(ex.Error.ReadAsString())}", (int)ex.StatusCode, null, null, null, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PayPalCallException("SearchTransactions: unreadable PayPal response", (int)ex.StatusCode, null, null, null, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PayPalCallException("SearchTransactions: PayPal did not answer", null, null, null, null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PayPalCallException("PayPal credentials missing or rejected", 401, null, null, null, false, ex);
        }
    }

    private static string Truncate(string s) => s.Length > 400 ? s[..400] : s;
}
