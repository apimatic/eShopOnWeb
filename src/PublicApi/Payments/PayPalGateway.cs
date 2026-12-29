using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core;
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

public record CardInput(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);

public record BillingAddressInput(string? AddressLine1, string? City, string? State, string? PostalCode, string CountryCode);

public record AuthorizationResult(string PayPalOrderId, string? PayPalOrderStatus, string AuthorizationId, string? AuthorizationStatus,
    decimal Amount, string? Currency, DateTimeOffset? ExpiresAt, string? CardBrand, string? CardLast4);

public record AuthorizationState(string Id, string? Status, DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt);

public record CaptureResult(string CaptureId, string? Status, decimal? Amount, decimal? Fee, decimal? Net);

public record RefundResult(string RefundId, string? Status, decimal? Amount);

public record VaultedCard(string TokenId, string? Brand, string? Last4, string? Expiry, string? Name);

public record PayPalTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, DateTimeOffset? Date,
    decimal? Amount, string? Currency, string? InvoiceId);

public record TransactionSearchResult(IReadOnlyList<PayPalTransaction> Transactions, bool Truncated, IReadOnlyList<SearchWindow> Windows);

public record SearchWindow(DateTimeOffset From, DateTimeOffset To, int PagesFetched, int TotalPages);

internal record ErrInfo(string? Name, string? Message, string? DebugId, string? Issues);

/// <summary>
/// The only place that talks to PayPal (through the paypal-server-sdk plugin's SDK).
/// Writes go out once (retries off) and carry a deterministic PayPal-Request-Id; reads keep client retries.
/// </summary>
public class PayPalGateway
{
    // Every write passes this: the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private const int MaxPagesPerWindow = 20;
    private const int SearchPageSize = 500;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency.Trim().ToUpperInvariant();

