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

public sealed record PayPalFailure(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

/// <summary>
/// The only place that talks to PayPal, and only through paypal-server-sdk. Translates every SDK failure
/// into <see cref="PaymentException"/> (caller-safe message, never SDK type names, never card data).
/// </summary>
public sealed class PayPalGateway
{
    // Whole-call budget (all attempts + backoff + token fetch). options.Timeout bounds one attempt only.
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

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

    public string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);

    public static bool TryParseMoney(Money? money, out decimal value)
    {
        value = 0;
        return money is not null &&
               decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    // ---------- Orders ----------

    public Task<PayPalServerSdk.Models.Order> CreateOrder(string requestId, string invoiceId, decimal amount, CardRequest card, CancellationToken ct = default) =>
        Call("CreateOrder", (CreateOrderError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Orders.CreateOrder(new CreateOrderRequest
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
                            InvoiceId = invoiceId,
                            CustomId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(amount) }
                        }
                    ],
                    PaymentSource = new PayPalServerSdk.Models.PaymentSource { Card = card }
                }
            }, cancellationToken: t));

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string requestId, string payPalOrderId, CancellationToken ct = default) =>
        Call("AuthorizeOrder", (AuthorizeOrderError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, cancellationToken: t));

    public Task<PayPalServerSdk.Models.Order> GetOrder(string payPalOrderId, CancellationToken ct = default) =>
        Call("GetOrder", (GetOrderError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t));

    // ---------- Payments ----------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct = default) =>
        Call("GetAuthorizedPayment", (GetAuthorizedPaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t));

    public Task<PaymentAuthorization> Reauthorize(string requestId, string authorizationId, decimal amount, CancellationToken ct = default) =>
        Call("ReauthorizePayment", (ReauthorizePaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = Currency, Value = Format(amount) } }
            }, cancellationToken: t));

    public Task<CapturedPayment> Capture(string requestId, string authorizationId, decimal amount, CancellationToken ct = default) =>
        Call("CaptureAuthorizedPayment", (CaptureAuthorizedPaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = Format(amount) },
                    FinalCapture = true
                }
            }, cancellationToken: t));

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct = default) =>
        Call("GetCapturedPayment", (GetCapturedPaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t));

    public Task<PaymentAuthorization> Void(string requestId, string authorizationId, CancellationToken ct = default) =>
        Call("VoidPayment", (VoidPaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
        {
            var res = await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, cancellationToken: t);
            return res ?? await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t);
        });

    public Task<Refund> Refund(string requestId, string captureId, decimal? amount, string customId, CancellationToken ct = default) =>
        Call("RefundCapturedPayment", (RefundCapturedPaymentError e) => Read(e.TryGetError(out var x) ? x : null), async t =>
            await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = amount is null ? null : new Money { CurrencyCode = Currency, Value = Format(amount.Value) },
                    CustomId = customId
                }
            }, cancellationToken: t));

    // ---------- Vault ----------

    public Task<SetupTokenResponse> CreateSetupToken(string requestId, string ownerId, SetupTokenRequestCard card, CancellationToken ct = default) =>
        Call("CreateSetupToken", (CreateSetupTokenError e) => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), async t =>
            await _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = ownerId },
                    PaymentSource = new SetupTokenRequestPaymentSource { Card = card }
                }
            }, cancellationToken: t));

    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, string ownerId, string setupTokenId, CancellationToken ct = default) =>
        Call("CreatePaymentToken", (CreatePaymentTokenError e) => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), async t =>
            await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = ownerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setupTokenId, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: t));

    public Task<PaymentTokenResponse> GetPaymentToken(string tokenId, CancellationToken ct = default) =>
        Call("GetPaymentToken", (GetPaymentTokenError e) => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), async t =>
            await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t));

    /// <summary>All of a customer's vaulted tokens (PayPal caps this at 5 per page, 10 pages). Truncated = more existed than were read.</summary>
    public async Task<(IReadOnlyList<PaymentTokenResponse> Tokens, bool Truncated)> ListCustomerPaymentTokens(string customerId, CancellationToken ct = default)
    {
        var all = new List<PaymentTokenResponse>();
        const int maxPages = 10;
        for (var page = 1; page <= maxPages; page++)
        {
            var p = page;
            var res = await Call("ListCustomerPaymentTokens", (ListCustomerPaymentTokensError e) => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), async t =>
                await _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest { CustomerId = customerId, PageSize = 5, Page = p, TotalRequired = true }, cancellationToken: t));
            all.AddRange(res.PaymentTokens ?? Array.Empty<PaymentTokenResponse>());
            if (p >= (res.TotalPages ?? 1)) return (all, false);
        }
        return (all, true);
    }

    /// <summary>Deletes the vault token. An already-gone token (404) is success.</summary>
    public async Task DeletePaymentToken(string tokenId, CancellationToken ct = default)
    {
        try
        {
            await Call<object?, DeletePaymentTokenError>("DeletePaymentToken",
                e => Read(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null),
                async t => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t); return null; });
        }
        catch (PaymentException ex) when (ex.Code == "provider_not_found")
        {
        }
    }

    // ---------- Transaction search ----------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, CancellationToken ct = default) =>
        Call<SearchResponse, RawError>("SearchTransactions", e => null, async t =>
            await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = 500,
                BalanceAffectingRecordsOnly = "N",
                Fields = "transaction_info"
            }, cancellationToken: t));

    // ---------- plumbing ----------

    private static PayPalFailure? Read(Error? e) =>
        e is null ? null : new PayPalFailure(e.Name, e.Message, e.DebugId,
            e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).ToList() ?? new List<string>());

    private static PayPalFailure? Read(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new PayPalFailure(e.Name, e.Message, e.DebugId,
            e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).ToList() ?? new List<string>());

    private async Task<T> Call<T, TError>(string op, Func<TError, PayPalFailure?> read, Func<CancellationToken, Task<T>> action)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            var result = await action(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TError> ex)
        {
            throw Translate(op, ex.StatusCode, read(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown (it may have succeeded). Otherwise the provider refused and only the detail was lost.
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, (int)ex.StatusCode);
            throw ok
                ? new PaymentException(HttpStatusCode.BadGateway, "unknown_outcome", "PayPal answered but the response could not be read; the outcome is unknown. Repeat the request to settle it.", null, ex)
                : Translate(op, ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(op, ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out", op);
            throw new PaymentException(HttpStatusCode.GatewayTimeout, "unknown_outcome", "PayPal did not answer in time; the outcome is unknown. Repeat the request to settle it.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failure", op);
            throw new PaymentException(HttpStatusCode.BadGateway, "unknown_outcome", "PayPal could not be reached or the connection dropped; the outcome is unknown. Repeat the request to settle it.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PaymentException(HttpStatusCode.BadGateway, "provider_auth", "The payment provider is unavailable.", null, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new PaymentException(HttpStatusCode.GatewayTimeout, "unknown_outcome", "PayPal call exceeded its time budget; the outcome is unknown. Repeat the request to settle it.", null, ex);
        }
    }

    private PaymentException Translate(string op, HttpStatusCode status, PayPalFailure? f, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} issues=[{Issues}] debug_id={DebugId}",
            op, code, f?.Name, f is null ? "" : string.Join(",", f.Issues), f?.DebugId);
        var detail = f is null ? "" : $" ({f.Name}{(f.Issues.Count > 0 ? ": " + string.Join(", ", f.Issues) : "")})";
        // 401/403/429: our credentials or quota, not the caller's fault.
        if (code is 401 or 403) return new PaymentException(HttpStatusCode.BadGateway, "provider_auth", "The payment provider is unavailable.", f?.DebugId, ex);
        if (code == 429) return new PaymentException(HttpStatusCode.ServiceUnavailable, "provider_busy", "The payment provider is busy, try again shortly.", f?.DebugId, ex);
        if (code == 404) return new PaymentException(HttpStatusCode.BadGateway, "provider_not_found", $"PayPal does not know the referenced object{detail}.", f?.DebugId, ex);
        if (code is >= 400 and < 500)
            return new PaymentException(code == 409 ? HttpStatusCode.Conflict : HttpStatusCode.UnprocessableEntity, "provider_rejected",
                $"PayPal rejected the request{detail}.", f?.DebugId, ex);
        return new PaymentException(HttpStatusCode.BadGateway, "provider_error", "PayPal reported an error; the outcome may be unknown. Repeat the request to settle it.", f?.DebugId, ex);
    }
}
