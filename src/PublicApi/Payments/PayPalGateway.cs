using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Sdk = PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One-off card input. Never logged, never persisted.</summary>
public sealed class CardInput
{
    public string? Number { get; init; }
    public string? Expiry { get; init; }
    public string? SecurityCode { get; init; }
    public string? Name { get; init; }
    public override string ToString() => "[card details redacted]";
}

public sealed record AuthorizationInfo(
    string? PayPalOrderId, string AuthorizationId, string Status,
    DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? CardBrand, string? CardLast4);

public sealed record CaptureInfo(string CaptureId, string Status, decimal Amount, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string RefundId, string Status, decimal Amount);

public sealed record VaultedCard(string VaultId, string CustomerId, string Brand, string Last4, string Expiry);

public sealed record SearchRow(string TransactionId, string? CustomId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, DateTimeOffset? InitiatedAt);

public sealed record SearchPage(IReadOnlyList<SearchRow> Rows, int Page, int TotalPages, int TotalItems, string? LastRefreshed);

/// <summary>
/// The only place that talks to the PayPal Server SDK. Translates every SDK failure into a
/// <see cref="PaymentException"/> family member with a caller-safe message.
/// </summary>
public sealed class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency!.Trim().ToUpperInvariant();

    public static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal ParseMoney(string? v) => decimal.Parse(v ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);
    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ───────────────────────── authorize ─────────────────────────

    /// <summary>Holds <paramref name="amount"/>; the same <paramref name="requestKey"/> replays the original result.</summary>
    public Task<AuthorizationInfo> AuthorizeAsync(string requestKey, int orderId, decimal amount,
        CardInput? card, string? vaultId)
    {
        return Run("CreateOrder", write: true, CancellationToken.None, async ct =>
        {
            var cardRequest = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Name = card!.Name,
                    Number = card.Number,
                    Expiry = NormalizeExpiry(card.Expiry),
                    SecurityCode = card.SecurityCode
                };

            Sdk.Order order;
            try
            {
                order = await _client.Orders.CreateOrder(new PayPalServerSdk.Requests.Orders.CreateOrderRequest
                {
                    PayPalRequestId = requestKey,
                    Prefer = "return=representation",
                    Body = new OrderRequest
                    {
                        Intent = CheckoutPaymentIntent.Authorize,
                        PurchaseUnits =
                        [
                            new PurchaseUnitRequest
                            {
                                CustomId = "eshop-order-" + orderId.ToString(CultureInfo.InvariantCulture),
                                Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Money(amount) }
                            }
                        ],
                        PaymentSource = new PaymentSource { Card = cardRequest }
                    }
                }, cancellationToken: ct);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                throw Refused("CreateOrder", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }

            var auth = FindAuthorization(order.PurchaseUnits);
            if (auth is null)
            {
                if (order.Status is not null && order.Status == OrderStatus.PayerActionRequired)
                    throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser; this API cannot complete that step.");

                // Not authorized in one step: authorize the created order, replaying under a derived key.
                Sdk.OrderAuthorizeResponse authorized;
                try
                {
                    authorized = await _client.Orders.AuthorizeOrder(new PayPalServerSdk.Requests.Orders.AuthorizeOrderRequest
                    {
                        Id = order.Id!,
                        PayPalRequestId = "authz-" + requestKey,
                        Prefer = "return=representation",
                        Body = new OrderAuthorizeRequest
                        {
                            PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                        }
                    }, cancellationToken: ct);
                }
                catch (ApiException<AuthorizeOrderError> ex)
                {
                    throw Refused("AuthorizeOrder", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
                }
                auth = FindAuthorization(authorized.PurchaseUnits)
                    ?? throw new PaymentException(502, "PayPal did not return an authorization for the order.");
                return ToInfo(order.Id, auth, authorized.PaymentSource?.Card?.Brand?.Value, authorized.PaymentSource?.Card?.LastDigits);
            }

            return ToInfo(order.Id, auth, order.PaymentSource?.Card?.Brand?.Value, order.PaymentSource?.Card?.LastDigits);
        });
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.Select(u => u.Payments?.Authorizations?.FirstOrDefault()).FirstOrDefault(a => a?.Id is not null);

    private static AuthorizationInfo ToInfo(string? orderId, AuthorizationWithAdditionalData a, string? brand, string? last4)
    {
        if (a.Status is not null && (a.Status == AuthorizationStatus.Denied))
            throw new PaymentException(422, "The card was declined by PayPal.");
        return new AuthorizationInfo(orderId, a.Id!, a.Status?.Value ?? "UNKNOWN",
            ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), brand, last4);
    }

    private static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry)) return expiry;
        var e = expiry.Trim();
        // accept YYYY-MM, MM/YY, MM/YYYY
        if (e.Length == 7 && e[4] == '-') return e;
        var parts = e.Split('/');
        if (parts.Length == 2)
        {
            var year = parts[1].Length == 2 ? "20" + parts[1] : parts[1];
            return $"{year}-{parts[0].PadLeft(2, '0')}";
        }
        return e;
    }

    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Run("GetAuthorizedPayment", write: false, ct, async token =>
        {
            try
            {
                var a = await _client.Payments.GetAuthorizedPayment(
                    new PayPalServerSdk.Requests.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                    cancellationToken: token);
                return new AuthorizationInfo(null, a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN",
                    ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), null, null);
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                throw Refused("GetAuthorizedPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }
        });

    public Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestKey) =>
        Run("ReauthorizePayment", write: true, CancellationToken.None, async ct =>
        {
            try
            {
                var a = await _client.Payments.ReauthorizePayment(new PayPalServerSdk.Requests.Payments.ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestKey,
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest { Amount = new Sdk.Money { CurrencyCode = Currency, Value = Money(amount) } }
                }, cancellationToken: ct);
                return new AuthorizationInfo(null, a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN",
                    ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), null, null);
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                throw Refused("ReauthorizePayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }
        });

    // ───────────────────────── capture ─────────────────────────

    public Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestKey) =>
        Run("CaptureAuthorizedPayment", write: true, CancellationToken.None, async ct =>
        {
            Sdk.CapturedPayment c;
            try
            {
                c = await _client.Payments.CaptureAuthorizedPayment(new PayPalServerSdk.Requests.Payments.CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestKey,
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Sdk.Money { CurrencyCode = Currency, Value = Money(amount) },
                        FinalCapture = true
                    }
                }, cancellationToken: ct);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                throw Refused("CaptureAuthorizedPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }

            var info = ToCapture(c);
            if (info.Fee is null || info.Net is null)
            {
                // Minimal or still-pending capture: ask PayPal again; never invent fee/net.
                try { info = await GetCaptureCoreAsync(info.CaptureId, ct); }
                catch (PaymentException) { /* keep what we have; fee/net stay null */ }
            }
            return info;
        });

    private async Task<CaptureInfo> GetCaptureCoreAsync(string captureId, CancellationToken ct)
    {
        try
        {
            var c = await _client.Payments.GetCapturedPayment(
                new PayPalServerSdk.Requests.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
            return ToCapture(c);
        }
        catch (ApiException<GetCapturedPaymentError> ex)
        {
            throw Refused("GetCapturedPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
        }
    }

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Run("GetCapturedPayment", write: false, ct, token => GetCaptureCoreAsync(captureId, token));

    private static CaptureInfo ToCapture(Sdk.CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id ?? throw new PaymentException(502, "PayPal returned a capture without an id."),
            c.Status?.Value ?? "UNKNOWN",
            ParseMoney(c.Amount?.Value ?? b?.GrossAmount?.Value),
            b?.PaypalFee is { } f ? ParseMoney(f.Value) : null,
            b?.NetAmount is { } n ? ParseMoney(n.Value) : null);
    }

    // ───────────────────────── void / refund ─────────────────────────

    public Task<string> VoidAsync(string authorizationId, string requestKey) =>
        Run("VoidPayment", write: true, CancellationToken.None, async ct =>
        {
            try
            {
                var a = await _client.Payments.VoidPayment(new PayPalServerSdk.Requests.Payments.VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestKey,
                    Prefer = "return=representation"
                }, cancellationToken: ct);
                return a?.Status?.Value ?? "VOIDED";
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                throw Refused("VoidPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }
        });

    public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestKey) =>
        Run("RefundCapturedPayment", write: true, CancellationToken.None, async ct =>
        {
            try
            {
                var r = await _client.Payments.RefundCapturedPayment(new PayPalServerSdk.Requests.Payments.RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestKey,
                    Prefer = "return=representation",
                    Body = new RefundRequest
                    {
                        Amount = new Sdk.Money { CurrencyCode = Currency, Value = Money(amount) }
                    }
                }, cancellationToken: ct);
                return new RefundInfo(r.Id ?? throw new PaymentException(502, "PayPal returned a refund without an id."),
                    r.Status?.Value ?? "UNKNOWN", r.Amount is { } a ? ParseMoney(a.Value) : amount);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw Refused("RefundCapturedPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }
        });

    public Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct) =>
        Run("GetRefund", write: false, ct, async token =>
        {
            try
            {
                var r = await _client.Payments.GetRefund(
                    new PayPalServerSdk.Requests.Payments.GetRefundRequest { RefundId = refundId }, cancellationToken: token);
                return new RefundInfo(r.Id ?? refundId, r.Status?.Value ?? "UNKNOWN", r.Amount is { } a ? ParseMoney(a.Value) : 0m);
            }
            catch (ApiException<GetRefundError> ex)
            {
                throw Refused("GetRefund", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);
            }
        });

    // ───────────────────────── vault ─────────────────────────

    public Task<VaultedCard> VaultCardAsync(string requestKey, string merchantCustomerId, CardInput card) =>
        Run("CreatePaymentToken", write: true, CancellationToken.None, async ct =>
        {
            try
            {
                var t = await _client.Vault.CreatePaymentToken(new PayPalServerSdk.Requests.Vault.CreatePaymentTokenRequest
                {
                    PayPalRequestId = requestKey,
                    Body = new PaymentTokenRequest
                    {
                        Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Card = new PaymentTokenRequestCard
                            {
                                Name = card.Name,
                                Number = card.Number,
                                Expiry = NormalizeExpiry(card.Expiry),
                                SecurityCode = card.SecurityCode
                            }
                        }
                    }
                }, cancellationToken: ct);
                return ToVaulted(t, card);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                throw Refused("CreatePaymentToken", ex.StatusCode, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null, ex);
            }
        });

    private static VaultedCard ToVaulted(Sdk.PaymentTokenResponse t, CardInput card)
    {
        if (t.Id is null)
            throw new PaymentException(422, "PayPal did not vault the card (it may require shopper approval, which this API cannot perform).");
        var c = t.PaymentSource?.Card;
        var digits = (card.Number ?? "").Where(char.IsDigit).ToArray();
        var last4 = c?.LastDigits ?? (digits.Length >= 4 ? new string(digits[^4..]) : "");
        return new VaultedCard(t.Id, t.Customer?.Id ?? "", c?.Brand?.Value ?? "UNKNOWN", last4,
            c?.Expiry ?? NormalizeExpiry(card.Expiry) ?? "");
    }

    /// <summary>Returns true when the token still exists at PayPal.</summary>
    public Task<bool> VaultTokenExistsAsync(string vaultId, CancellationToken ct) =>
        Run("GetPaymentToken", write: false, ct, async token =>
        {
            try
            {
                var t = await _client.Vault.GetPaymentToken(new PayPalServerSdk.Requests.Vault.GetPaymentTokenRequest { Id = vaultId },
                    cancellationToken: token);
                return t.Id is not null;
            }
            catch (ApiException<GetPaymentTokenError> ex) when ((int)ex.StatusCode == 404)
            {
                return false;
            }
            catch (ApiException<GetPaymentTokenError> ex)
            {
                throw Refused("GetPaymentToken", ex.StatusCode, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null, ex);
            }
        });

    public Task DeleteVaultTokenAsync(string vaultId) =>
        Run<bool>("DeletePaymentToken", write: true, CancellationToken.None, async ct =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(new PayPalServerSdk.Requests.Vault.DeletePaymentTokenRequest { Id = vaultId },
                    cancellationToken: ct);
                return true;
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                throw Refused("DeletePaymentToken", ex.StatusCode, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null, ex);
            }
        });

    // ───────────────────────── reconciliation ─────────────────────────

    public Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct) =>
        Run("SearchTransactions", write: false, ct, async token =>
        {
            Sdk.SearchResponse r;
            try
            {
                r = await _client.TransactionSearch.SearchTransactions(new PayPalServerSdk.Requests.TransactionSearch.SearchTransactionsRequest
                {
                    StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    Fields = "transaction_info",
                    PageSize = 500,
                    Page = page
                }, cancellationToken: token);
            }
            catch (ApiException<RawError> ex)
            {
                throw new ProviderRefusedException((int)ex.StatusCode, "PayPal transaction search failed.", null,
                    new[] { $"HTTP {(int)ex.StatusCode}" }, ex);
            }

            var rows = (r.TransactionDetails ?? Array.Empty<TransactionDetails>())
                .Select(d => d.TransactionInfo)
                .Where(i => i?.TransactionId is not null)
                .Select(i => new SearchRow(i!.TransactionId!, i.CustomField, i.TransactionEventCode, i.TransactionStatus,
                    i.TransactionAmount is { } m ? ParseMoney(m.Value) : null, i.TransactionAmount?.CurrencyCode,
                    ParseTime(i.TransactionInitiationDate)))
                .ToList();
            return new SearchPage(rows, r.Page ?? page, r.TotalPages ?? page, r.TotalItems ?? rows.Count, r.LastRefreshedDatetime);
        });

    // ───────────────────────── plumbing ─────────────────────────

    /// <summary>
    /// One ladder for every call. Writes run on their own 45s budget (a hung-up caller must not cut a write
    /// PayPal may already be carrying out); reads are also bound to the caller's token.
    /// </summary>
    private async Task<T> Run<T>(string op, bool write, CancellationToken caller, Func<CancellationToken, Task<T>> call)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (PaymentException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new ProviderUnavailableException($"PayPal {op} outcome unknown: the response could not be read.", ex);
            throw new ProviderRefusedException((int)ex.StatusCode, $"PayPal rejected {op}.", null, Array.Empty<string>(), ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {Status}", op, (int)ex.StatusCode);
            throw new ProviderRefusedException((int)ex.StatusCode, $"PayPal rejected {op}.", null, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out after {Timeout}", op, ex.Timeout);
            throw new ProviderUnavailableException($"PayPal {op} did not answer in time; the outcome is unknown, retry the same request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failure: {Type}", op, ex.InnerException?.GetType().Name);
            throw new ProviderUnavailableException($"PayPal {op} could not be completed; the outcome is unknown, retry the same request.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were refused or are missing");
            throw new PaymentException(502, "Payment provider is unavailable.", null, null, ex);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new ProviderUnavailableException($"PayPal {op} exceeded its time budget; the outcome is unknown, retry the same request.");
        }
    }

    private ProviderRefusedException Refused(string op, System.Net.HttpStatusCode status, Sdk.Error? e, Exception inner)
    {
        var issues = e?.Details?.Select(d => d.Issue).Where(i => i is not null).Select(i => i!).ToList() ?? new List<string>();
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} {Issues} debug_id={DebugId}", op, (int)status, e?.Name, string.Join(",", issues), e?.DebugId);
        return new ProviderRefusedException((int)status, Describe(op, e?.Name, e?.Message, issues), e?.DebugId, issues, inner);
    }

    private ProviderRefusedException Refused(string op, System.Net.HttpStatusCode status, ErrorPaymentMethodTokens? e, Exception inner)
    {
        var issues = e?.Details?.Select(d => d.Issue).Where(i => i is not null).Select(i => i!).ToList() ?? new List<string>();
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} {Issues} debug_id={DebugId}", op, (int)status, e?.Name, string.Join(",", issues), e?.DebugId);
        return new ProviderRefusedException((int)status, Describe(op, e?.Name, e?.Message, issues), e?.DebugId, issues, inner);
    }

    private static string Describe(string op, string? name, string? message, IReadOnlyList<string> issues) =>
        $"PayPal rejected {op}: {name ?? "error"}{(issues.Count > 0 ? " (" + string.Join(", ", issues) + ")" : "")}"
        + (string.IsNullOrWhiteSpace(message) ? "" : $" - {message}");
}
