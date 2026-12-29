using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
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

public sealed record AuthorizationResult(string PayPalOrderId, string? OrderStatus, string? AuthorizationId, string? AuthorizationStatus,
    decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Brand, string? LastDigits, bool ChallengeRequired);

public sealed record AuthorizationState(string Id, string? Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record CaptureResult(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);

public sealed record RefundResult(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net, string? CustomId);

public sealed record TokenResult(string VaultId, string? Brand, string? LastDigits, string? Expiry, string? Name, bool ChallengeRequired);

public sealed record PayPalTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt);

public sealed record TransactionPage(int Page, int TotalPages, IReadOnlyList<PayPalTransaction> Items);

/// <summary>Card details exactly as the shopper typed them; they live only in memory for the length of one call.</summary>
public sealed class CardInput
{
    public string? Name { get; init; }
    public string Number { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;      // normalised YYYY-MM
    public string SecurityCode { get; init; } = string.Empty;
    public string CountryCode { get; init; } = string.Empty;
    public string? PostalCode { get; init; }
    public string? AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    public string? AdminArea1 { get; init; }
    public string? AdminArea2 { get; init; }

    public override string ToString() => "CardInput(redacted)";
}

/// <summary>
/// The only class that talks to PayPal. Every write is sent once (no SDK retries); every failure leaves
/// as a <see cref="PaymentException"/> with a caller-safe message.
/// </summary>
public sealed class PayPalGateway
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };
    private static readonly RequestOptions Read = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> log)
    {
        _client = client;
        _log = log;
    }

    // ------------------------------------------------------------------ orders / authorization

    /// <summary>
    /// Creates the PayPal order with a card (inline details or a vault id) and AUTHORIZE intent, then authorizes
    /// it when the create response did not already hold an authorization. No shopper approval step is built:
    /// a payer-action challenge is reported through <see cref="AuthorizationResult.ChallengeRequired"/>.
    /// </summary>
    public async Task<AuthorizationResult> AuthorizeCardAsync(int eshopOrderId, string requestKey, int attempt, string amount, string currency,
        CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = new Address
                {
                    CountryCode = card.CountryCode,
                    PostalCode = card.PostalCode,
                    AddressLine1 = card.AddressLine1,
                    AddressLine2 = card.AddressLine2,
                    AdminArea1 = card.AdminArea1,
                    AdminArea2 = card.AdminArea2,
                },
            };

        var created = await Run<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", () => _client.Orders.CreateOrder(
            new CreateOrderRequest
            {
                PayPalRequestId = $"eshop-order-{requestKey}-{attempt}",
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = eshopOrderId.ToString(CultureInfo.InvariantCulture),
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amount },
                        },
                    ],
                    PaymentSource = new PaymentSource { Card = cardRequest },
                },
            }, WriteOnce, ct), e => e.TryGetError(out var x) ? Detail(x) : null);

        if (IsChallenge(created.Status, created.Links))
            return new AuthorizationResult(created.Id ?? "", created.Status?.Value, null, null, null, null, null, null, null, true);

        var auth = created.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var brand = created.PaymentSource?.Card?.Brand?.Value;
        var last = created.PaymentSource?.Card?.LastDigits;
        var orderStatus = created.Status?.Value;
        if (auth is null)
        {
            var authorized = await Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(
                new AuthorizeOrderRequest
                {
                    Id = created.Id!,
                    PayPalRequestId = $"eshop-authorize-{requestKey}-{attempt}",
                    Prefer = "return=representation",
                }, WriteOnce, ct), e => e.TryGetError(out var x) ? Detail(x) : null);

            orderStatus = authorized.Status?.Value;
            if (authorized.Status?.Value == OrderStatus.PayerActionRequired.Value)
                return new AuthorizationResult(created.Id!, orderStatus, null, null, null, null, null, brand, last, true);
            auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            brand ??= authorized.PaymentSource?.Card?.Brand?.Value;
            last ??= authorized.PaymentSource?.Card?.LastDigits;
        }

        return new AuthorizationResult(created.Id!, orderStatus, auth?.Id, auth?.Status?.Value, ParseMoney(auth?.Amount),
            ParseTime(auth?.CreateTime), ParseTime(auth?.ExpirationTime), brand, last, false);
    }

    /// <summary>Reads PayPal's own view of an order; used to settle an unknown outcome.</summary>
    private async Task<PayPalServerSdk.Models.Order> GetPayPalOrderAsync(string payPalOrderId, CancellationToken ct)
        => await Run<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", () => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, Read, ct), e => e.TryGetError(out var x) ? Detail(x) : null);


    public async Task<AuthorizationState> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, Read, ct), e => Raw(e));
        return new AuthorizationState(authorizationId, a.Status?.Value, ParseMoney(a.Amount), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
    }

    // ------------------------------------------------------------------ reauthorize / capture / void

    public async Task<AuthorizationState> ReauthorizeAsync(string authorizationId, string requestId, string amount, string currency, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(
            new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = amount } },
            }, WriteOnce, ct), e => e.TryGetError(out var x) ? Detail(x) : null);
        return new AuthorizationState(a.Id ?? authorizationId, a.Status?.Value, ParseMoney(a.Amount), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
    }

    public async Task<CaptureResult> CaptureAsync(string authorizationId, string requestId, string amount, string currency, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = new Money { CurrencyCode = currency, Value = amount }, FinalCapture = true },
            }, WriteOnce, ct), e => e.TryGetError(out var x) ? Detail(x) : null);
        return new CaptureResult(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount));
    }

    /// <summary>Finds a capture PayPal holds for the order with the expected amount (settles an unknown capture).</summary>
    public async Task<CaptureResult?> FindCaptureAsync(string payPalOrderId, decimal expectedAmount, CancellationToken ct)
    {
        var o = await GetPayPalOrderAsync(payPalOrderId, ct);
        var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? [])
            .FirstOrDefault(x => ParseMoney(x.Amount) == expectedAmount
                && (x.Status?.Value == CaptureStatus.Completed.Value || x.Status?.Value == CaptureStatus.Pending.Value
                    || x.Status?.Value == CaptureStatus.PartiallyRefunded.Value || x.Status?.Value == CaptureStatus.Refunded.Value));
        return c is null ? null : new CaptureResult(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount));
    }

    /// <summary>Re-reads a capture's fee breakdown when the capture response omitted it.</summary>
    public async Task<CaptureResult?> GetCaptureFromOrderAsync(string payPalOrderId, string captureId, CancellationToken ct)
    {
        var o = await GetPayPalOrderAsync(payPalOrderId, ct);
        var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault(x => x.Id == captureId);
        return c is null ? null : new CaptureResult(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount));
    }

    /// <summary>Releases the hold. A 2xx whose body cannot be read is confirmed with a read, never taken as failure.</summary>
    public async Task VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        try
        {
            await Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", () => _client.Payments.VoidPayment(
                new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, WriteOnce, ct),
                e => e.TryGetError(out var x) ? Detail(x) : null);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            var state = await GetAuthorizationAsync(authorizationId, ct);
            if (state.Status != AuthorizationStatus.Voided.Value) throw;
        }
    }

    // ------------------------------------------------------------------ refunds

    public async Task<RefundResult> RefundAsync(string captureId, string requestId, string amount, string currency, string customId, CancellationToken ct)
    {
        var r = await Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = new Money { CurrencyCode = currency, Value = amount }, CustomId = customId },
            }, WriteOnce, ct), e => e.TryGetError(out var x) ? Detail(x) : null);
        return new RefundResult(r.Id ?? "", r.Status?.Value, ParseMoney(r.Amount),
            ParseMoney(r.SellerPayableBreakdown?.PaypalFee), ParseMoney(r.SellerPayableBreakdown?.NetAmount), r.CustomId);
    }

    public async Task<RefundResult?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct)
    {
        var o = await GetPayPalOrderAsync(payPalOrderId, ct);
        var r = o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == customId);
        return r is null ? null : new RefundResult(r.Id ?? "", r.Status?.Value, ParseMoney(r.Amount),
            ParseMoney(r.SellerPayableBreakdown?.PaypalFee), ParseMoney(r.SellerPayableBreakdown?.NetAmount), r.CustomId);
    }

    // ------------------------------------------------------------------ vault

    public async Task<TokenResult> SaveCardAsync(CardInput card, string customerId, string requestId, CancellationToken ct)
    {
        var t = await Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = new Address
                            {
                                CountryCode = card.CountryCode,
                                PostalCode = card.PostalCode,
                                AddressLine1 = card.AddressLine1,
                                AddressLine2 = card.AddressLine2,
                                AdminArea1 = card.AdminArea1,
                                AdminArea2 = card.AdminArea2,
                            },
                        },
                    },
                },
            }, WriteOnce, ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Detail(x) : null);

        var c = t.PaymentSource?.Card;
        return new TokenResult(t.Id ?? "", c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name, false);
    }

    /// <summary>Lists (at most 50) tokens of a customer; used only to settle an unknown save.</summary>
    public async Task<(IReadOnlyList<TokenResult> Tokens, bool Complete)> ListTokensAsync(string customerId, CancellationToken ct)
    {
        var all = new List<TokenResult>();
        var total = 0;
        for (var page = 1; page <= 10; page++)
        {
            var r = await Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens",
                () => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true }, Read, ct),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Detail(x) : null);
            total = r.TotalItems ?? 0;
            foreach (var t in r.PaymentTokens ?? [])
                all.Add(new TokenResult(t.Id ?? "", t.PaymentSource?.Card?.Brand?.Value, t.PaymentSource?.Card?.LastDigits, t.PaymentSource?.Card?.Expiry, t.PaymentSource?.Card?.Name, false));
            if (page >= (r.TotalPages ?? 1)) break;
        }
        return (all, total <= all.Count);
    }

    /// <summary>Deletes a vaulted card; "already gone" counts as deleted.</summary>
    public async Task DeleteTokenAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, WriteOnce, ct);
                return true;
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Detail(x) : null);
        }
        catch (PaymentException ex) when (ex.StatusCode == 404 || ex.OutcomeUnknown)
        {
            if (ex.OutcomeUnknown && !await IsTokenGoneAsync(vaultId, ct)) throw;
        }
    }

    private async Task<bool> IsTokenGoneAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, Read, ct);
            return false;
        }
        catch (ApiException<GetPaymentTokenError> ex) when ((int)ex.StatusCode == 404) { return true; }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------------------------ reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var r = await Run<SearchResponse, RawError>("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(
            new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page,
            }, Read, ct), _ => null);
        var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new PayPalTransaction(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
            ParseTxnMoney(i.TransactionAmount), i.TransactionAmount?.CurrencyCode, ParseTxnMoney(i.FeeAmount), ParseTime(i.TransactionInitiationDate))).ToList();
        return new TransactionPage(r.Page ?? page, r.TotalPages ?? 1, items);
    }

    // ------------------------------------------------------------------ helpers

    public static string FormatMoney(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(Money? m)
        => m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static decimal? ParseTxnMoney(MoneyTransactionSearch? m)
        => m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static bool IsChallenge(OrderStatus? status, IReadOnlyList<LinkDescription>? links)
        => status?.Value == OrderStatus.PayerActionRequired.Value
           || (links?.Any(l => l.Rel is "payer-action" or "approve") ?? false);

    private static (string Name, string Message, string DebugId, string? Issue)? Detail(PayPalServerSdk.Models.Error? e)
        => e is null ? null : (e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault() is { } d0 ? d0.Issue + (string.IsNullOrEmpty(d0.Field) ? "" : " @" + d0.Field) : null);

    private static (string Name, string Message, string DebugId, string? Issue)? Detail(ErrorPaymentMethodTokens? e)
        => e is null ? null : (e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault() is { } d0 ? d0.Issue + (string.IsNullOrEmpty(d0.Field) ? "" : " @" + d0.Field) : null);

    private static (string Name, string Message, string DebugId, string? Issue)? Raw(GetAuthorizedPaymentError e)
        => e.TryGetError(out var x) ? Detail(x) : null;

    /// <summary>
    /// The one exception ladder: SDK failures become a <see cref="PaymentException"/>. Provider 4xx the caller can
    /// act on keep a 4xx; auth/quota/5xx and unreadable bodies become 5xx; transport failures are "outcome unknown".
    /// Request bodies (card data) are never logged or echoed.
    /// </summary>
    private async Task<T> Run<T, TE>(string op, Func<Task<T>> call, Func<TE, (string Name, string Message, string DebugId, string? Issue)?> detail)
        where TE : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TE> ex)
        {
            var d = detail(ex.Error);
            throw Translate(op, (int)ex.StatusCode, d, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status}).", op, status);
            throw status is >= 200 and < 300
                ? new PaymentException(502, $"PayPal answered {op} but the result could not be read; the outcome is unknown.", null, true, ex)
                : Translate(op, status, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Operation} timed out.", op);
            throw new PaymentException(502, $"PayPal did not answer {op} in time; the outcome is unknown.", null, true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Operation} connection failure.", op);
            throw new PaymentException(502, $"PayPal could not be reached for {op}; the outcome is unknown.", null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal credentials were refused or are missing for {Operation}.", op);
            throw new PaymentException(502, "The payment provider is unavailable (merchant credentials).", null, false, ex);
        }
    }

    private PaymentException Translate(string op, int status, (string Name, string Message, string DebugId, string? Issue)? d, Exception inner)
    {
        var detail = d is null ? "" : $" ({d.Value.Name}{(d.Value.Issue is null ? "" : "/" + d.Value.Issue)}: {d.Value.Message})";
        var debug = d?.DebugId;
        _log.LogWarning("PayPal {Operation} failed: HTTP {Status} name={Name} issue={Issue} debug_id={DebugId}", op, status, d?.Name, d?.Issue, debug);

        return status switch
        {
            401 or 403 => new PaymentException(502, "The payment provider is unavailable (merchant credentials).", debug, false, inner),
            429 => new PaymentException(503, "The payment provider is busy; try again shortly.", debug, false, inner),
            400 or 422 => new PaymentException(422, $"PayPal rejected the request for {op}{detail}.", debug, false, inner),
            409 => new PaymentException(409, $"PayPal refused {op} in the current state{detail}.", debug, false, inner),
            404 => new PaymentException(404, $"PayPal does not know the referenced item for {op}{detail}.", debug, false, inner),
            _ => new PaymentException(502, $"The payment provider failed for {op} (HTTP {status}){detail}.", debug, status >= 500, inner),
        };
    }
}
