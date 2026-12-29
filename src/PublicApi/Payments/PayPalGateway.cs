using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
/// The only place PayPal Server SDK types are used. Each method is one PayPal operation; every failure leaves as a
/// <see cref="PayPalException"/> that carries status, PayPal error name/issue and debug id, never request data.
/// </summary>
public class PayPalGateway
{
    // Whole-call budget for one PayPal operation (SDK Timeout is per attempt). Writes ignore the caller's abort token.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const string Rep = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> log)
    {
        _client = client;
        _log = log;
    }

    // ---------- Orders ----------

    public Task<Order> CreateOrderAsync(string requestId, string appOrderId, string currency, decimal amount) =>
        Run<Order, CreateOrderError>("CreateOrder", ct => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        ReferenceId = "default",
                        CustomId = appOrderId,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = Format(amount) }
                    }
                ]
            }
        }, cancellationToken: ct), e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string payPalOrderId, string requestId, CardRequest card) =>
        Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", ct => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } }
        }, cancellationToken: ct), e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<Order> GetOrderAsync(string payPalOrderId) =>
        Run<Order, GetOrderError>("GetOrder", ct => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Info(x) : null);

    // ---------- Payments ----------

    public Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId) =>
        Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", ct =>
            _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<CapturedPayment> CaptureAsync(string authorizationId, string requestId, string currency, decimal amount) =>
        Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", ct =>
            _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new CaptureRequest { Amount = new Money { CurrencyCode = currency, Value = Format(amount) }, FinalCapture = true }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, string requestId) =>
        Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", ct =>
            _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Rep
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<PaymentAuthorization> VoidAsync(string authorizationId, string requestId) =>
        Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", ct =>
            _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Rep }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<CapturedPayment> GetCaptureAsync(string captureId) =>
        Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", ct =>
            _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Info(x) : null);

    public Task<Refund> RefundAsync(string captureId, string requestId, string callerKey, string currency, decimal amount) =>
        Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", ct =>
            _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new RefundRequest { Amount = new Money { CurrencyCode = currency, Value = Format(amount) }, CustomId = callerKey }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? Info(x) : null);

    // ---------- Vault ----------

    public Task<SetupTokenResponse> CreateSetupTokenAsync(string requestId, string customerId, SetupTokenRequestCard card) =>
        Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", ct =>
            _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { Id = customerId, MerchantCustomerId = customerId },
                    PaymentSource = new SetupTokenRequestPaymentSource { Card = card }
                }
            }, cancellationToken: ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public Task<PaymentTokenResponse> CreatePaymentTokenAsync(string requestId, string customerId, string setupTokenId) =>
        Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", ct =>
            _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId, MerchantCustomerId = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setupTokenId, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public Task<PaymentTokenResponse> GetPaymentTokenAsync(string tokenId) =>
        Run<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", ct =>
            _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public Task DeletePaymentTokenAsync(string tokenId) =>
        Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    /// <summary>All vaulted tokens of a customer, page by page. <c>Truncated</c> is true when PayPal's page cap (50 tokens) hid some.</summary>
    public async Task<(IReadOnlyList<PaymentTokenResponse> Tokens, bool Truncated)> ListTokensAsync(string customerId)
    {
        var all = new List<PaymentTokenResponse>();
        var truncated = false;
        for (var page = 1; page <= 10; page++)
        {
            var resp = await Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens", ct =>
                _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId, PageSize = 5, Page = page, TotalRequired = true
                }, cancellationToken: ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);
            if (resp.PaymentTokens is { Count: > 0 } batch) all.AddRange(batch);
            var totalPages = resp.TotalPages ?? 0;
            if (page >= totalPages) return (all, false);
            if (page == 10) truncated = true;
        }
        return (all, truncated);
    }

    // ---------- Transaction search ----------

    public Task<SearchResponse> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page) =>
        Run<SearchResponse, RawError>("SearchTransactions", ct => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = Rfc3339(start),
            EndDate = Rfc3339(end),
            BalanceAffectingRecordsOnly = "N",
            PageSize = 500,
            Page = page
        }, cancellationToken: ct), e => null);

    // ---------- plumbing ----------

    private async Task<T> Run<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo?> extract) where TErr : class
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            var result = await call(cts.Token);
            _log.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            var info = extract(ex.Error);
            if (ex.Error is RawError raw && info is null)
                info = new ErrInfo(null, null, null, null);
            throw Fail(op, (int)ex.StatusCode, info, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx with an unreadable body = unknown outcome; otherwise the provider rejected the call.
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw Fail(op, (int)ex.StatusCode, null, ex, ok);
        }
        catch (SdkTimeoutException ex)
        {
            throw Fail(op, null, null, ex, true);
        }
        catch (SdkConnectionException ex)
        {
            throw Fail(op, null, null, ex, true);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal credentials rejected or not usable ({Operation})", op);
            throw new PayPalException(op, 401, "AUTH", null, null, "PayPal credentials are missing or were rejected.", false, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw Fail(op, null, null, ex, true);
        }
    }

    private PayPalException Fail(string op, int? status, ErrInfo? info, Exception inner, bool unknown = false)
    {
        var msg = info?.Name is not null
            ? $"PayPal {op} failed ({status}): {info.Name}{(info.Issue is null ? "" : " / " + info.Issue)}"
            : status is null ? $"PayPal {op} outcome unknown: no usable response." : $"PayPal {op} failed ({status}).";
        _log.LogWarning("PayPal {Operation} failed: status={Status} name={Name} issue={Issue} debugId={DebugId} unknown={Unknown}",
            op, status, info?.Name, info?.Issue, info?.DebugId, unknown);
        return new PayPalException(op, status, info?.Name, info?.Issue, info?.DebugId, msg, unknown, inner);
    }

    private sealed record ErrInfo(string? Name, string? Issue, string? DebugId, string? Message);

    private static ErrInfo? Info(Error? e) =>
        e is null ? null : new ErrInfo(e.Name, Describe(e.Details?.FirstOrDefault()?.Issue, e.Details?.FirstOrDefault()?.Field), e.DebugId, e.Message);

    private static string? Describe(string? issue, string? field) => field is null ? issue : $"{issue} (field {field})";

    private static ErrInfo? Info(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new ErrInfo(e.Name, Describe(e.Details?.FirstOrDefault()?.Issue, e.Details?.FirstOrDefault()?.Field), e.DebugId, e.Message);

    public static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
