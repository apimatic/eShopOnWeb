using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card data as received from the shopper. Lives only in memory for the duration of one request.</summary>
public sealed class CardInput
{
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    // never let the card end up in a log line through string formatting
    public override string ToString() => "CardInput(redacted)";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166 two-letter country code.</summary>
    public string? CountryCode { get; set; }
}

/// <summary>The only class that talks to PayPal, through the PayPal Server SDK.</summary>
public sealed class PayPalGateway
{
    // Every write goes out once: the SDK must never resend it behind our back.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private const string Rep = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _settings = settings;
        _log = log;
    }

    public string Currency => _settings.Currency!.Trim().ToUpperInvariant();

    public static string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    public static decimal? Parse(Money? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    public static decimal? Parse(MoneyTransactionSearch? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private Money MoneyOf(decimal amount) => new() { CurrencyCode = Currency, Value = Format(amount) };

    private static Address? Billing(BillingAddressInput? b) => b is null || string.IsNullOrWhiteSpace(b.CountryCode)
        ? null
        : new Address
        {
            AddressLine1 = b.AddressLine1, AddressLine2 = b.AddressLine2, AdminArea2 = b.City,
            AdminArea1 = b.State, PostalCode = b.PostalCode, CountryCode = b.CountryCode.Trim().ToUpperInvariant()
        };

    // ----- error translation (one ladder, every call) -----

    private static (string? Name, string? Msg, string? DebugId, string[] Issues)? Describe(Error? e) =>
        e is null ? null : (e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToArray());

    private static (string? Name, string? Msg, string? DebugId, string[] Issues)? Describe(ErrorPaymentMethodTokens? e) =>
        e is null ? null : (e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToArray());

    private async Task<T> Run<T, TErr>(string op, bool write, Func<Task<T>> call,
        Func<TErr, (string? Name, string? Msg, string? DebugId, string[] Issues)?> read) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var d = read(ex.Error);
            var status = (int)ex.StatusCode;
            _log.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
                op, status, d?.Name, d?.DebugId, string.Join(",", d?.Issues ?? []));
            var msg = (d?.Msg ?? $"PayPal answered HTTP {status}.") + (d?.Issues is { Length: > 0 } iss ? $" [{string.Join(", ", iss)}]" : "");
            throw new PayPalException(op, msg, status, d?.Name, d?.DebugId, d?.Issues ?? [], false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError("PayPal {Operation} returned an unreadable body: HTTP {Status}", op, status);
            // a 2xx we could not read: the write may have happened
            throw new PayPalException(op, "PayPal returned a response that could not be processed.", status, null, null, [], status is >= 200 and < 300, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Operation} timed out after {Timeout}", op, ex.Timeout);
            throw new PayPalException(op, "PayPal did not answer in time.", null, null, null, [], true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Operation} connection failure: {Type}", op, ex.InnerException?.GetType().Name);
            throw new PayPalException(op, "PayPal could not be reached.", null, null, null, [], true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError("PayPal {Operation}: our PayPal credentials were refused or missing ({Type})", op, ex.InnerException?.GetType().Name);
            throw new PayPalException(op, "The shop's PayPal credentials are not accepted.", 401, null, null, [], false, ex);
        }
    }

    // ----- vault -----

    public Task<SetupTokenResponse> CreateSetupToken(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct) =>
        Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", true, () => _client.Vault.CreateSetupToken(
            new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.CardholderName, Number = card.Number, Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode, BillingAddress = Billing(card.BillingAddress),
                        }
                    }
                }
            }, SendOnce, ct), e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);

    public Task<PaymentTokenResponse> CreatePaymentToken(string setupTokenId, string requestId, CancellationToken ct) =>
        Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", true, () => _client.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setupTokenId, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, SendOnce, ct), e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);

    public Task DeletePaymentToken(string vaultId, CancellationToken ct) =>
        Run<bool, DeletePaymentTokenError>("DeletePaymentToken", true, async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, SendOnce, ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);

    /// <summary>The token, or null when PayPal says it does not exist (404).</summary>
    public async Task<PaymentTokenResponse?> GetPaymentToken(string vaultId, CancellationToken ct)
    {
        try
        {
            return await Run<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", false,
                () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, null, ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
        }
        catch (PayPalException ex) when (ex.HttpStatus == 404) { return null; }
    }

    /// <summary>All tokens of a PayPal customer. Returns (tokens, complete) - incomplete when PayPal's own page caps cut the list.</summary>
    public async Task<(List<PaymentTokenResponse> Tokens, bool Complete)> ListCustomerTokens(string customerId, CancellationToken ct)
    {
        var all = new List<PaymentTokenResponse>();
        for (var page = 1; page <= 10; page++)
        {
            var r = await Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens", false,
                () => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true }, null, ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
            all.AddRange(r.PaymentTokens ?? []);
            if (page >= (r.TotalPages ?? 1)) return (all, true);
        }
        return (all, false);
    }

    // ----- orders -----

    public Task<Order> CreateOrder(string requestId, decimal amount, string customId, CardInput? card, string? vaultId, CancellationToken ct) =>
        Run<Order, CreateOrderError>("CreateOrder", true, () => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = Rep,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest { CustomId = customId, Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(amount) } }
                ],
                PaymentSource = new PaymentSource
                {
                    Card = vaultId is not null
                        ? new CardRequest { VaultId = vaultId }
                        : new CardRequest
                        {
                            Name = card!.CardholderName, Number = card.Number, Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode, BillingAddress = Billing(card.BillingAddress)
                        }
                }
            }
        }, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string requestId, string payPalOrderId, CancellationToken ct) =>
        Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", true, () => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest { Id = payPalOrderId, PayPalRequestId = requestId, Prefer = Rep }, SendOnce, ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);

    public async Task<Order?> GetOrder(string payPalOrderId, CancellationToken ct)
    {
        try
        {
            return await Run<Order, GetOrderError>("GetOrder", false,
                () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, null, ct),
                e => e.TryGetError(out var b) ? Describe(b) : null);
        }
        catch (PayPalException ex) when (ex.HttpStatus == 404) { return null; }
    }

    // ----- payments -----

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", false,
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, null, ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<PaymentAuthorization> Reauthorize(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", true, () => _client.Payments.ReauthorizePayment(
            new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Rep,
                Body = new ReauthorizeRequest { Amount = MoneyOf(amount) }
            }, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<CapturedPayment> Capture(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", true, () => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Rep,
                Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true }
            }, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<PaymentAuthorization> Void(string authorizationId, string requestId, CancellationToken ct) =>
        Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", true, () => _client.Payments.VoidPayment(
            new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Rep }, SendOnce, ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<Refund> RefundCapture(string captureId, decimal amount, string customId, string requestId, CancellationToken ct) =>
        Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", true, () => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId, PayPalRequestId = requestId, Prefer = Rep,
                Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = customId }
            }, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", false,
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, null, ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<Refund> GetRefund(string refundId, CancellationToken ct) =>
        Run<Refund, GetRefundError>("GetRefund", false,
            () => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, null, ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);

    // ----- transaction search (Case B: raw error) -----

    public async Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize, CancellationToken ct)
    {
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start, EndDate = end, Page = page, PageSize = pageSize, Fields = "transaction_info",
            }, null, ct);
        }
        catch (ApiException<RawError> ex)
        {
            var body = ex.Error.ReadAsString();
            _log.LogWarning("PayPal SearchTransactions refused: HTTP {Status}", (int)ex.StatusCode);
            throw new PayPalException("SearchTransactions", $"PayPal refused the search (HTTP {(int)ex.StatusCode}): {Trim(body)}", (int)ex.StatusCode, null, null, [], false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PayPalException("SearchTransactions", "PayPal returned a response that could not be processed.", (int)ex.StatusCode, null, null, [], false, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PayPalException("SearchTransactions", ex is SdkTimeoutException ? "PayPal did not answer in time." : "PayPal could not be reached.", null, null, null, [], false, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PayPalException("SearchTransactions", "The shop's PayPal credentials are not accepted.", 401, null, null, [], false, ex);
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;
}
