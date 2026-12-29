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
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using SdkErrorModel = PayPalServerSdk.Models.Error;
using SdkRawError = PayPalServerSdk.Core.ErrorResponse.RawError;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal, through the paypal-server-sdk client. Every write is sent exactly once
/// (retries off); reads keep the client's retries. Card data is only ever placed in the outgoing request model.
/// </summary>
public sealed class PayPalGateway : IPayPalGateway
{
    // One shared retries-off RequestOptions: the SDK must never resend a write on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(Money? m) =>
        m != null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------------------------------------------------------------- orders

    public async Task<GatewayOrderResult> CreateAuthorizedOrderAsync(string requestId, string customId, decimal amount, string currency,
        CardInput? card, string? vaultId, CancellationToken ct)
    {
        var order = await Run("CreateOrder", write: true,
            () => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = Money(amount) }
                        }
                    ],
                    PaymentSource = new PaymentSource { Card = ToCardRequest(card, vaultId) }
                }
            }, SendOnce, ct),
            (CreateOrderError e) => e.TryGetError(out var x) ? x : null);
        return ToResult(order.Id, order.Status, order.PurchaseUnits);
    }

    public async Task<GatewayOrderResult> AuthorizeOrderAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var order = await Run("AuthorizeOrder", write: true,
            () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = ToCardRequest(card, vaultId) }
                }
            }, SendOnce, ct),
            (AuthorizeOrderError e) => e.TryGetError(out var x) ? x : null);
        return ToResult(order.Id, order.Status, order.PurchaseUnits);
    }

    public async Task<GatewayOrderResult> GetOrderAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Run("GetOrder", write: false,
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            (GetOrderError e) => e.TryGetError(out var x) ? x : null);
        return ToResult(order.Id, order.Status, order.PurchaseUnits);
    }

    private static GatewayOrderResult ToResult(string? id, OrderStatus? status, IReadOnlyList<PurchaseUnit>? units)
    {
        var auth = units?.SelectMany(u => u.Payments?.Authorizations ?? [])
            .Where(a => a.Id != null)
            .Select(a => new AuthorizationInfo(a.Id!, a.Status?.Value, ParseMoney(a.Amount), ParseTime(a.ExpirationTime), ParseTime(a.CreateTime)))
            .FirstOrDefault();
        var actionRequired = status != null && status == OrderStatus.PayerActionRequired;
        return new GatewayOrderResult(id ?? string.Empty, status?.Value, auth, actionRequired);
    }

    private static CardRequest ToCardRequest(CardInput? card, string? vaultId)
    {
        if (!string.IsNullOrEmpty(vaultId))
            return new CardRequest { VaultId = vaultId };
        if (card == null) throw PaymentException.Invalid("Card details or a saved payment method are required.");
        return new CardRequest
        {
            Number = card.Number,
            Expiry = CardExpiry.Normalize(card.Expiry),
            SecurityCode = card.SecurityCode,
            Name = card.Name,
            BillingAddress = ToAddress(card.BillingAddress)
        };
    }

    private static Address? ToAddress(BillingAddress? a) => a == null ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = string.IsNullOrWhiteSpace(a.CountryCode) ? "US" : a.CountryCode!.Trim().ToUpperInvariant()
    };

    // -------------------------------------------------------------- payments

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run("GetAuthorizedPayment", write: false,
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? x : null);
        return ToAuthorization(a, authorizationId);
    }

    private static AuthorizationInfo ToAuthorization(PaymentAuthorization a, string fallbackId) =>
        new(a.Id ?? fallbackId, a.Status?.Value, ParseMoney(a.Amount), ParseTime(a.ExpirationTime), ParseTime(a.CreateTime));

    public async Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct)
    {
        var a = await Run("ReauthorizePayment", write: true,
            () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = Money(amount) } }
            }, SendOnce, ct),
            (ReauthorizePaymentError e) => e.TryGetError(out var x) ? x : null);
        return ToAuthorization(a, authorizationId);
    }

    public async Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, string currency, string customId, CancellationToken ct)
    {
        var c = await Run("CaptureAuthorizedPayment", write: true,
            () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = Money(amount) },
                    FinalCapture = true
                }
            }, SendOnce, ct),
            (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? x : null);
        return ToCapture(c);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run("GetCapturedPayment", write: false,
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? x : null);
        return ToCapture(c);
    }

    private static CaptureInfo ToCapture(CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id ?? string.Empty, c.Status?.Value, ParseMoney(b?.GrossAmount) ?? ParseMoney(c.Amount),
            ParseMoney(b?.PaypalFee), ParseMoney(b?.NetAmount));
    }

    public async Task VoidAsync(string requestId, string authorizationId, CancellationToken ct)
    {
        try
        {
            await Run("VoidPayment", write: true,
                () => _client.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = Representation
                }, SendOnce, ct),
                (VoidPaymentError e) => e.TryGetError(out var x) ? x : null);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown && ex.ProviderStatus is >= 200 and < 300)
        {
            // A 2xx with an empty body: confirm by reading the authorization instead of trusting it.
            var a = await GetAuthorizationAsync(authorizationId, ct);
            if (!string.Equals(a.Status, AuthorizationStatus.Voided.Value, StringComparison.OrdinalIgnoreCase))
                throw;
        }
    }

    public async Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal? amount, string currency, CancellationToken ct)
    {
        var r = await Run("RefundCapturedPayment", write: true,
            () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest
                {
                    Amount = amount == null ? null : new Money { CurrencyCode = currency, Value = Money(amount.Value) }
                }
            }, SendOnce, ct),
            (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? x : null);
        return new RefundInfo(r.Id ?? string.Empty, r.Status?.Value, ParseMoney(r.Amount));
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Run("GetRefund", write: false,
            () => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            (GetRefundError e) => e.TryGetError(out var x) ? x : null);
        return new RefundInfo(r.Id ?? refundId, r.Status?.Value, ParseMoney(r.Amount));
    }

    // ----------------------------------------------------------------- vault

    public async Task<VaultedCard> SaveCardAsync(string merchantCustomerId, string? payPalCustomerId, CardInput card, CancellationToken ct)
    {
        var customer = new Customer
        {
            Id = payPalCustomerId,
            MerchantCustomerId = payPalCustomerId == null ? merchantCustomerId : null
        };
        var setup = await Run("CreateSetupToken", write: true,
            () => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = Guid.NewGuid().ToString("N"),
                Body = new SetupTokenRequest
                {
                    Customer = customer,
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = CardExpiry.Normalize(card.Expiry),
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, SendOnce, ct),
            (CreateSetupTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Adapt(x) : null);

        if (setup.Status != null && setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new PaymentException(422, "PayPal requires the shopper to approve this card in a browser; that is not supported.", "payer_action_required");
        if (string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(502, "PayPal did not return a setup token.", "paypal_error");

        var token = await Run("CreatePaymentToken", write: true,
            () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = Guid.NewGuid().ToString("N"),
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, SendOnce, ct),
            (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Adapt(x) : null);

        var cardInfo = token.PaymentSource?.Card;
        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "PayPal did not return a saved card id.", "paypal_error");
        return new VaultedCard(token.Id!, token.Customer?.Id ?? setup.Customer?.Id,
            cardInfo?.Brand?.Value ?? "UNKNOWN", cardInfo?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? string.Empty,
            cardInfo?.Expiry ?? setup.PaymentSource?.Card?.Expiry);
    }

    public async Task DeleteSavedCardAsync(string vaultId, CancellationToken ct)
    {
        await Run<object?, DeletePaymentTokenError>("DeletePaymentToken", write: true,
            async () => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, SendOnce, ct); return null; },
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Adapt(x) : null);
    }

    private static SdkErrorModel? Adapt(ErrorPaymentMethodTokens? e) =>
        e == null ? null : new SdkErrorModel { Name = e.Name ?? "ERROR", Message = e.Message ?? string.Empty, DebugId = e.DebugId ?? string.Empty,
            Details = e.Details?.Select(d => new ErrorDetails { Issue = d.Issue ?? string.Empty, Description = d.Description }).ToList() };

    // ---------------------------------------------------- transaction search

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        var r = await Run("SearchTransactions", write: false,
            () => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page,
                BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: ct),
            (SdkRawError e) => (SdkErrorModel?)null);
        var txs = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(t => t != null).Select(t => new PayPalTransaction(
            t!.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, ParseTime(t.TransactionInitiationDate),
            decimal.TryParse(t.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) ? amt : null,
            t.TransactionAmount?.CurrencyCode,
            decimal.TryParse(t.FeeAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var fee) ? fee : null,
            t.TransactionStatus, t.InvoiceId, t.CustomField)).ToList();
        return new TransactionPage(txs, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
    }

    // ------------------------------------------------------- error boundary

    /// <summary>One catch ladder for every SDK call: provider answers, unreadable bodies, transport failures, credential problems.</summary>
    private async Task<T> Run<T, TErr>(string operation, bool write, Func<Task<T>> call, Func<TErr, SdkErrorModel?> readError)
        where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var body = readError(ex.Error);
            var issues = body?.Details?.Select(d => d.Issue).ToList() ?? [];
            var status = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Error} issues=[{Issues}] debug_id={DebugId}",
                operation, status, body?.Name, string.Join(",", issues), body?.DebugId);
            throw Translate(operation, status, body, issues, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status})", operation, status);
            var is2xx = status is >= 200 and < 300;
            throw new PayPalException(is2xx ? 502 : MapStatus(status),
                is2xx ? "PayPal answered but the response could not be read; the outcome is unknown." : "PayPal rejected the request.",
                status, "paypal_unreadable", [], outcomeUnknown: is2xx && write, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {Operation} timed out after {Timeout}", operation, ex.Timeout);
            throw new PayPalException(504, write ? "PayPal did not answer in time; the outcome is unknown." : "PayPal did not answer in time.",
                null, "paypal_timeout", [], outcomeUnknown: write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} connection failure", operation);
            throw new PayPalException(502, write ? "PayPal could not be reached or the connection dropped; the outcome is unknown." : "PayPal could not be reached.",
                null, "paypal_unreachable", [], outcomeUnknown: write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials missing or rejected ({Operation})", operation);
            throw new PayPalException(502, "The payment provider is unavailable.", null, "paypal_auth", [], outcomeUnknown: false, ex);
        }
    }

    private static int MapStatus(int status) => status switch { 401 or 403 => 502, 429 => 503, >= 400 and < 500 => status, _ => 502 };

    private static PayPalException Translate(string operation, int status, SdkErrorModel? body, List<string> issues, Exception inner)
    {
        // Our credentials / quota are not the caller's fault; everything else the provider rejected in the caller's terms.
        var mapped = MapStatus(status);
        var detail = body == null ? null : string.Join("; ", new[] { body.Name }.Concat(issues).Where(s => !string.IsNullOrEmpty(s)));
        var message = mapped == 502 || mapped == 503
            ? "The payment provider is unavailable."
            : $"PayPal rejected the request ({operation}){(detail == null ? "" : ": " + detail)}.";
        return new PayPalException(mapped, message, status, body?.Name, issues, outcomeUnknown: false, inner);
    }
}

/// <summary>Normalises the shopper-typed expiry to PayPal's YYYY-MM.</summary>
public static class CardExpiry
{
    public static string? Normalize(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry)) return expiry;
        var e = expiry.Trim();
        var parts = e.Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b))
        {
            int year, month;
            if (parts[0].Length == 4) { year = a; month = b; } else { month = a; year = b < 100 ? 2000 + b : b; }
            return $"{year:0000}-{month:00}";
        }
        return e;
    }
}
