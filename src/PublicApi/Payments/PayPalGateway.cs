using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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

public record CardInput(string Number, string Expiry, string SecurityCode, string? Name);
public record VaultedCard(string TokenId, string? CustomerId, string? Brand, string? Last4, string? Expiry, string? Name);
public record AuthorizationInfo(string PayPalOrderId, string AuthorizationId, string Status, DateTimeOffset? ExpiresAt, string? Brand, string? Last4);
public record AuthorizationState(string Id, string Status, DateTimeOffset? ExpiresAt, decimal? Amount);
public record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string Status, decimal? Amount);
public record SearchRow(string TransactionId, string? ReferenceId, string? EventCode, string? InvoiceId, string? CustomField,
    decimal? Amount, string? Currency, string? Status, string? Date);
public record SearchOutcome(List<SearchRow> Rows, bool Complete, int PagesFetched, string? LastRefreshed);

/// <summary>
/// The one place that talks to PayPal, always through the PayPal Server SDK. SDK/transport failures are
/// translated to <see cref="PayPalException"/> (no SDK type or body ever reaches a caller).
/// </summary>
public sealed class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;
    private readonly PayPalOptions _options;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        _options = options.Value;
    }

    public string Currency => _options.CurrencyCode;

    /// <summary>Namespaces every id we mint for PayPal (request ids, invoice ids) per deployment.</summary>
    public string IdPrefix => string.IsNullOrWhiteSpace(_options.InvoicePrefix) ? "eshop" : _options.InvoicePrefix.Trim();

    // ---------------------------------------------------------------- vault

    public Task<VaultedCard> CreateVaultTokenAsync(string merchantCustomerId, string? payPalCustomerId, CardInput card, string requestId) =>
        Run<PaymentTokenResponse, CreatePaymentTokenError, VaultedCard>("vault.create", async ct =>
        {
            var response = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = payPalCustomerId is null ? new Customer { MerchantCustomerId = merchantCustomerId } : new Customer { Id = payPalCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                        },
                    },
                },
            }, cancellationToken: ct);
            return ToVaulted(response);
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, x.Message, x.DebugId) : null);

    public Task<VaultedCard?> GetVaultTokenAsync(string tokenId) =>
        Run<PaymentTokenResponse, GetPaymentTokenError, VaultedCard?>("vault.get", async ct =>
        {
            try
            {
                return ToVaulted(await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct));
            }
            catch (ApiException<GetPaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, x.Message, x.DebugId) : null);

    public Task DeleteVaultTokenAsync(string tokenId) =>
        Run<bool, DeletePaymentTokenError, bool>("vault.delete", async ct =>
        {
            try { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct); }
            catch (ApiException<DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, x.Message, x.DebugId) : null);

    // ------------------------------------------------------------ authorize

    /// <summary>Holds <paramref name="amount"/> on a card (one-off or vaulted). Does not capture.</summary>
    public Task<AuthorizationInfo> AuthorizeAsync(int eshopOrderId, int attemptNo, decimal amount, CardInput? card, string? vaultTokenId, string requestId) =>
        Run<AuthorizationInfo, CreateOrderError, AuthorizationInfo>("orders.authorize", async ct =>
        {
            var source = new CardRequest();
            source = card is not null
                ? source with { Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode, Name = card.Name }
                : source with
                {
                    VaultId = vaultTokenId,
                    // A shopper-initiated charge of a card previously vaulted for later use.
                    StoredCredential = new CardStoredCredential
                    {
                        PaymentInitiator = PaymentInitiator.Customer,
                        PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                        Usage = StoredPaymentSourceUsageType.Subsequent,
                    },
                };

            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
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
                            InvoiceId = InvoiceId(eshopOrderId, attemptNo),
                            CustomId = eshopOrderId.ToString(CultureInfo.InvariantCulture),
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Money(amount) },
                        },
                    ],
                    PaymentSource = new PayPalServerSdk.Models.PaymentSource { Card = source },
                },
            }, cancellationToken: ct);

            if (order.Id is null) throw new PayPalException("PayPal returned no order id.");
            if (order.Status == OrderStatus.PayerActionRequired)
                throw new PayPalException("PayPal requires the shopper to approve this card payment in a browser (payer action required); " +
                                          "this API cannot complete that challenge.", 422);

            var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var card2 = order.PaymentSource?.Card;
            if (auth?.Id is null)
            {
                // Created with its payment source but not yet authorized: authorize the order now.
                var authorized = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = order.Id,
                    PayPalRequestId = "eshop-auth-" + order.Id,
                    Prefer = "return=representation",
                    // The payment source was already supplied when the order was created.
                }, cancellationToken: ct);
                if (authorized.Status == OrderStatus.PayerActionRequired)
                    throw new PayPalException("PayPal requires the shopper to approve this card payment in a browser (payer action required); " +
                                              "this API cannot complete that challenge.", 422);
                auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                card2 ??= null;
            }
            if (auth?.Id is null) throw new PayPalException("PayPal did not authorize the payment (status " + order.Status?.Value + ").", 422);
            if (auth.Status == AuthorizationStatus.Denied)
                throw new PayPalException("PayPal denied the authorization.", 422, "DENIED");

            return new AuthorizationInfo(order.Id, auth.Id, auth.Status?.Value ?? "CREATED", ParseTime(auth.ExpirationTime),
                card2?.Brand?.Value, card2?.LastDigits);
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    public Task<AuthorizationState> GetAuthorizationAsync(string authorizationId) =>
        Run<PaymentAuthorization, GetAuthorizedPaymentError, AuthorizationState>("payments.getAuthorization", async ct =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return new AuthorizationState(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", ParseTime(a.ExpirationTime), ParseMoney(a.Amount));
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    public Task<AuthorizationState> ReauthorizeAsync(string authorizationId, decimal amount, string requestId) =>
        Run<PaymentAuthorization, ReauthorizePaymentError, AuthorizationState>("payments.reauthorize", async ct =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = Currency, Value = MoneyValue(amount) } },
            }, cancellationToken: ct);
            return new AuthorizationState(a.Id ?? authorizationId, a.Status?.Value ?? "CREATED", ParseTime(a.ExpirationTime), ParseMoney(a.Amount));
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    // -------------------------------------------------------------- capture

    public Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId) =>
        Run<CapturedPayment, CaptureAuthorizedPaymentError, CaptureInfo>("payments.capture", async ct =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = MoneyValue(amount) },
                    FinalCapture = true,
                },
            }, cancellationToken: ct);
            return ToCapture(c);
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    public Task<CaptureInfo> GetCaptureAsync(string captureId) =>
        Run<CapturedPayment, GetCapturedPaymentError, CaptureInfo>("payments.getCapture", async ct =>
            ToCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct)),
            e => e.TryGetError(out var x) ? Detail(x) : null);

    public Task<string> VoidAsync(string authorizationId, string requestId) =>
        Run<PaymentAuthorization, VoidPaymentError, string>("payments.void", async ct =>
        {
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: ct);
            return "VOIDED";
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    // --------------------------------------------------------------- refund

    public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestId, string customId) =>
        Run<Refund, RefundCapturedPaymentError, RefundInfo>("payments.refund", async ct =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = MoneyValue(amount) },
                    CustomId = customId,
                },
            }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? throw new PayPalException("PayPal returned no refund id."), r.Status?.Value ?? "PENDING", ParseMoney(r.Amount) ?? amount);
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    /// <summary>Finds a refund PayPal holds for a PayPal order by the custom id we sent (never "the first row").</summary>
    public Task<RefundInfo?> FindRefundByCustomIdAsync(string payPalOrderId, string customId) =>
        Run<Order, GetOrderError, RefundInfo?>("orders.get", async ct =>
        {
            var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct);
            var refund = o.PurchaseUnits?.SelectMany(p => p.Payments?.Refunds ?? []).FirstOrDefault(r => r.CustomId == customId);
            return refund?.Id is null ? null : new RefundInfo(refund.Id, refund.Status?.Value ?? "PENDING", ParseMoney(refund.Amount));
        }, e => e.TryGetError(out var x) ? Detail(x) : null);

    // ------------------------------------------------------ transaction search

    /// <summary>All pages of PayPal's transaction search for [from, to] (split into windows of at most 31 days).</summary>
    public async Task<SearchOutcome> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to)
    {
        var rows = new List<SearchRow>();
        var complete = true;
        var pagesFetched = 0;
        string? lastRefreshed = null;
        var cursor = from;
        while (cursor < to)
        {
            var windowEnd = cursor.AddDays(31) < to ? cursor.AddDays(31) : to;
            var page = 1;
            var totalPages = 1;
            do
            {
                var p = page;
                var s = cursor; var e = windowEnd;
                var response = await Run<SearchResponse, RawError, SearchResponse>("search.transactions", async ct =>
                    await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                    {
                        StartDate = Rfc3339(s),
                        EndDate = Rfc3339(e),
                        Fields = "transaction_info",
                        BalanceAffectingRecordsOnly = "N",
                        PageSize = 100,
                        Page = p,
                    }, cancellationToken: ct),
                    _ => null);
                pagesFetched++;
                totalPages = response.TotalPages ?? 1;
                lastRefreshed = response.LastRefreshedDatetime ?? lastRefreshed;
                foreach (var d in response.TransactionDetails ?? [])
                {
                    var t = d.TransactionInfo;
                    if (t?.TransactionId is null) continue;
                    rows.Add(new SearchRow(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, t.InvoiceId, t.CustomField,
                        ParseMoney(t.TransactionAmount?.Value), t.TransactionAmount?.CurrencyCode, t.TransactionStatus, t.TransactionInitiationDate));
                }
                if (pagesFetched >= 2000) { complete = false; break; }
                page++;
            } while (page <= totalPages);
            if (!complete) break;
            cursor = windowEnd;
        }
        return new SearchOutcome(rows, complete, pagesFetched, lastRefreshed);
    }

    // -------------------------------------------------------------- helpers

    /// <summary>PayPal wants a unique invoice id per transaction attempt; the attempt number keeps a retried payment valid.</summary>
    public string InvoiceId(int orderId, int attemptNo) =>
        $"{IdPrefix}-order-{orderId}-{attemptNo}";

    public static string MoneyValue(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Name/message/debug id of a PayPal error; includes issue codes and fields but never submitted values.</summary>
    private static (string? Name, string? Message, string? DebugId) Detail(PayPalServerSdk.Models.Error x)
    {
        var issues = (x.Details ?? []).Take(3).Select(d => d.Issue + (d.Field is null ? "" : " (" + d.Field + ")") + (d.Description is null ? "" : ": " + d.Description)).ToList();
        var name = (x.Details?.FirstOrDefault()?.Issue) ?? x.Name;
        return (name, issues.Count > 0 ? string.Join("; ", issues) : x.Message, x.DebugId);
    }

    private static string Money(decimal amount) => MoneyValue(amount);

    private static decimal? ParseMoney(Money? m) => ParseMoney(m?.Value);
    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static VaultedCard ToVaulted(PaymentTokenResponse r)
    {
        var card = r.PaymentSource?.Card;
        return new VaultedCard(r.Id ?? throw new PayPalException("PayPal returned no vault token id."), r.Customer?.Id,
            card?.Brand?.Value, card?.LastDigits, card?.Expiry, card?.Name);
    }

    private static CaptureInfo ToCapture(CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id ?? throw new PayPalException("PayPal returned no capture id."), c.Status?.Value ?? "PENDING",
            ParseMoney(c.Amount) ?? ParseMoney(b?.GrossAmount), ParseMoney(b?.PaypalFee), ParseMoney(b?.NetAmount));
    }

    /// <summary>Runs one SDK call on a whole-call budget and translates every SDK failure kind.</summary>
    private async Task<TResult> Run<TResponse, TError, TResult>(string operation, Func<CancellationToken, Task<TResult>> call,
        Func<TError, (string? Name, string? Message, string? DebugId)?> readError)

    {
        // A write must not be cut by a caller hang-up after PayPal may have acted, so the budget is the only bound.
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var d = readError(ex.Error);
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId}", operation, (int)ex.StatusCode, d?.Name, d?.DebugId);
            throw Translate(ex.StatusCode, d?.Name, d?.Message, d?.DebugId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("PayPal {Operation} returned an unreadable body: HTTP {Status}", operation, (int)ex.StatusCode);
            throw new PayPalException("PayPal returned a response that could not be processed.", (int)ex.StatusCode,
                outcomeUnknown: (int)ex.StatusCode is >= 200 and < 300, inner: ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status}", operation, (int)ex.StatusCode);
            throw Translate(ex.StatusCode, null, null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation}: no usable response ({Kind})", operation, ex is SdkTimeoutException ? "timeout" : "connection");
            throw new PayPalException("PayPal did not answer; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials missing or rejected", operation);
            throw new PayPalException("PayPal credentials are missing or were rejected.", 401, inner: ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new PayPalException("PayPal call exceeded its time budget; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
    }

    private static PayPalException Translate(HttpStatusCode status, string? name, string? message, string? debugId, Exception inner)
    {
        var text = message is null
            ? $"PayPal rejected the request (HTTP {(int)status})."
            : $"PayPal rejected the request (HTTP {(int)status}{(name is null ? "" : " " + name)}): {message}";
        return new PayPalException(text, (int)status, name, debugId, outcomeUnknown: (int)status >= 500, inner: inner);
    }
}
