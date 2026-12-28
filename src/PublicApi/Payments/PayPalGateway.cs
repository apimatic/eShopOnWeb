using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

public record BillingAddressInput(string CountryCode, string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode);
public record CardInput(string Number, string Expiry, string SecurityCode, string Name, BillingAddressInput BillingAddress);
public record AuthResult(string PayPalOrderId, string AuthorizationId, string Status, decimal Amount, string Currency, DateTimeOffset? ExpiresAt, string? Brand, string? LastDigits);
public record AuthState(string Id, string Status, decimal Amount, DateTimeOffset? ExpiresAt);
public record CaptureResult(string CaptureId, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundResult(string RefundId, string Status, decimal Amount, string? CustomId);
public record SavedCard(string Id, string? Brand, string? LastDigits, string? Expiry);
public record SavedCardList(IReadOnlyList<SavedCard> Cards, bool Truncated, int? TotalItems);
public record PayPalTransaction(string TransactionId, string? ReferenceId, string? EventCode, string? Status, string? InitiatedAt, decimal? Amount, string? Currency, decimal? Fee, string? InvoiceId, string? CustomField);
public record TransactionSearchResult(IReadOnlyList<PayPalTransaction> Transactions, bool IsComplete, int? TotalItems, string? LastRefreshed, string? Problem);

/// <summary>The only place that talks to PayPal, always through the paypal-server-sdk client.</summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.CurrencyCode;

    // ---------- money helpers ----------
    public static string Format(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            throw new PaymentException(422, "invalid_amount", "Amount must be positive and an exact number of cents.");
        return amount.ToString("F2", CultureInfo.InvariantCulture);
    }

    public static decimal? Parse(Money? m) =>
        m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static decimal? Parse(MoneyTransactionSearch? m) =>
        m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private Money Money(decimal amount) => new() { CurrencyCode = _settings.CurrencyCode, Value = Format(amount) };

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static string CustomerKey(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop-customer:" + userName.Trim().ToLowerInvariant()));
        return "u" + Convert.ToHexString(hash)[..21].ToLowerInvariant(); // 22 chars: the live API rejected longer customer ids
    }

    // ---------- pay / authorize ----------
    public async Task<AuthResult> AuthorizeAsync(string requestKey, string customId, decimal amount,
        CardInput? card, string? vaultId, CancellationToken ct)
    {
        var value = Format(amount);
        CardRequest cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress)
            };

        var created = await CallE<PayPalServerSdk.Models.Order, CreateOrderError>(
            () => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = Truncate("pay:" + requestKey),
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = value }
                        }
                    ],
                    PaymentSource = new PaymentSource { Card = cardRequest }
                }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);

        if (Is(created.Status, "PAYER_ACTION_REQUIRED") || created.Links?.Any(l => l.Rel == "payer-action") == true)
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser; that flow is not supported.", null);

        var auth = created.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        string? brand = created.PaymentSource?.Card?.Brand?.ToString();
        string? last = created.PaymentSource?.Card?.LastDigits;

        if (auth is null)
        {
            var authorized = await CallE<OrderAuthorizeResponse, AuthorizeOrderError>(
                () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = created.Id!,
                    PayPalRequestId = Truncate("auth:" + requestKey),
                    Prefer = Representation
                }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
            if (Is(authorized.Status, "PAYER_ACTION_REQUIRED"))
                throw new PaymentException(422, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser; that flow is not supported.", null);
            var a = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            if (a is null)
                throw new PaymentException(422, "no_authorization", "PayPal did not return an authorization for this order.");
            brand ??= authorized.PaymentSource?.Card?.Brand?.ToString();
            last ??= authorized.PaymentSource?.Card?.LastDigits;
            return ToResult(created.Id!, a.Id!, a.Status?.ToString(), Parse(a.Amount), a.ExpirationTime, brand, last, amount);
        }

        return ToResult(created.Id!, auth.Id!, auth.Status?.ToString(), Parse(auth.Amount), auth.ExpirationTime, brand, last, amount);
    }

    private AuthResult ToResult(string orderId, string authId, string? status, decimal? amount, string? expires, string? brand, string? last, decimal requested)
    {
        if (status is null || Is(status, "DENIED") || Is(status, "VOIDED"))
            throw new PaymentException(422, "authorization_denied", $"PayPal did not authorize the payment (status {status}).");
        return new AuthResult(orderId, authId, status, amount ?? requested, _settings.CurrencyCode, ParseTime(expires), brand, last);
    }

    public Task<AuthState> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        CallE<PaymentAuthorization, GetAuthorizedPaymentError>(
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? x : null)
        .ContinueWith(t => ToState(t.Result), ct);

    private static AuthState ToState(PaymentAuthorization a) =>
        new(a.Id ?? string.Empty, a.Status?.ToString() ?? string.Empty, Parse(a.Amount) ?? 0m, ParseTime(a.ExpirationTime));

    public async Task<AuthState> ReauthorizeAsync(string authorizationId, decimal amount, string key, CancellationToken ct)
    {
        var r = await CallE<PaymentAuthorization, ReauthorizePaymentError>(
            () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = Truncate("reauth:" + key),
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = Money(amount) }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        return ToState(r);
    }

    public async Task<AuthState> VoidAsync(string authorizationId, CancellationToken ct)
    {
        await CallE<PaymentAuthorization, VoidPaymentError>(
            () => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = Truncate("void:" + authorizationId),
                Prefer = Representation
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        // read back: the void response may be empty under some Prefer settings
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    // ---------- capture ----------
    public async Task<CaptureResult> CaptureAsync(string authorizationId, CancellationToken ct)
    {
        var c = await CallE<CapturedPayment, CaptureAuthorizedPaymentError>(
            () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = Truncate("capture:" + authorizationId),
                Prefer = Representation,
                Body = new CaptureRequest { FinalCapture = true }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        return ToCapture(c);
    }

    private static CaptureResult ToCapture(CapturedPayment c) =>
        new(c.Id ?? string.Empty, c.Status?.ToString() ?? string.Empty, Parse(c.Amount) ?? Parse(c.SellerReceivableBreakdown?.GrossAmount),
            Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount));

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct) =>
        ToCapture(await CallE<CapturedPayment, GetCapturedPaymentError>(
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? x : null));

    /// <summary>PayPal's own record of captures/refunds under an order.</summary>
    public async Task<(IReadOnlyList<CaptureResult> Captures, IReadOnlyList<RefundResult> Refunds)> GetOrderPaymentsAsync(string payPalOrderId, CancellationToken ct)
    {
        var o = await CallE<PayPalServerSdk.Models.Order, GetOrderError>(
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? x : null);
        var payments = o.PurchaseUnits?.FirstOrDefault()?.Payments;
        var captures = (payments?.Captures ?? []).Select(c => new CaptureResult(c.Id ?? "", c.Status?.ToString() ?? "", Parse(c.Amount),
            Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount))).ToList();
        var refunds = (payments?.Refunds ?? []).Select(r => new RefundResult(r.Id ?? "", r.Status?.ToString() ?? "", Parse(r.Amount) ?? 0m, r.CustomId)).ToList();
        return (captures, refunds);
    }

    // ---------- refund ----------
    public async Task<RefundResult> RefundAsync(string captureId, decimal amount, string callerKey, CancellationToken ct)
    {
        var r = await CallE<Refund, RefundCapturedPaymentError>(
            () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = Truncate($"refund:{captureId}:{callerKey}"),
                Prefer = Representation,
                Body = new RefundRequest { Amount = Money(amount), CustomId = callerKey.Length > 127 ? callerKey[..127] : callerKey }
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? x : null);
        return new RefundResult(r.Id ?? "", r.Status?.ToString() ?? "", Parse(r.Amount) ?? amount, r.CustomId);
    }

    // ---------- vault ----------
    public async Task<SavedCard> SaveCardAsync(string customerKey, string requestKey, CardInput card, CancellationToken ct)
    {
        var token = await Call<PaymentTokenResponse, CreatePaymentTokenError>(
            () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = Truncate("vault:" + requestKey),
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerKey },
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
            }, cancellationToken: ct), e => VaultError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));
        if (token.Id is null)
            throw new PaymentException(422, "vault_failed", "PayPal did not return a saved-card token.");
        var c = token.PaymentSource?.Card;
        return new SavedCard(token.Id, c?.Brand?.ToString(), c?.LastDigits, c?.Expiry);
    }

    public async Task<SavedCardList> ListCardsAsync(string customerKey, CancellationToken ct)
    {
        var cards = new List<SavedCard>();
        int? total = null;
        int totalPages = 1;
        const int maxPages = 10; // PayPal caps page at 10 and page size at 5
        for (var page = 1; page <= Math.Min(totalPages, maxPages); page++)
        {
            var p = page;
            CustomerVaultPaymentTokensResponse r;
            try
            {
            r = await Call<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>(
                () => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerKey,
                    Page = p,
                    PageSize = 5,
                    TotalRequired = true
                }, cancellationToken: ct), e => VaultError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));
            }
            catch (PaymentException ex) when (ex.Status == 404)
            {
                return new SavedCardList([], false, 0); // a customer who never vaulted anything has no vault record
            }
            total = r.TotalItems ?? total;
            totalPages = r.TotalPages ?? 1;
            foreach (var t in r.PaymentTokens ?? [])
            {
                var c = t.PaymentSource?.Card;
                if (t.Id is not null) cards.Add(new SavedCard(t.Id, c?.Brand?.ToString(), c?.LastDigits, c?.Expiry));
            }
        }
        var truncated = totalPages > maxPages || (total.HasValue && cards.Count < total.Value);
        return new SavedCardList(cards, truncated, total);
    }

    public Task DeleteCardAsync(string tokenId, CancellationToken ct) =>
        Call<bool, DeletePaymentTokenError>(async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => VaultError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null));

    // ---------- reconciliation ----------
    public async Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var all = new List<PayPalTransaction>();
        var complete = true;
        string? problem = null;
        string? refreshed = null;
        int? total = 0;
        // PayPal limits a search to 31 days: walk the range in windows.
        for (var start = from; start < to; start = start.AddDays(31))
        {
            var end = start.AddDays(31) < to ? start.AddDays(31) : to;
            var s = start.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var e = end.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            int page = 1, totalPages = 1;
            while (page <= totalPages && page <= 1000)
            {
                try
                {
                    var pg = page;
                    var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = s,
                        EndDate = e,
                        Page = pg,
                        PageSize = 500,
                        BalanceAffectingRecordsOnly = "N"
                    }, cancellationToken: ct);
                    totalPages = r.TotalPages ?? 1;
                    _logger.LogInformation("PayPal transaction search {Start}..{End} page {Page}/{TotalPages}: {Count} rows, window total {Total}", s, e, pg, totalPages, r.TransactionDetails?.Count ?? 0, r.TotalItems);
                    if (pg == 1) total += r.TotalItems ?? 0; // a window's total is reported on every page: count it once
                    refreshed = r.LastRefreshedDatetime ?? refreshed;
                    foreach (var d in r.TransactionDetails ?? [])
                    {
                        var t = d.TransactionInfo;
                        if (t?.TransactionId is null) continue;
                        all.Add(new PayPalTransaction(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus,
                            t.TransactionInitiationDate, Parse(t.TransactionAmount), t.TransactionAmount?.CurrencyCode, Parse(t.FeeAmount), t.InvoiceId, t.CustomField));
                    }
                    page++;
                }
                catch (Exception ex) when (ex is ApiException or SdkException)
                {
                    complete = false;
                    problem = $"PayPal transaction search failed for {s}..{e} at page {page}: {Describe(ex)}";
                    _logger.LogInformation("PayPal transaction search failed: {Problem}", problem);
                    break;
                }
            }
            if (page <= totalPages && complete) { complete = false; problem = "page ceiling reached"; }
        }
        if (complete && total.HasValue && all.Count != total.Value)
        {
            complete = false;
            problem = $"PayPal reported {total} items but {all.Count} were collected";
        }
        return new TransactionSearchResult(all, complete, total, refreshed, problem);
    }

    // ---------- plumbing ----------
    private static bool Is(object? e, string wire) => e is not null && string.Equals(e.ToString(), wire, StringComparison.Ordinal);
    private static string Truncate(string s) => s.Length <= 108 ? s : s[..108];

    private static PayPalServerSdk.Models.Address ToAddress(BillingAddressInput a) => new()
    {
        CountryCode = a.CountryCode,
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode
    };

    private static (string? Name, string? Message, string? DebugId, string? Issue)? VaultError(ErrorPaymentMethodTokens? e) =>
        e is null ? null : (e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue is { } i ? i + "@" + e.Details!.First().Field : null);

    private static (string? Name, string? Message, string? DebugId, string? Issue)? Detail(PayPalServerSdk.Models.Error? e) =>
        e is null ? null : (e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    private Task<T> CallE<T, TErr>(Func<Task<T>> call, Func<TErr, PayPalServerSdk.Models.Error?> read) where TErr : ApiError =>
        Call<T, TErr>(call, e => Detail(read(e)));

    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, (string? Name, string? Message, string? DebugId, string? Issue)?> read) where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var d = read(ex.Error);
            var status = (int)ex.StatusCode;
            // 401/403 are OUR credentials; 5xx is provider trouble: neither is the caller's fault.
            var outStatus = status is 401 or 403 ? 502 : status >= 500 ? 502 : status;
            _logger.LogWarning("PayPal call failed: HTTP {Status} {Name} issue={Issue} debug_id={DebugId}", status, d?.Name, d?.Issue, d?.DebugId);
            throw new PaymentException(outStatus, d?.Name?.ToLowerInvariant() ?? "paypal_error",
                $"PayPal refused the request: {d?.Message ?? ("HTTP " + status)}", d?.DebugId, d?.Issue, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("PayPal returned an unreadable response: HTTP {Status}", (int)ex.StatusCode);
            var ok = (int)ex.StatusCode < 300;
            throw new PaymentException(ok ? 502 : Math.Min(Math.Max((int)ex.StatusCode, 400), 502), "paypal_unreadable_response",
                ok ? "PayPal's response could not be processed; the outcome is unknown." : "PayPal rejected the request.", null, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time; the outcome is unknown.", null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PaymentException(502, "paypal_unreachable", "PayPal could not be reached; the outcome is unknown.", null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials are missing or were rejected");
            throw new PaymentException(502, "paypal_auth", "The payment provider is unavailable.", null, null, ex);
        }
        catch (ApiException ex)
        {
            throw new PaymentException(502, "paypal_error", "The payment provider returned an unexpected response.", null, null, ex);
        }
    }

    private static string Describe(Exception ex) => ex is ApiException a ? $"HTTP {(int)a.StatusCode}" : ex.GetType().Name;
}