    public static string Fmt(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal? Parse(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseDate(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ---------------------------------------------------------------- authorize

    public async Task<AuthorizationResult> AuthorizeAsync(int orderId, string key, int attempt, decimal amount, string? vaultTokenId, CardInput? card,
        CancellationToken ct)
    {
        var value = Fmt(amount);
        var cardRequest = vaultTokenId is not null
            ? new CardRequest { VaultId = vaultTokenId }
            : new CardRequest
            {
                Number = card!.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = card.Name,
                BillingAddress = card.BillingAddress is null ? null : new PayPalServerSdk.Models.Address
                {
                    AddressLine1 = card.BillingAddress.AddressLine1,
                    AdminArea2 = card.BillingAddress.City,
                    AdminArea1 = card.BillingAddress.State,
                    PostalCode = card.BillingAddress.PostalCode,
                    CountryCode = card.BillingAddress.CountryCode
                }
            };

        var requestId = $"eshop-{key}-pay-{attempt}";
        var created = await Call<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", true, (ro, t) =>
            _client.Orders.CreateOrder(new CreateOrderRequest
            {
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = value },
                            InvoiceId = $"ESHOP-{orderId}-{key[..8]}-{attempt}",
                            CustomId = orderId.ToString(CultureInfo.InvariantCulture)
                        }
                    ],
                    PaymentSource = new PaymentSource { Card = cardRequest }
                },
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

        var paypalOrderId = created.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return an order id.");
        RejectApprovalDemand(created.Status, created.Links);

        // A card-sourced order created with intent AUTHORIZE may already carry its authorization.
        var auth = FindAuthorization(created.PurchaseUnits);
        string? orderStatus = created.Status?.Value;
        var cardResp = created.PaymentSource?.Card;
        if (auth is null)
        {
            var authorized = await Call<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", true, (ro, t) =>
                _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = paypalOrderId,
                    PayPalRequestId = $"{requestId}-auth",
                    Prefer = "return=representation"
                }, ro, t),
                e => e.TryGetError(out var x) ? Info(x) : null, ct);
            RejectApprovalDemand(authorized.Status, authorized.Links);
            auth = FindAuthorization(authorized.PurchaseUnits);
            orderStatus = authorized.Status?.Value;
            if (auth is null)
                throw new PaymentException(502, "paypal_bad_response", "PayPal authorized the order but returned no authorization.");
        }

        var authAmount = Parse(auth.Amount?.Value);
        if (authAmount != amount || !string.Equals(auth.Amount?.CurrencyCode, Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("PayPal authorization {AuthorizationId} for order {OrderId} does not match the order total.", auth.Id, orderId);
            throw new PaymentException(502, "amount_mismatch",
                $"PayPal authorization {auth.Id} does not match the order total; void it from the PayPal dashboard and investigate.");
        }

        return new AuthorizationResult(paypalOrderId, orderStatus, auth.Id!, auth.Status?.Value, amount, auth.Amount?.CurrencyCode,
            ParseDate(auth.ExpirationTime), cardResp?.Brand?.Value, cardResp?.LastDigits);
    }

    private static PayPalServerSdk.Models.AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.Select(u => u.Payments?.Authorizations?.FirstOrDefault()).FirstOrDefault(a => a?.Id is not null);

    /// <summary>The app never builds a payer-approval round trip: a challenge that needs a browser is refused.</summary>
    private static void RejectApprovalDemand(PayPalServerSdk.Models.Enums.OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        var approve = links?.Any(l => string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
        if (approve || (status is not null && status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired))
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser (e.g. a 3-D Secure challenge). That flow is not supported.");
    }

    // ---------------------------------------------------------------- authorization lifecycle

    public async Task<AuthorizationState> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Call<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", false, (ro, t) =>
            _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return ToState(a);
    }

    private static AuthorizationState ToState(PaymentAuthorization a) =>
        new(a.Id ?? string.Empty, a.Status?.Value, ParseDate(a.ExpirationTime), ParseDate(a.CreateTime), ParseDate(a.UpdateTime));

    public async Task<AuthorizationState> ReauthorizeAsync(string authorizationId, decimal amount, int renewal, CancellationToken ct)
    {
        var a = await Call<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", true, (ro, t) =>
            _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = $"eshop-reauth-{authorizationId}-{renewal}",
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = Currency, Value = Fmt(amount) } }
            }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        return ToState(a);
    }

    public async Task VoidAsync(int orderId, string key, string authorizationId, CancellationToken ct)
    {
        try
        {
            await Call<PaymentAuthorization, VoidPaymentError>("VoidPayment", true, (ro, t) =>
                _client.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = $"eshop-{key}-void-{authorizationId}"
                }, ro, t),
                e => e.TryGetError(out var x) ? Info(x) : null, ct);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // A 204 has no body to deserialize, or the connection dropped: ask PayPal whether the hold is gone.
            var state = await GetAuthorizationAsync(authorizationId, ct);
            if (!string.Equals(state.Status, AuthorizationStatus.Voided.Value, StringComparison.Ordinal)) throw;
        }
    }

    // ---------------------------------------------------------------- capture / refund

    public async Task<CaptureResult> CaptureAsync(int orderId, string key, string authorizationId, decimal amount, CancellationToken ct)
    {
        var c = await Call<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", true, (ro, t) =>
            _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = $"eshop-{key}-capture-{authorizationId}",
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = Fmt(amount) },
                    FinalCapture = true,
                    InvoiceId = $"ESHOP-CAPTURE-{orderId}-{key[..8]}"
                }
            }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);

        var id = c.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a capture id.");
        if (c.SellerReceivableBreakdown is null)
        {
            // return=minimal style answers can omit the breakdown; read the capture back.
            c = await Call<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", false, (ro, t) =>
                _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = id }, ro, t),
                e => e.TryGetError(out var x) ? Info(x) : null, ct);
        }
        var b = c.SellerReceivableBreakdown;
        return new CaptureResult(id, c.Status?.Value, Parse(c.Amount?.Value) ?? amount, Parse(b?.PaypalFee?.Value), Parse(b?.NetAmount?.Value));
    }

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Call<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", false, (ro, t) =>
            _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        var b = c.SellerReceivableBreakdown;
        return new CaptureResult(captureId, c.Status?.Value, Parse(c.Amount?.Value), Parse(b?.PaypalFee?.Value), Parse(b?.NetAmount?.Value));
    }

    public async Task<RefundResult> RefundAsync(int orderId, string key, string captureId, string idempotencyKey, decimal amount, bool full, CancellationToken ct)
    {
        var r = await Call<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment", true, (ro, t) =>
            _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                // the caller's key is the real idempotency key: same key => same PayPal refund
                PayPalRequestId = $"eshop-refund-{key}-{idempotencyKey}",
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = Fmt(amount) },
                    InvoiceId = $"ESHOP-REFUND-{orderId}-{key[..8]}-{idempotencyKey}"
                }
            }, ro, t),
            e => e.TryGetError(out var x) ? Info(x) : null, ct);
        _ = full;
        var id = r.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a refund id.");
        return new RefundResult(id, r.Status?.Value, Parse(r.Amount?.Value) ?? amount);
    }

    // ---------------------------------------------------------------- vault

    public async Task<VaultedCard> VaultCardAsync(string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var t = await Call<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", true, (ro, tk) =>
            _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = card.BillingAddress is null ? null : new PayPalServerSdk.Models.Address
                            {
                                AddressLine1 = card.BillingAddress.AddressLine1,
                                AdminArea2 = card.BillingAddress.City,
                                AdminArea1 = card.BillingAddress.State,
                                PostalCode = card.BillingAddress.PostalCode,
                                CountryCode = card.BillingAddress.CountryCode
                            }
                        }
                    }
                },
                PayPalRequestId = Guid.NewGuid().ToString("N")
            }, ro, tk),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrInfo(x.Name, x.Message, x.DebugId, null) : null, ct);

        var id = t.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a vault token id.");
        var c = t.PaymentSource?.Card;
        return new VaultedCard(id, c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name);
    }

    /// <summary>Returns false when PayPal no longer knows the token (404): the card is already gone.</summary>
    public async Task<bool> DeleteVaultTokenAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Call<bool, DeletePaymentTokenError>("DeletePaymentToken", true, async (ro, t) =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, ro, t);
                return true;
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrInfo(x.Name, x.Message, x.DebugId, null) : null, ct);
            return true;
        }
        catch (PaymentException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- reconciliation

    public async Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var rows = new List<PayPalTransaction>();
        var windows = new List<SearchWindow>();
        var truncated = false;
        // PayPal's search accepts at most 31 days per call: walk the range in windows, and every page of each window.
        var cursor = from;
        while (cursor < to)
        {
            var end = cursor.AddDays(31) < to ? cursor.AddDays(31) : to;
            var page = 1;
            var totalPages = 1;
            var fetched = 0;
            do
            {
                var p = page;
                var s = cursor;
                var resp = await Call<SearchResponse, RawError>("SearchTransactions", false, (ro, t) =>
                    _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = s.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        EndDate = end.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        PageSize = SearchPageSize,
                        Page = p
                    }, ro, t),
                    e => new ErrInfo(null, e.ReadAsString() is { Length: > 0 } m ? Truncate(m, 300) : null, null, null), ct, 120);
                fetched++;
                totalPages = resp.TotalPages ?? 1;
                foreach (var d in resp.TransactionDetails ?? [])
                {
                    var i = d.TransactionInfo;
                    if (i is null) continue;
                    rows.Add(new PayPalTransaction(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                        ParseDate(i.TransactionInitiationDate), Parse(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, i.InvoiceId));
                }
                page++;
            } while (page <= totalPages && fetched < MaxPagesPerWindow);

            if (page <= totalPages) truncated = true; // the walk stopped at the safety ceiling: say so in the result
            windows.Add(new SearchWindow(cursor, end, fetched, totalPages));
            cursor = end;
        }
        return new TransactionSearchResult(rows, truncated, windows);
    }

    // ---------------------------------------------------------------- plumbing

    private static ErrInfo Info(Error e) =>
        new(e.Name, e.Message, e.DebugId, e.Details is { Count: > 0 } d ? string.Join(", ", d.Select(x => x.Issue)) : null);

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>
    /// One call boundary for every PayPal operation: the same catch ladder, the same translation, a total time budget.
    /// Writes run on the budget alone (a hang-up never cuts a write after PayPal may have acted) and are sent once.
    /// </summary>
    private async Task<T> Call<T, TErr>(string op, bool write, Func<RequestOptions?, CancellationToken, Task<T>> call,
        Func<TErr, ErrInfo?> read, CancellationToken ct, int budgetSeconds = 0)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budgetSeconds > 0 ? TimeSpan.FromSeconds(budgetSeconds) : CallBudget);
        try
        {
            return await call(write ? SendOnce : null, cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, (int)ex.StatusCode, read(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
                throw new PaymentException(502, "outcome_unknown",
                    $"PayPal answered {op} but the reply could not be read; the outcome is unknown. Repeating the request is safe.",
                    null, true, ex);
            throw Translate(op, status, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {Operation} timed out; outcome unknown.", op);
            throw new PaymentException(504, "outcome_unknown",
                $"PayPal did not answer {op} in time; the outcome is unknown. Repeating the request is safe.", null, true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} connection failed; outcome unknown.", op);
            throw new PaymentException(502, "outcome_unknown",
                $"The connection to PayPal failed during {op}; the outcome is unknown. Repeating the request is safe.", null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were not accepted ({Operation}).", op);
            throw new PaymentException(502, "paypal_auth", "The payment provider is unavailable (merchant credentials rejected).", null, false, ex);
        }
    }

    private PaymentException Translate(string op, int status, ErrInfo? info, Exception inner)
    {
        var detail = info is null ? null : string.Join(" ", new[] { info.Issues, info.Message }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var code = (info?.Issues ?? info?.Name ?? $"http_{status}").Split(',')[0].Trim().ToLowerInvariant();
        _logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
            "PayPal {Operation} refused: HTTP {Status} {Code} debug_id={DebugId}", op, status, code, info?.DebugId);

        return status switch
        {
            401 or 403 => new PaymentException(502, "paypal_auth", "The payment provider is unavailable (merchant credentials rejected).", info?.DebugId, false, inner),
            429 => new PaymentException(503, "paypal_rate_limited", "The payment provider is busy; try again shortly.", info?.DebugId, false, inner),
            404 => new PaymentException(404, code, $"PayPal could not find the resource for {op}. {detail}".Trim(), info?.DebugId, false, inner),
            409 => new PaymentException(409, code, $"PayPal refused {op}: {detail}".Trim(), info?.DebugId, false, inner),
            >= 400 and < 500 => new PaymentException(422, code, $"PayPal refused {op}: {detail}".Trim(), info?.DebugId, false, inner),
            _ => new PaymentException(502, code, $"PayPal failed to process {op} (HTTP {status}).", info?.DebugId, false, inner)
        };
    }
}
