using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The one place that talks to PayPal (through the paypal-server-sdk). Translates every SDK failure into a
/// <see cref="PaymentException"/> with a caller-safe message; never logs request bodies (they carry card data).
/// Each call is bounded by a single total budget; writes do not follow the HTTP caller's abort token.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalOptions options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        Currency = options.Currency.Trim().ToUpperInvariant();
        _logger = logger;
    }

    public string Currency { get; }

    public static string FormatMoney(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    public static decimal ParseMoney(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private Money ToMoney(decimal amount) => new() { CurrencyCode = Currency, Value = FormatMoney(amount) };

    // ---- failure translation -------------------------------------------------------------------------------

    private sealed record Problem(string? Name, string? Message, string? DebugId, string? Issue);

    private static Problem? FromError(Error? e) =>
        e is null ? null : new Problem(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    private static Problem? FromVaultError(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new Problem(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    private async Task<T> Run<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, Problem?> problemOf)
        where TErr : ApiError
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var p = problemOf(ex.Error);
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} issue={Issue} debugId={DebugId}",
                op, (int)ex.StatusCode, p?.Name, p?.Issue, p?.DebugId);
            throw Translate(op, (int)ex.StatusCode, p, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, status);
            throw status is >= 200 and < 300
                ? new PaymentException(502, "paypal_unreadable_response", "PayPal answered but the response could not be read; the outcome is unknown.", outcomeUnknown: true, inner: ex)
                : Translate(op, status, null, ex);
        }
        catch (ApiException ex)
        {
            // A typed error for a different shape than expected (e.g. an undeclared status).
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status}", op, (int)ex.StatusCode);
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {Operation} timed out", op);
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} connection failure: {Type}", op, ex.InnerException?.GetType().Name);
            throw new PaymentException(502, "paypal_unreachable", "PayPal could not be reached; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal credentials were rejected or are missing ({Operation}): {Cause}", op, ex.InnerException?.Message);
            throw new PaymentException(502, "paypal_auth", "The payment provider is not available (merchant credentials).", inner: ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time; the outcome is unknown.", outcomeUnknown: true);
        }
    }

    private static PaymentException Translate(string op, int status, Problem? p, Exception inner)
    {
        var detail = p?.Message ?? $"PayPal rejected the request ({op}).";
        return status switch
        {
            // Our credentials / quota: the caller did nothing wrong.
            401 or 403 => new PaymentException(502, "paypal_auth", "The payment provider is not available (merchant credentials).", p?.DebugId, inner: inner),
            429 => new PaymentException(503, "paypal_busy", "The payment provider is temporarily busy; try again.", p?.DebugId, inner: inner),
            404 => new PaymentException(502, "paypal_not_found", $"PayPal does not know the referenced resource ({op}).", p?.DebugId, inner: inner) { Issue = p?.Issue },
            400 or 409 or 422 => new PaymentException(status == 409 ? 409 : 422, "paypal_rejected", detail, p?.DebugId, inner: inner) { Issue = p?.Issue },
            _ => new PaymentException(502, "paypal_error", $"The payment provider failed ({op}, HTTP {status}).", p?.DebugId, outcomeUnknown: status >= 500, inner: inner) { Issue = p?.Issue }
        };
    }

    // ---- orders --------------------------------------------------------------------------------------------

    public Task<Order> CreateOrder(int orderId, decimal total, string requestId) =>
        Run("CreateOrder", ct => _client.Orders.CreateOrder(new CreateOrderRequest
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
                        ReferenceId = "default",
                        CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                        Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatMoney(total) }
                    }
                ]
            }
        }, cancellationToken: ct), (CreateOrderError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string paypalOrderId, string requestId, CardRequest card) =>
        Run("AuthorizeOrder", ct => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = paypalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
        }, cancellationToken: ct), (AuthorizeOrderError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<Order> GetOrder(string paypalOrderId) =>
        Run("GetOrder", ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            (GetOrderError e) => FromError((e.TryGetError(out var x) ? x : null)));

    // ---- payments ------------------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string id) =>
        Run("GetAuthorizedPayment", ct => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = id }, cancellationToken: ct),
            (GetAuthorizedPaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<PaymentAuthorization> Reauthorize(string id, decimal amount, string requestId) =>
        Run("ReauthorizePayment", ct => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = id,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = ToMoney(amount) }
        }, cancellationToken: ct), (ReauthorizePaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<PaymentAuthorization> VoidAuthorization(string id, string requestId) =>
        Run("VoidPayment", ct => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = id,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, cancellationToken: ct), (VoidPaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<CapturedPayment> Capture(string authorizationId, decimal amount, string requestId) =>
        Run("CaptureAuthorizedPayment", ct => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = ToMoney(amount), FinalCapture = true }
        }, cancellationToken: ct), (CaptureAuthorizedPaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<CapturedPayment> GetCapture(string captureId) =>
        Run("GetCapturedPayment", ct => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            (GetCapturedPaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<Refund> RefundCapture(string captureId, decimal amount, string requestId, string customId) =>
        Run("RefundCapturedPayment", ct => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest { Amount = ToMoney(amount), CustomId = customId }
        }, cancellationToken: ct), (RefundCapturedPaymentError e) => FromError((e.TryGetError(out var x) ? x : null)));

    public Task<Refund> GetRefund(string refundId) =>
        Run("GetRefund", ct => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            (GetRefundError e) => FromError((e.TryGetError(out var x) ? x : null)));

    // ---- vault ---------------------------------------------------------------------------------------------

    public Task<SetupTokenResponse> CreateSetupToken(SetupTokenRequestCard card, string? existingCustomerId, string merchantCustomerId) =>
        Run("CreateSetupToken", ct => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
        {
            PayPalRequestId = Guid.NewGuid().ToString("N"),
            Body = new SetupTokenRequest
            {
                Customer = existingCustomerId is null
                    ? new Customer { MerchantCustomerId = merchantCustomerId }
                    : new Customer { Id = existingCustomerId },
                PaymentSource = new SetupTokenRequestPaymentSource { Card = card }
            }
        }, cancellationToken: ct), (CreateSetupTokenError e) => FromVaultError((e.TryGetErrorPaymentMethodTokens(out var x) ? x : null)));

    public Task<PaymentTokenResponse> CreatePaymentToken(string setupTokenId) =>
        Run("CreatePaymentToken", ct => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = "eshop-ptoken-" + setupTokenId,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Token = new VaultTokenRequest { Id = setupTokenId, Type = VaultTokenRequestType.SetupToken }
                }
            }
        }, cancellationToken: ct), (CreatePaymentTokenError e) => FromVaultError((e.TryGetErrorPaymentMethodTokens(out var x) ? x : null)));

    /// <summary>All of a customer's saved cards (PayPal caps the walk at 10 pages x 5).</summary>
    public async Task<(IReadOnlyList<PaymentTokenResponse> Tokens, bool Truncated, int? Total)> ListPaymentTokens(string customerId)
    {
        var all = new List<PaymentTokenResponse>();
        int? total = null;
        for (var page = 1; page <= 10; page++)
        {
            var current = page;
            var r = await Run("ListCustomerPaymentTokens", ct => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
            {
                CustomerId = customerId,
                Page = current,
                PageSize = 5,
                TotalRequired = true
            }, cancellationToken: ct), (ListCustomerPaymentTokensError e) => FromVaultError((e.TryGetErrorPaymentMethodTokens(out var x) ? x : null)));
            total = r.TotalItems ?? total;
            var items = r.PaymentTokens ?? [];
            all.AddRange(items);
            if (items.Count < 5 || (total is int t && all.Count >= t)) return (all, false, total);
        }
        return (all, total is int tt && all.Count < tt, total);
    }

    public Task DeletePaymentToken(string tokenId) =>
        Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => FromVaultError((e.TryGetErrorPaymentMethodTokens(out var x) ? x : null)));

    // ---- reporting -----------------------------------------------------------------------------------------

    public async Task<SearchResponse> SearchTransactions(string startIso, string endIso, int page)
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = startIso,
                EndDate = endIso,
                Page = page,
                PageSize = 500
            }, cancellationToken: cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal SearchTransactions refused: HTTP {Status}", (int)ex.StatusCode);
            throw Translate("SearchTransactions", (int)ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate("SearchTransactions", (int)ex.StatusCode, null, ex);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogError("PayPal SearchTransactions failed: {Type}", ex.GetType().Name);
            throw new PaymentException(502, "paypal_unreachable", "PayPal could not be reached for the transaction search.", inner: ex);
        }
    }

}
