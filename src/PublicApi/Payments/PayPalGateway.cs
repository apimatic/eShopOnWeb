using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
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

/// <summary>Card details held only in memory for the duration of one call. Never logged, never persisted.</summary>
public sealed class CardInput
{
    public string? Name { get; init; }
    public string Number { get; init; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string Expiry { get; init; } = string.Empty;
    public string? SecurityCode { get; init; }
    public BillingAddressInput? BillingAddress { get; init; }
    public string LastDigits => Number.Length >= 4 ? Number[^4..] : Number;
    public override string ToString() => "CardInput(redacted)";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? CountryCode { get; init; }
}

public sealed record AuthResult(string PayPalOrderId, string AuthorizationId, string Status, DateTimeOffset? ExpiresAt,
    decimal Amount, string? Brand, string? LastDigits);
public sealed record AuthInfo(string Id, string Status, DateTimeOffset? ExpiresAt, decimal? Amount);
public sealed record CaptureResult(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public sealed record RefundResult(string Id, string Status, decimal? Amount);
public sealed record VaultResult(string Id, string? Brand, string? LastDigits, string? Expiry, string? Name);
public sealed record PayPalOrderView(string Id, string? Status, IReadOnlyList<AuthInfo> Authorizations,
    IReadOnlyList<(CaptureResult Capture, string? InvoiceId)> Captures,
    IReadOnlyList<(RefundResult Refund, string? CustomId)> Refunds);
public sealed record TransactionRow(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    DateTimeOffset? InitiatedAt, decimal? Amount, string? Currency, decimal? Fee, string? InvoiceId, string? CustomField);
public sealed record SearchPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages, string? LastRefreshed);

/// <summary>The only place that talks to PayPal. All calls go through paypal-server-sdk.</summary>
public class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalOptions options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public string Currency => _options.Currency;

    public string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? ParseMoney(Money? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private Money MoneyOf(decimal amount) => new() { CurrencyCode = _options.Currency, Value = Format(amount) };
    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------------------------------------------------------------- saved cards

    public async Task<VaultResult> SaveCardAsync(string merchantCustomerId, CardInput card, string requestId, CancellationToken ct)
    {
        var response = await Run<PaymentTokenResponse, CreatePaymentTokenError>("vault.create", write: true, ct,
            t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: t),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);

        if (HasApprovalLink(response.Links) || string.IsNullOrEmpty(response.Id))
            throw ApprovalRequired("The card requires shopper verification in a browser, which is not supported.");
        var c = response.PaymentSource?.Card;
        if (c?.VerificationStatus is { } vs && vs == CardVerificationStatus.Failed)
            throw new PaymentException(422, "card_verification_failed", "The card could not be verified.");
        _logger.LogInformation("Vaulted card {VaultId}", response.Id);
        return new VaultResult(response.Id!, c?.Brand?.Value, c?.LastDigits ?? card.LastDigits, c?.Expiry ?? card.Expiry, c?.Name ?? card.Name);
    }

