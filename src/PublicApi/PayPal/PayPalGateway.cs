using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record CardInput(string Number, string Expiry, string? SecurityCode, string? Name, string? BillingCountry, string? BillingPostalCode);
public record AuthResult(string OrderStatus, bool PayerActionRequired, string? AuthorizationId, string? AuthorizationStatus,
    string? Created, string? Expires, string? Brand, string? Last4);
public record AuthInfo(string? Id, string? Status, string? Created, string? Expires);
public record CaptureResult(string Id, string Status, decimal? Gross, decimal? Fee, decimal? Net);
public record RefundResult(string Id, string Status, decimal? Amount);
public record VaultResult(string Id, string Brand, string Last4);
public record TxInfo(string? Id, string? ReferenceId, string? EventCode, string? Status, string? Date, decimal? Amount, string? Currency, string? InvoiceId);
public record SearchPage(IReadOnlyList<TxInfo> Items, int Page, int TotalPages, string? LastRefreshed);
public record PayPalOrderState(string? Status, IReadOnlyList<AuthInfo> Authorizations, IReadOnlyList<CaptureResult> Captures, IReadOnlyList<(string Id, string Status, decimal? Amount, string? CustomId)> Refunds);

/// <summary>
/// The single integration boundary to PayPal. Every PayPal call goes through the paypal-server-sdk client.
/// SDK failures are translated into <see cref="PaymentException"/>; card data is never logged.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _settings = settings.Value;
        _log = log;
    }

    public string Currency => _settings.CurrencyCode;

    private static decimal? Parse(MoneyTransactionSearch? m) =>
        m?.Value is { } s && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    public static string Fmt(decimal v) => decimal.Round(v, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? Parse(Money? m) =>
        m?.Value is { } s && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    public static string Hash(string s, int len = 32) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..len];

    // ---------------------------------------------------------------- orders
    public Task<string> CreateOrderAsync(int orderId, decimal total, string requestId, CancellationToken ct) =>
        Call("CreateOrder", write: true, ct, async t =>
        {
            var o = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = "eshop-" + orderId.ToString(CultureInfo.InvariantCulture),
                            CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Fmt(total) },
                        }
                    ],
                },
            }, cancellationToken: t);
            return o.Id ?? throw new PaymentException(502, "PayPal returned an order without an id.");
        }, IssuesOf<CreateOrderError>(e => e.TryGetError(out var v) ? v : null));

    public Task<AuthResult> AuthorizeAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct) =>
        Call("AuthorizeOrder", write: true, ct, async t =>
        {
            var source = new CardRequest();
            if (vaultId is not null) source = source with { VaultId = vaultId };
            else if (card is not null)
                source = source with
                {
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    Name = card.Name,
                    BillingAddress = card.BillingCountry is null ? null : new Address
                    {
                        CountryCode = card.BillingCountry,
                        PostalCode = card.BillingPostalCode,
                    },
                };
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = source },
                },
            }, cancellationToken: t);
            return MapAuth(r);
        }, IssuesOf<AuthorizeOrderError>(e => e.TryGetError(out var v) ? v : null));

    private static AuthResult MapAuth(OrderAuthorizeResponse r)
    {
        var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var status = r.Status?.Value ?? "";
        var card = r.PaymentSource?.Card;
        var challenge = status == "PAYER_ACTION_REQUIRED"
            || (r.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        return new AuthResult(status, challenge, auth?.Id, auth?.Status?.Value, auth?.CreateTime, auth?.ExpirationTime,
            card?.Brand?.Value, card?.LastDigits);
    }

    public Task<PayPalOrderState> GetOrderAsync(string payPalOrderId, CancellationToken ct) =>
        Call("GetOrder", write: false, ct, async t =>
        {
            var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t);
            var pay = o.PurchaseUnits?.FirstOrDefault()?.Payments;
            return new PayPalOrderState(o.Status?.Value,
                (pay?.Authorizations ?? []).Select(a => new AuthInfo(a.Id, a.Status?.Value, a.CreateTime, a.ExpirationTime)).ToList(),
                (pay?.Captures ?? []).Select(c => new CaptureResult(c.Id ?? "", c.Status?.Value ?? "", Parse(c.Amount),
                    Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount))).ToList(),
                (pay?.Refunds ?? []).Select(r => (r.Id ?? "", r.Status?.Value ?? "", Parse(r.Amount), r.CustomId)).ToList());
        });

    // ------------------------------------------------------------- payments
    public Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Call("GetAuthorizedPayment", write: false, ct, async t =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t);
            return new AuthInfo(a.Id, a.Status?.Value, a.CreateTime, a.ExpirationTime);
        });

    public Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Call("ReauthorizePayment", write: true, ct, async t =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: t);
            return new AuthInfo(a.Id, a.Status?.Value, a.CreateTime, a.ExpirationTime);
        }, IssuesOf<ReauthorizePaymentError>(e => e.TryGetError(out var v) ? v : null), TimeSpan.FromSeconds(60));

    public Task<CaptureResult> CaptureAsync(string authorizationId, decimal total, string requestId, CancellationToken ct) =>
        Call("CaptureAuthorizedPayment", write: true, ct, async t =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = Fmt(total) },
                    FinalCapture = true,
                },
            }, cancellationToken: t);
            return new CaptureResult(c.Id ?? throw new PaymentException(502, "PayPal returned a capture without an id."),
                c.Status?.Value ?? "", Parse(c.Amount),
                Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount));
        }, IssuesOf<CaptureAuthorizedPaymentError>(e => e.TryGetError(out var v) ? v : null));

    public Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Call("GetCapturedPayment", write: false, ct, async t =>
        {
            var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t);
            return new CaptureResult(c.Id ?? captureId, c.Status?.Value ?? "", Parse(c.Amount),
                Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount));
        });

    /// <summary>Voids the hold. The declared return type may not deserialize an empty body, so the caller confirms with GetAuthorization.</summary>
    public async Task VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        try
        {
            await Call<object?>("VoidPayment", write: true, ct, async t =>
            {
                await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: t);
                return null;
            }, IssuesOf<VoidPaymentError>(e => e.TryGetError(out var v) ? v : null));
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is 502)
        {
            _log.LogWarning("Void of authorization {AuthorizationId} gave an indeterminate answer; confirming with PayPal.", authorizationId);
            var a = await GetAuthorizationAsync(authorizationId, ct);
            if (a.Status != "VOIDED") throw;
        }
    }

    public Task<RefundResult> RefundAsync(string captureId, decimal? amount, string key, string requestId, CancellationToken ct) =>
        Call("RefundCapturedPayment", write: true, ct, async t =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = amount is null ? null : new Money { CurrencyCode = Currency, Value = Fmt(amount.Value) },
                    CustomId = key,
                },
            }, cancellationToken: t);
            return new RefundResult(r.Id ?? throw new PaymentException(502, "PayPal returned a refund without an id."),
                r.Status?.Value ?? "", Parse(r.Amount) ?? amount);
        }, IssuesOf<RefundCapturedPaymentError>(e => e.TryGetError(out var v) ? v : null));

    public Task<RefundResult> GetRefundAsync(string refundId, CancellationToken ct) =>
        Call("GetRefund", write: false, ct, async t =>
        {
            var r = await _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: t);
            return new RefundResult(r.Id ?? refundId, r.Status?.Value ?? "", Parse(r.Amount));
        });

    // ---------------------------------------------------------------- vault
    public Task<VaultResult> CreatePaymentTokenAsync(string shopperId, CardInput card, CancellationToken ct) =>
        Call("CreatePaymentToken", write: true, ct, async t =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = Hash($"{shopperId}|{card.Number}|{card.Expiry}", 40),
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = "eshop" + Hash(shopperId, 16) },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = card.BillingCountry is null ? null : new Address
                            {
                                CountryCode = card.BillingCountry,
                                PostalCode = card.BillingPostalCode,
                            },
                        },
                    },
                },
            }, cancellationToken: t);
            var c = r.PaymentSource?.Card;
            return new VaultResult(r.Id ?? throw new PaymentException(502, "PayPal returned a payment token without an id."),
                c?.Brand?.Value ?? "UNKNOWN", c?.LastDigits ?? card.Number[^4..]);
        });

    public Task<bool> PaymentTokenExistsAsync(string vaultId, CancellationToken ct) =>
        Call("GetPaymentToken", write: false, ct, async t =>
        {
            try
            {
                await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: t);
                return true;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }
        });

    /// <summary>Deletes a vault token; a token PayPal no longer knows counts as deleted.</summary>
    public Task DeletePaymentTokenAsync(string vaultId, CancellationToken ct) =>
        Call<object?>("DeletePaymentToken", write: true, ct, async t =>
        {
            try { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t); }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            return null;
        });

    // ---------------------------------------------------------------- search
    public Task<SearchPage> SearchAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct) =>
        Call("SearchTransactions", write: false, ct, async t =>
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                PageSize = 100,
                Page = page,
            }, cancellationToken: t);
            var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null)
                .Select(i => new TxInfo(i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                    i.TransactionInitiationDate, Parse(i.TransactionAmount), i.TransactionAmount?.CurrencyCode, i.InvoiceId)).ToList();
            return new SearchPage(items, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
        }, null, TimeSpan.FromSeconds(60));

    // ------------------------------------------------------- error boundary
    private static Func<ApiException, string?> IssuesOf<TError>(Func<TError, Error?> get)
        where TError : PayPalServerSdk.Core.ErrorResponse.ApiError =>
        ex => ex is ApiException<TError> typed ? Describe(get(typed.Error)) : null;

    private static string? Describe(Error? e)
    {
        if (e is null) return null;
        var issues = e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
        return issues is { Count: > 0 } ? string.Join(",", issues) : e.Name;
    }

    private async Task<T> Call<T>(string op, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> f,
        Func<ApiException, string?>? detail = null, TimeSpan? budget = null)
    {
        // Writes run on the budget alone so a hang-up never cuts a write PayPal is carrying out.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget ?? ReadBudget);
        try
        {
            return await f(cts.Token);
        }
        catch (PaymentException) { throw; }
        catch (ApiException ex)
        {
            var debug = ex.Headers is not null && ex.Headers.TryGetValues("Paypal-Debug-Id", out var v) ? v.FirstOrDefault() : null;
            var issue = detail?.Invoke(ex);
            _log.LogWarning("PayPal {Operation} failed: HTTP {Status} {Issue} debug_id={DebugId}", op, (int)ex.StatusCode, issue, debug);
            var status = (int)ex.StatusCode;
            var mapped = status switch { 422 => 422, 409 => 409, _ => 502 };
            var msg = $"PayPal rejected {op} (HTTP {status}{(issue is null ? "" : ": " + issue)}).";
            throw new PaymentException(mapped, msg, debug, ex) { ProviderStatus = status };
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogWarning("PayPal {Operation} timed out ({Timeout}).", op, ex.Timeout);
            throw new PaymentException(504, $"PayPal did not answer {op} in time; the outcome is unknown.", null, ex) { OutcomeUnknown = write };
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning("PayPal {Operation} connection failure: {Type}", op, ex.InnerException?.GetType().Name);
            throw new PaymentException(502, $"PayPal could not be reached for {op}; the outcome is unknown.", null, ex) { OutcomeUnknown = write };
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal credentials rejected or missing during {Operation}", op);
            throw new PaymentException(502, "The payment provider is not available (credentials).", null, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PaymentException(504, $"PayPal call {op} exceeded its time budget; the outcome is unknown.", null, ex) { OutcomeUnknown = write };
        }
    }
}
