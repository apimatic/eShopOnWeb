using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details exactly as received. Never stored, never logged: ToString is redacted.</summary>
public sealed class CardInput
{
    public string? Name { get; init; }
    public string Number { get; init; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public BillingAddressInput? BillingAddress { get; init; }
    public override string ToString() => "CardInput(redacted)";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public record SavedCardInfo(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? Name);
public record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public record AuthorizeResult(string PayPalOrderId, AuthorizationInfo Authorization, string? CardBrand, string? CardLastDigits);
public record CaptureInfo(string Id, string Status, decimal Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string Status, decimal Amount);
public record PayPalTransaction(string Id, string? EventCode, decimal Amount, string? Currency, string? Status,
    string? CustomField, string? InvoiceId, string? ReferenceId, DateTimeOffset? Date);
public record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages, string? LastRefreshed);

internal record ErrInfo(string? Name, string? Message, string? Issue, string? DebugId);

/// <summary>
/// The one place that talks to PayPal, and only through the PayPal Server SDK. Every SDK failure is
/// translated into a <see cref="PaymentException"/> with a caller-safe message.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.Currency.Trim().ToUpperInvariant();

    public static string FormatMoney(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal? ParseMoney(Money? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    private Money MoneyOf(decimal amount) => new() { CurrencyCode = Currency, Value = FormatMoney(amount) };

    // ------------------------------------------------------------------ error boundary

    private async Task<T> Call<T, TErr>(string op, bool write, Func<CancellationToken, Task<T>> call,
        Func<TErr, ErrInfo?> describe, CancellationToken ct = default) where TErr : class
    {
        using var cts = write
            ? new CancellationTokenSource(WriteBudget)                       // a hang-up must not cut a write PayPal is carrying out
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!write) cts.CancelAfter(ReadBudget);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(cts.Token);
            }
            catch (ApiException<TErr> ex)
            {
                throw Translate(op, (int)ex.StatusCode, describe(ex.Error), ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "PayPal {Op}: unreadable response (HTTP {Status})", op, (int)ex.StatusCode);
                throw new PaymentException(502, $"PayPal returned a response that could not be processed ({op}).", "UNREADABLE_RESPONSE", null, ex);
            }
            catch (ApiException ex)
            {
                throw Translate(op, (int)ex.StatusCode, null, ex);
            }
            catch (SdkConnectionException ex) when (write && attempt == 0)
            {
                // Outcome unknown: replay with the SAME PayPal request id; PayPal answers with the original result.
                _logger.LogWarning("PayPal {Op}: no usable answer ({Kind}); replaying with the same request id", op, ex.GetType().Name);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentException(504, write
                    ? $"PayPal did not answer ({op}); the outcome is unknown. Repeat the same request to settle it."
                    : $"PayPal did not answer ({op}).", "PAYPAL_UNAVAILABLE", null, ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "PayPal {Op}: authentication with PayPal failed", op);
                throw new PaymentException(502, "The payment provider rejected this application's credentials.", "PAYPAL_AUTH", null, ex);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new PaymentException(504, $"PayPal call {op} exceeded its time budget.", "PAYPAL_TIMEOUT");
            }
        }
    }

    private PaymentException Translate(string op, int status, ErrInfo? e, Exception inner)
    {
        _logger.LogWarning("PayPal {Op} refused: HTTP {Status} {Issue} debug_id={DebugId}", op, status, e?.Issue ?? e?.Name, e?.DebugId);
        var detail = e is null ? $"HTTP {status}" : $"{e.Message}{(e.Issue is null ? "" : $" ({e.Issue})")}";
        var http = status switch
        {
            401 or 403 => 502,      // our credentials: not the caller's fault
            429 => 503,
            >= 400 and < 500 => status,
            _ => 502
        };
        return new PaymentException(http, $"PayPal {op} failed: {detail}", e?.Issue ?? e?.Name, e?.DebugId, inner);
    }

    private static ErrInfo? Info(Error e) =>
        new(e.Name, e.Message, e.Details?.FirstOrDefault()?.Issue, e.DebugId);
    private static ErrInfo? Info(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.Details?.FirstOrDefault()?.Issue, e.DebugId);

    // ------------------------------------------------------------------ vault (saved cards)

    public async Task<SavedCardInfo> CreateSavedCard(string merchantCustomerId, string requestId, CardInput card, CancellationToken ct)
    {
        var setup = await Call<SetupTokenResponse, PayPalServerSdk.Errors.CreateSetupTokenError>("create setup token", true,
            c => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: c),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null, ct);

        if (RequiresApproval(setup.Status?.ToString(), setup.Links))
            throw new PaymentException(409, "PayPal requires the shopper to approve this card in a browser; that flow is not supported.", "PAYER_ACTION_REQUIRED");
        if (string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(502, "PayPal did not return a setup token id.", "UNREADABLE_RESPONSE");

        var token = await Call<PaymentTokenResponse, PayPalServerSdk.Errors.CreatePaymentTokenError>("create payment token", true,
            c => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: c),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null, ct);

        return ToSavedCard(token);
    }

    public async Task DeleteSavedCard(string paymentTokenId, CancellationToken ct)
    {
        await Call<bool, PayPalServerSdk.Errors.DeletePaymentTokenError>("delete payment token", true,
            async c => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = paymentTokenId }, cancellationToken: c); return true; },
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null, ct);
    }

    private static SavedCardInfo ToSavedCard(PaymentTokenResponse t) =>
        new(t.Id ?? string.Empty, t.PaymentSource?.Card?.Brand?.ToString(), t.PaymentSource?.Card?.LastDigits,
            t.PaymentSource?.Card?.Expiry, t.PaymentSource?.Card?.Name);

    private static Address? ToAddress(BillingAddressInput? a) =>
        a is null || string.IsNullOrWhiteSpace(a.CountryCode) ? null : new Address
        {
            AddressLine1 = a.AddressLine1,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode!
        };

    private static bool RequiresApproval(string? status, IReadOnlyList<LinkDescription>? links) =>
        string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
        || (links?.Any(l => l.Rel is not null &&
            (l.Rel.Contains("approve", StringComparison.OrdinalIgnoreCase) || l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase))) ?? false);

    // ------------------------------------------------------------------ orders / authorization

    public async Task<string> CreateOrder(string requestId, decimal amount, string customId, CancellationToken ct)
    {
        var order = await Call<PayPalServerSdk.Models.Order, PayPalServerSdk.Errors.CreateOrderError>("create order", true,
            c => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = new[]
                    {
                        new PurchaseUnitRequest
                        {
                            ReferenceId = customId,
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatMoney(amount) }
                        }
                    }
                }
            }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

        if (string.IsNullOrEmpty(order.Id))
            throw new PaymentException(502, "PayPal did not return an order id.", "UNREADABLE_RESPONSE");
        return order.Id;
    }

    public async Task<AuthorizeResult> AuthorizeOrder(string paypalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var resp = await Call<OrderAuthorizeResponse, PayPalServerSdk.Errors.AuthorizeOrderError>("authorize order", true,
            c => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource
                    {
                        Card = vaultId is not null
                            ? new CardRequest { VaultId = vaultId }
                            : new CardRequest
                            {
                                Name = card!.Name,
                                Number = card.Number,
                                Expiry = card.Expiry,
                                SecurityCode = card.SecurityCode,
                                BillingAddress = ToAddress(card.BillingAddress)
                            }
                    }
                }
            }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

        if (RequiresApproval(resp.Status?.ToString(), resp.Links))
            throw new PaymentException(409, "PayPal requires the shopper to approve this payment in a browser; that flow is not supported.", "PAYER_ACTION_REQUIRED");

        var auth = resp.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null)
            throw new PaymentException(422, $"PayPal did not authorize the payment (order status {resp.Status}).", "NOT_AUTHORIZED");

        return new AuthorizeResult(paypalOrderId, ToInfo(auth), resp.PaymentSource?.Card?.Brand?.ToString(), resp.PaymentSource?.Card?.LastDigits);
    }

    /// <summary>Finds an authorization PayPal already holds for the order (settles a repeat or a dropped call).</summary>
    public async Task<AuthorizationInfo?> FindAuthorization(string paypalOrderId, CancellationToken ct)
    {
        var order = await Call<PayPalServerSdk.Models.Order, PayPalServerSdk.Errors.GetOrderError>("get order", false,
            c => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?
            .FirstOrDefault(a => a.Id is not null && a.Status != AuthorizationStatus.Voided && a.Status != AuthorizationStatus.Denied);
        return auth is null ? null : ToInfo(auth);
    }

    public async Task<AuthorizationInfo> GetAuthorization(string authorizationId, CancellationToken ct)
    {
        var a = await Call<PaymentAuthorization, PayPalServerSdk.Errors.GetAuthorizedPaymentError>("get authorization", false,
            c => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.ToString() ?? "UNKNOWN", ParseMoney(a.Amount),
            ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
    }

    public async Task<AuthorizationInfo> Reauthorize(string authorizationId, string requestId, decimal amount, CancellationToken ct)
    {
        var a = await Call<PaymentAuthorization, PayPalServerSdk.Errors.ReauthorizePaymentError>("reauthorize payment", true,
            c => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = MoneyOf(amount) }
            }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.ToString() ?? "UNKNOWN", ParseMoney(a.Amount) ?? amount,
            ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
    }

    public async Task<AuthorizationInfo> Void(string authorizationId, string requestId, CancellationToken ct)
    {
        await Call<bool, PayPalServerSdk.Errors.VoidPaymentError>("void authorization", true,
            async c => { await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: c); return true; },
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return await GetAuthorization(authorizationId, ct);
    }

    private static AuthorizationInfo ToInfo(AuthorizationWithAdditionalData a) =>
        new(a.Id!, a.Status?.ToString() ?? "UNKNOWN", ParseMoney(a.Amount), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    // ------------------------------------------------------------------ capture / refund

    public async Task<CaptureInfo> Capture(string authorizationId, string requestId, decimal amount, CancellationToken ct)
    {
        var cap = await Call<CapturedPayment, PayPalServerSdk.Errors.CaptureAuthorizedPaymentError>("capture payment", true,
            c => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true }
            }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

        if (cap.SellerReceivableBreakdown?.PaypalFee is null && cap.Id is not null)
        {
            // Representation did not carry the breakdown: ask PayPal once, never compute fee/net locally.
            var again = await GetCapture(cap.Id, ct);
            if (again is not null) cap = again;
        }
        return ToCapture(cap, amount);
    }

    /// <summary>Finds a capture PayPal already holds for the order (settles a repeat or a dropped call).</summary>
    public async Task<CaptureInfo?> FindCapture(string paypalOrderId, CancellationToken ct)
    {
        var order = await Call<PayPalServerSdk.Models.Order, PayPalServerSdk.Errors.GetOrderError>("get order", false,
            c => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?
            .FirstOrDefault(x => x.Id is not null && x.Status != CaptureStatus.Declined && x.Status != CaptureStatus.Failed);
        if (cap?.Id is null) return null;
        var full = await GetCapture(cap.Id, ct);
        return full is null ? null : ToCapture(full, ParseMoney(cap.Amount) ?? 0m);
    }

    public async Task<CapturedPayment?> GetCapture(string captureId, CancellationToken ct) =>
        await Call<CapturedPayment, PayPalServerSdk.Errors.GetCapturedPaymentError>("get capture", false,
            c => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

    private static CaptureInfo ToCapture(CapturedPayment cap, decimal fallbackAmount) =>
        new(cap.Id ?? throw new PaymentException(502, "PayPal did not return a capture id.", "UNREADABLE_RESPONSE"),
            cap.Status?.ToString() ?? "UNKNOWN",
            ParseMoney(cap.Amount) ?? fallbackAmount,
            ParseMoney(cap.SellerReceivableBreakdown?.PaypalFee),
            ParseMoney(cap.SellerReceivableBreakdown?.NetAmount));

    public async Task<RefundInfo> Refund(string captureId, string requestId, decimal amount, CancellationToken ct)
    {
        var r = await Call<Refund, PayPalServerSdk.Errors.RefundCapturedPaymentError>("refund capture", true,
            c => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = requestId.Length <= 127 ? requestId : requestId[..127] }
            }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return new RefundInfo(r.Id ?? throw new PaymentException(502, "PayPal did not return a refund id.", "UNREADABLE_RESPONSE"),
            r.Status?.ToString() ?? "UNKNOWN", ParseMoney(r.Amount) ?? amount);
    }

    // ------------------------------------------------------------------ reporting

    public async Task<TransactionPage> SearchTransactions(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var resp = await Call<SearchResponse, RawError>("search transactions", false,
            c => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page
            }, cancellationToken: c),
            _ => null, ct);

        var txns = new List<PayPalTransaction>();
        foreach (var d in resp.TransactionDetails ?? Array.Empty<TransactionDetails>())
        {
            var t = d.TransactionInfo;
            if (t?.TransactionId is null) continue;
            txns.Add(new PayPalTransaction(t.TransactionId, t.TransactionEventCode,
                decimal.TryParse(t.TransactionAmount?.Value, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : 0m,
                t.TransactionAmount?.CurrencyCode, t.TransactionStatus, t.CustomField, t.InvoiceId, t.PaypalReferenceId,
                ParseTime(t.TransactionInitiationDate)));
        }
        return new TransactionPage(txns, resp.Page ?? page, resp.TotalPages ?? 1, resp.LastRefreshedDatetime);
    }
}