    public async Task DeleteCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("vault.delete", write: true, ct,
                async t => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t); return true; },
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        }
        catch (PaymentException ex) when (ex.StatusCode == 404 || ex.Issues.Any(i => i.Contains("INVALID_RESOURCE_ID", StringComparison.OrdinalIgnoreCase)))
        {
            // already gone at PayPal: the delete is done
        }
        _logger.LogInformation("Deleted vaulted card {VaultId}", vaultId);
    }

    // ---------------------------------------------------------------- authorize

    public async Task<AuthResult> AuthorizeAsync(int eShopOrderId, string invoiceRef, decimal amount, CardInput? card, string? vaultId,
        string requestId, Func<string, CancellationToken, Task> persistPayPalOrderId, CancellationToken ct)
    {
        var cardRequest = card is not null
            ? new CardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress)
            }
            : new CardRequest { VaultId = vaultId };

        var invoice = invoiceRef;
        var order = await Run<PayPalServerSdk.Models.Order, CreateOrderError>("orders.create", write: true, ct,
            t => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = new List<PurchaseUnitRequest>
                    {
                        new()
                        {
                            Amount = new AmountWithBreakdown { CurrencyCode = _options.Currency, Value = Format(amount) },
                            InvoiceId = invoice,
                            CustomId = invoice
                        }
                    },
                    PaymentSource = new PayPalServerSdk.Models.PaymentSource { Card = cardRequest }
                }
            }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);

        if (string.IsNullOrEmpty(order.Id))
            throw new PaymentException(502, "paypal_unexpected_response", "PayPal returned no order id.");
        await persistPayPalOrderId(order.Id!, ct);
        if (order.Status == OrderStatus.PayerActionRequired || HasApprovalLink(order.Links))
            throw ApprovalRequired("PayPal requires the shopper to approve this payment in a browser, which is not supported.");

        var auth = order.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? new List<AuthorizationWithAdditionalData>()).FirstOrDefault();
        var cardResp = order.PaymentSource?.Card;
        if (auth is null)
        {
            // Single-step create did not authorize: authorize the same order with the same payment source.
            var authorized = await Run<OrderAuthorizeResponse, AuthorizeOrderError>("orders.authorize", write: true, ct,
                t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = order.Id!,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new OrderAuthorizeRequest
                    {
                        PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                    }
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
            if (authorized.Status == OrderStatus.PayerActionRequired || HasApprovalLink(authorized.Links))
                throw ApprovalRequired("PayPal requires the shopper to approve this payment in a browser, which is not supported.");
            auth = authorized.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? new List<AuthorizationWithAdditionalData>()).FirstOrDefault();
            cardResp ??= null;
        }
        if (auth?.Id is null)
            throw new PaymentException(422, "authorization_declined", "PayPal did not authorize the payment.");
        var status = auth.Status?.Value ?? "UNKNOWN";
        if (auth.Status is { } s && s == AuthorizationStatus.Denied)
            throw new PaymentException(422, "authorization_declined", "The card was declined.");
        var held = ParseMoney(auth.Amount);
        if (held != amount)
        {
            // The hold must equal the order total to the cent; release anything else immediately.
            try { await VoidAsync(auth.Id, "void:mismatch:" + auth.Id, ct); } catch (PaymentException) { /* logged inside */ }
            throw new PaymentException(502, "amount_mismatch", "PayPal authorized a different amount than the order total; the hold was released.");
        }
        _logger.LogInformation("Authorized order {OrderId}: paypalOrder={PayPalOrder} authorization={Auth} status={Status}", eShopOrderId, order.Id, auth.Id, status);
        return new AuthResult(order.Id!, auth.Id, status, ParseTime(auth.ExpirationTime), held.Value, cardResp?.Brand?.Value, cardResp?.LastDigits);
    }

    public async Task<PayPalOrderView> GetOrderAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Run<PayPalServerSdk.Models.Order, GetOrderError>("orders.get", write: false, ct,
            t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        var payments = order.PurchaseUnits?.Select(u => u.Payments).Where(p => p is not null).ToList() ?? new();
        return new PayPalOrderView(
            order.Id ?? payPalOrderId,
            order.Status?.Value,
            payments.SelectMany(p => p!.Authorizations ?? new List<AuthorizationWithAdditionalData>())
                .Select(a => new AuthInfo(a.Id ?? "", a.Status?.Value ?? "UNKNOWN", ParseTime(a.ExpirationTime), ParseMoney(a.Amount))).ToList(),
            payments.SelectMany(p => p!.Captures ?? new List<OrdersCapture>())
                .Select(c => (new CaptureResult(c.Id ?? "", c.Status?.Value ?? "UNKNOWN", ParseMoney(c.Amount),
                    ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount)), c.InvoiceId)).ToList(),
            payments.SelectMany(p => p!.Refunds ?? new List<PayPalServerSdk.Models.Refund>())
                .Select(r => (new RefundResult(r.Id ?? "", r.Status?.Value ?? "UNKNOWN", ParseMoney(r.Amount)), r.CustomId)).ToList());
    }

    // ---------------------------------------------------------------- authorization lifecycle

    public async Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, GetAuthorizedPaymentError>("payments.getAuthorization", write: false, ct,
            t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        return new AuthInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", ParseTime(a.ExpirationTime), ParseMoney(a.Amount));
    }

    public async Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, ReauthorizePaymentError>("payments.reauthorize", write: true, ct,
            t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        _logger.LogWarning("Reauthorized {OldAuth} -> {NewAuth}", authorizationId, a.Id);
        return new AuthInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", ParseTime(a.ExpirationTime), ParseMoney(a.Amount));
    }

    public async Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, int eShopOrderId, string invoiceRef, string requestId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, CaptureAuthorizedPaymentError>("payments.capture", write: true, ct,
            t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = MoneyOf(amount), InvoiceId = invoiceRef, FinalCapture = true }
            }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        var result = new CaptureResult(c.Id ?? "", c.Status?.Value ?? "UNKNOWN", ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount));
        if (string.IsNullOrEmpty(result.Id))
            throw new PaymentException(502, "paypal_unexpected_response", "PayPal returned no capture id.");
        if (result.Fee is null && result.Status != CaptureStatus.Pending.Value)
            result = await GetCaptureAsync(result.Id, ct);
        _logger.LogInformation("Captured order {OrderId}: capture={Capture} status={Status}", eShopOrderId, result.Id, result.Status);
        return result;
    }

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, GetCapturedPaymentError>("payments.getCapture", write: false, ct,
            t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        return new CaptureResult(c.Id ?? captureId, c.Status?.Value ?? "UNKNOWN", ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount));
    }

    public async Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, VoidPaymentError>("payments.void", write: true, ct,
            t => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        _logger.LogInformation("Voided authorization {Auth}", authorizationId);
        return new AuthInfo(a.Id ?? authorizationId, a.Status?.Value ?? AuthorizationStatus.Voided.Value, ParseTime(a.ExpirationTime), ParseMoney(a.Amount));
    }

    public async Task<RefundResult> RefundAsync(string captureId, decimal amount, string requestId, string? note, CancellationToken ct)
    {
        var r = await Run<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("payments.refund", write: true, ct,
            t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = requestId, InvoiceId = null, NoteToPayer = note }
            }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        if (string.IsNullOrEmpty(r.Id))
            throw new PaymentException(502, "paypal_unexpected_response", "PayPal returned no refund id.");
        _logger.LogInformation("Refunded {Capture}: refund={Refund} status={Status}", captureId, r.Id, r.Status?.Value);
        return new RefundResult(r.Id!, r.Status?.Value ?? "UNKNOWN", ParseMoney(r.Amount) ?? amount);
    }

    public async Task<RefundResult> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Run<PayPalServerSdk.Models.Refund, GetRefundError>("payments.getRefund", write: false, ct,
            t => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Describe(x?.Name, x?.Message, x?.DebugId, x?.Details?.Select(d => d.Issue)) : null);
        return new RefundResult(r.Id ?? refundId, r.Status?.Value ?? "UNKNOWN", ParseMoney(r.Amount));
    }

    // ---------------------------------------------------------------- reporting

    public async Task<SearchPage> SearchAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        const string fmt = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        try
        {
            using var cts = Budget(false, ct);
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
                Page = page,
                PageSize = 500,
                BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: cts.Token);
            var rows = (r.TransactionDetails ?? new List<TransactionDetails>()).Select(d => d.TransactionInfo).Where(i => i is not null)
                .Select(i => new TransactionRow(i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                    ParseTime(i.TransactionInitiationDate),
                    decimal.TryParse(i.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) ? amt : null,
                    i.TransactionAmount?.CurrencyCode,
                    decimal.TryParse(i.FeeAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var fee) ? fee : null,
                    i.InvoiceId, i.CustomField)).ToList();
            return new SearchPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, "transactions.search", write: false, null);
        }
    }

    // ---------------------------------------------------------------- plumbing

    private static Address? ToAddress(BillingAddressInput? a) => a is null || string.IsNullOrWhiteSpace(a.CountryCode)
        ? null
        : new Address
        {
            AddressLine1 = a.AddressLine1,
            AddressLine2 = a.AddressLine2,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode!
        };

    private static bool HasApprovalLink(IReadOnlyList<LinkDescription>? links) =>
        links?.Any(l => l.Rel is { } rel && (rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)
                                             || rel.Contains("approve", StringComparison.OrdinalIgnoreCase))) == true;

    private static PaymentException ApprovalRequired(string message) =>
        new(409, "shopper_approval_required", message);

    private static (string?, string?, string?, string[]) Describe(string? name, string? message, string? debugId, IEnumerable<string?>? issues) =>
        (name, message, debugId, issues?.Where(i => i is not null).Select(i => i!).ToArray() ?? Array.Empty<string>());

    private CancellationTokenSource Budget(bool write, CancellationToken ct)
    {
        // A write runs on the budget alone so a hang-up never cuts it after PayPal may have acted.
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<T> Run<T, TErr>(string op, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> call,
        Func<TErr, (string? Name, string? Message, string? DebugId, string[] Issues)?> read) where TErr : ApiError
    {
        try
        {
            using var cts = Budget(write, ct);
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var d = read(ex.Error);
            throw Translate(ex, op, write, d);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException && !(ct.IsCancellationRequested && !write))
        {
            throw Translate(ex, op, write, null);
        }
    }

    private PaymentException Translate(Exception ex, string op, bool write, (string? Name, string? Message, string? DebugId, string[] Issues)? d)
    {
        switch (ex)
        {
            case ApiException api:
                {
                    int status = (int)api.StatusCode;
                    var issues = d?.Issues ?? Array.Empty<string>();
                    var detail = d is { } x ? $"{x.Name}: {x.Message}{(issues.Length > 0 ? " [" + string.Join(", ", issues) + "]" : "")}".Trim() : $"HTTP {status}";
                    _logger.LogWarning("PayPal {Op} failed: status={Status} debugId={DebugId} detail={Detail}", op, status, d?.DebugId, detail);
                    if (status is >= 200 and < 300)
                        return new PaymentException(502, "paypal_unexpected_response", "PayPal returned a response that could not be processed.", ex) { OutcomeUnknown = write };
                    var (code, http) = status switch
                    {
                        400 or 422 => ("paypal_rejected", 422),
                        409 => ("paypal_conflict", 409),
                        404 => ("paypal_not_found", 404),
                        429 => ("paypal_busy", 503),
                        _ => ("paypal_unavailable", 502)
                    };
                    var msg = http == 502 ? "PayPal is unavailable or rejected our credentials." : $"PayPal rejected the request. {detail}";
                    return new PaymentException(http, code, msg, ex) { Issues = issues, DebugId = d?.DebugId };
                }
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "PayPal {Op} outcome unknown (transport)", op);
                return new PaymentException(504, "paypal_outcome_unknown",
                    write ? "PayPal did not answer; the outcome is unknown. Repeat the same request - it is safe." : "PayPal did not answer.", ex)
                { OutcomeUnknown = write };
            case AuthSchemeException:
                _logger.LogError(ex, "PayPal {Op}: credentials could not be applied", op);
                return new PaymentException(502, "paypal_unavailable", "PayPal is unavailable or rejected our credentials.", ex);
            default:
                _logger.LogError(ex, "PayPal {Op} failed unexpectedly", op);
                return new PaymentException(502, "paypal_unavailable", "PayPal call failed.", ex) { OutcomeUnknown = write };
        }
    }
}
