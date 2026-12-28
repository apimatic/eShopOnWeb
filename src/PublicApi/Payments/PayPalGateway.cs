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
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details exist only in request-scoped objects of this type; they are never stored or logged.</summary>
public sealed record CardInput(string? Name, string Number, string Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);

public sealed record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string CountryCode);

public sealed record VaultedCard(string TokenId, string Brand, string LastDigits, string Expiry);

public sealed record AuthorizationInfo(string Id, string Status, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record AuthorizeResult(string PayPalOrderId, AuthorizationInfo Authorization, string? Brand, string? LastDigits);

public sealed record CaptureInfo(string Id, string Status, decimal? Gross, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string Id, string Status, decimal? Amount);

public sealed record TransactionRow(string? TransactionId, string? ReferenceId, string? InvoiceId, string? EventCode,
    string? Status, string? Currency, decimal? Amount, decimal? Fee, DateTimeOffset? InitiatedAt);

public sealed record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages);

/// <summary>
/// The only place that talks to PayPal, always through PayPalServerSdk. Translates SDK failures into
/// <see cref="PaymentException"/> and never logs request models.
/// </summary>
public sealed class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.Currency!.Trim().ToUpperInvariant();

    public static string FormatMoney(decimal value) => value.ToString("F2", CultureInfo.InvariantCulture);

    private Money ToMoney(decimal value) => new() { CurrencyCode = Currency, Value = FormatMoney(value) };

    private static decimal? Parse(Money? money) =>
        money is not null && decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static decimal? Parse(MoneyTransactionSearch? money) =>
        money is not null && decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------------------------------------------------------------- saved cards

    public Task<VaultedCard> CreateVaultCard(CardInput card, string shopperKey, string requestId) =>
        Run("vault.create", true, async ct =>
        {
            try
            {
                var response = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
                {
                    PayPalRequestId = requestId,
                    Body = new PaymentTokenRequest
                    {
                        Customer = new Customer { MerchantCustomerId = shopperKey },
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
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(response.Id))
                    throw new PaymentException(PaymentFailureKind.UnknownOutcome, "PayPal did not return a vault token id.");
                if (response.Links?.Any(l => IsPayerAction(l.Rel)) == true)
                    throw PayerAction();

                var c = response.PaymentSource?.Card;
                return new VaultedCard(response.Id, c?.Brand?.Value ?? "UNKNOWN", c?.LastDigits ?? string.Empty, c?.Expiry ?? card.Expiry);
            }
            catch (ApiException<PayPalServerSdk.Errors.CreatePaymentTokenError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? Describe(e) : null);
            }
        });

    public Task DeleteVaultToken(string tokenId) =>
        Run("vault.delete", false, async ct =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
                return true;
            }
            catch (ApiException<PayPalServerSdk.Errors.DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return true; // already gone is the success
            }
            catch (ApiException<PayPalServerSdk.Errors.DeletePaymentTokenError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? Describe(e) : null);
            }
        });

    // ---------------------------------------------------------------- authorize

    public Task<AuthorizeResult> Authorize(string invoiceId, decimal amount, CardInput? card, string? vaultTokenId, string requestId) =>
        Run("orders.authorize", true, async ct =>
        {
            Order order;
            try
            {
                order = await _client.Orders.CreateOrder(new CreateOrderRequest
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
                                InvoiceId = invoiceId,
                                CustomId = invoiceId,
                                Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatMoney(amount) }
                            }
                        ],
                        PaymentSource = new PayPalServerSdk.Models.PaymentSource
                        {
                            Card = vaultTokenId is not null
                                ? new CardRequest { VaultId = vaultTokenId }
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
                }, cancellationToken: ct);
            }
            catch (ApiException<PayPalServerSdk.Errors.CreateOrderError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }

            if (order.Status == OrderStatus.PayerActionRequired || order.Links?.Any(l => IsPayerAction(l.Rel)) == true)
                throw PayerAction();

            var auth = FindAuthorization(order.PurchaseUnits);
            var brand = order.PaymentSource?.Card?.Brand?.Value;
            var last = order.PaymentSource?.Card?.LastDigits;
            if (auth is null)
            {
                // Create did not authorize by itself: authorize the same order, same source.
                try
                {
                    var authorized = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                    {
                        Id = order.Id!,
                        PayPalRequestId = requestId + "-a",
                        Prefer = "return=representation",
                        Body = new OrderAuthorizeRequest
                        {
                            PaymentSource = new OrderAuthorizeRequestPaymentSource
                            {
                                Card = vaultTokenId is not null
                                    ? new CardRequest { VaultId = vaultTokenId }
                                    : new CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode, BillingAddress = ToAddress(card.BillingAddress) }
                            }
                        }
                    }, cancellationToken: ct);
                    if (authorized.Status == OrderStatus.PayerActionRequired || authorized.Links?.Any(l => IsPayerAction(l.Rel)) == true)
                        throw PayerAction();
                    auth = FindAuthorization(authorized.PurchaseUnits);
                    brand ??= authorized.PaymentSource?.Card?.Brand?.Value;
                }
                catch (ApiException<PayPalServerSdk.Errors.AuthorizeOrderError> ex)
                {
                    throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
                }
            }

            if (auth is null || string.IsNullOrEmpty(auth.Id))
                throw new PaymentException(PaymentFailureKind.Rejected, "PayPal did not authorize the payment.");
            if (auth.Status is { } s && (s == AuthorizationStatus.Denied))
                throw new PaymentException(PaymentFailureKind.Rejected, "PayPal denied the authorization.");

            return new AuthorizeResult(order.Id!, ToInfo(auth), brand, last);
        });

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();

    private static AuthorizationInfo ToInfo(AuthorizationWithAdditionalData a) =>
        new(a.Id!, a.Status?.Value ?? "UNKNOWN", ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    public Task<AuthorizationInfo> GetAuthorization(string authorizationId) =>
        Run("payments.get-authorization", false, async ct =>
        {
            try
            {
                var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
                return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
            }
            catch (ApiException<PayPalServerSdk.Errors.GetAuthorizedPaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    public Task<AuthorizationInfo> Reauthorize(string authorizationId, decimal amount, string requestId) =>
        Run("payments.reauthorize", true, async ct =>
        {
            try
            {
                var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest { Amount = ToMoney(amount) }
                }, cancellationToken: ct);
                return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
            }
            catch (ApiException<PayPalServerSdk.Errors.ReauthorizePaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    // ---------------------------------------------------------------- capture / void / refund

    public Task<CaptureInfo> Capture(string authorizationId, decimal amount, string requestId) =>
        Run("payments.capture", true, async ct =>
        {
            CapturedPayment c;
            try
            {
                c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new CaptureRequest { Amount = ToMoney(amount), FinalCapture = true }
                }, cancellationToken: ct);
            }
            catch (ApiException<PayPalServerSdk.Errors.CaptureAuthorizedPaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }

            if (c.SellerReceivableBreakdown is null && c.Id is not null)
            {
                // minimal/pending response: read the capture back for the fee breakdown
                try { c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = c.Id }, cancellationToken: ct); }
                catch (ApiException) { /* keep what we have; fee/net stay null rather than invented */ }
            }
            return ToCapture(c.Id!, c.Status?.Value, c.SellerReceivableBreakdown, c.Amount);
        });

    private static CaptureInfo ToCapture(string id, string? status, SellerReceivableBreakdown? b, Money? amount) =>
        new(id, status ?? "UNKNOWN", Parse(b?.GrossAmount) ?? Parse(amount), Parse(b?.PaypalFee), Parse(b?.NetAmount));

    public Task<CaptureInfo?> GetCapture(string captureId) =>
        Run<CaptureInfo?>("payments.get-capture", false, async ct =>
        {
            try
            {
                var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
                return ToCapture(c.Id ?? captureId, c.Status?.Value, c.SellerReceivableBreakdown, c.Amount);
            }
            catch (ApiException<PayPalServerSdk.Errors.GetCapturedPaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    /// <summary>Finds the capture PayPal holds for an order (used to settle a capture whose answer was lost).</summary>
    public Task<CaptureInfo?> FindCapture(string payPalOrderId) =>
        Run<CaptureInfo?>("orders.find-capture", false, async ct =>
        {
            try
            {
                var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct);
                var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault();
                return c?.Id is null ? null : ToCapture(c.Id, c.Status?.Value, c.SellerReceivableBreakdown, c.Amount);
            }
            catch (ApiException<PayPalServerSdk.Errors.GetOrderError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    public Task<string> VoidAuthorization(string authorizationId, string requestId) =>
        Run("payments.void", true, async ct =>
        {
            try
            {
                var a = await _client.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                }, cancellationToken: ct);
                return a.Status?.Value ?? AuthorizationStatus.Voided.Value;
            }
            catch (ApiException<PayPalServerSdk.Errors.VoidPaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    public Task<RefundInfo> Refund(string captureId, decimal amount, string customId, string requestId) =>
        Run("payments.refund", true, async ct =>
        {
            try
            {
                var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest { Amount = ToMoney(amount), CustomId = customId }
                }, cancellationToken: ct);
                if (string.IsNullOrEmpty(r.Id))
                    throw new PaymentException(PaymentFailureKind.UnknownOutcome, "PayPal did not return a refund id.");
                return new RefundInfo(r.Id, r.Status?.Value ?? "UNKNOWN", Parse(r.Amount) ?? amount);
            }
            catch (ApiException<PayPalServerSdk.Errors.RefundCapturedPaymentError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.TryGetError(out var e) ? Describe(e) : null);
            }
        });

    // ---------------------------------------------------------------- reporting

    public Task<TransactionPage> SearchTransactions(DateTimeOffset from, DateTimeOffset to, int page, int pageSize) =>
        Run("transactions.search", false, async ct =>
        {
            try
            {
                var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                {
                    StartDate = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    EndDate = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    BalanceAffectingRecordsOnly = "N",
                    Page = page,
                    PageSize = pageSize
                }, cancellationToken: ct);

                var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(t => t is not null)
                    .Select(t => new TransactionRow(t!.TransactionId, t.PaypalReferenceId, t.InvoiceId, t.TransactionEventCode,
                        t.TransactionStatus, t.TransactionAmount?.CurrencyCode, Parse(t.TransactionAmount), Parse(t.FeeAmount),
                        ParseTime(t.TransactionInitiationDate)))
                    .ToList();
                return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex.StatusCode, null);
            }
        });

    // ---------------------------------------------------------------- plumbing

    private static Address? ToAddress(BillingAddressInput? a) => a is null ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode
    };

    private static bool IsPayerAction(string? rel) =>
        rel is not null && (rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)
                            || rel.Equals("approve", StringComparison.OrdinalIgnoreCase));

    private static PaymentException PayerAction() => new(PaymentFailureKind.PayerActionRequired,
        "PayPal requires the shopper to approve this payment in a browser (3-D Secure / payer action). This API only supports direct card payments that need no approval.");

    private sealed record PayPalErrorInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static PayPalErrorInfo Describe(Error e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).ToList());

    private static PayPalErrorInfo Describe(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).ToList());

    private PaymentException Translate(HttpStatusCode status, PayPalErrorInfo? e)
    {
        var issues = e?.Issues ?? Array.Empty<string>();
        var code = (int)status;
        _logger.LogWarning("PayPal call failed: status={Status} name={Name} debugId={DebugId} issues={Issues}",
            code, e?.Name, e?.DebugId, string.Join(",", issues));

        var detail = issues.Count > 0 ? $" ({string.Join(", ", issues)})" : string.Empty;
        return code switch
        {
            401 or 403 => new PaymentException(PaymentFailureKind.Unavailable, "The payment provider is unavailable.", status, e?.DebugId, issues),
            404 => new PaymentException(PaymentFailureKind.NotFound, "PayPal does not know this resource." + detail, status, e?.DebugId, issues),
            409 => new PaymentException(PaymentFailureKind.Conflict, "PayPal refused the operation in the current state." + detail, status, e?.DebugId, issues),
            429 or >= 500 => new PaymentException(PaymentFailureKind.Unavailable, "The payment provider is temporarily unavailable.", status, e?.DebugId, issues),
            _ => new PaymentException(PaymentFailureKind.Rejected, "PayPal rejected the request." + detail, status, e?.DebugId, issues)
        };
    }

    /// <summary>
    /// One boundary for every call: whole-call budget (writes are not cut by the caller hanging up),
    /// one replay on a dropped connection (same PayPal-Request-Id, so PayPal answers with what it did),
    /// and the SDK exception families mapped to <see cref="PaymentException"/>.
    /// </summary>
    private async Task<T> Run<T>(string operation, bool replaySameKey, Func<CancellationToken, Task<T>> call)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var budget = new CancellationTokenSource(CallBudget);
            try
            {
                var result = await call(budget.Token);
                _logger.LogInformation("PayPal {Operation} succeeded", operation);
                return result;
            }
            catch (PaymentException)
            {
                throw;
            }
            catch (SdkConnectionException ex) when (replaySameKey && attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal {Operation}: connection failed, replaying once with the same request id", operation);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentException(PaymentFailureKind.UnknownOutcome,
                    "The payment provider did not answer; the outcome is unknown. Repeat the same request to settle it.", inner: ex);
            }
            catch (ResponseDeserializationException ex)
            {
                var ok = (int)ex.StatusCode is >= 200 and < 300;
                throw new PaymentException(ok ? PaymentFailureKind.UnknownOutcome : PaymentFailureKind.Rejected,
                    ok ? "The payment provider's answer could not be read; the outcome is unknown. Repeat the same request to settle it."
                       : "The payment provider rejected the request.", ex.StatusCode, inner: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "PayPal {Operation}: credentials missing or refused", operation);
                throw new PaymentException(PaymentFailureKind.Unavailable, "The payment provider is unavailable.", inner: ex);
            }
            catch (ApiException ex)
            {
                // an ApiException<TError> the operation's own catch did not type (e.g. an undeclared body)
                throw Translate(ex.StatusCode, null);
            }
            catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
            {
                throw new PaymentException(PaymentFailureKind.UnknownOutcome,
                    "The payment provider took too long; the outcome is unknown. Repeat the same request to settle it.", inner: ex);
            }
        }
    }
}
