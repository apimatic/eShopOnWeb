using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

/// <summary>
/// The only place that talks to PayPal (through PayPalServerSdk). Translates every SDK failure into a
/// <see cref="PaymentException"/> carrying a caller-safe message, an HTTP status and PayPal's debug id.
/// Never logs request bodies or card data.
/// </summary>
public class PayPalGateway
{
    // Per-call budget (covers retries + backoff). Writes ignore the caller's abort token so a hang-up
    // never cuts a write PayPal may already be carrying out; a repeat then finds the record.
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        Currency = options.Value.Currency!.Trim().ToUpperInvariant();
    }

    public string Currency { get; }

    // ---------------------------------------------------------------- money helpers

    private int Decimals => Currency is "JPY" or "HUF" or "TWD" ? 0 : 2;

    public decimal Round(decimal amount) => Math.Round(amount, Decimals, MidpointRounding.AwayFromZero);

    public string Format(decimal amount) => Round(amount).ToString("F" + Decimals, CultureInfo.InvariantCulture);

    private Money MoneyOf(decimal amount) => new() { CurrencyCode = Currency, Value = Format(amount) };

    private static decimal? Parse(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static decimal? Parse(Money? m) => Parse(m?.Value);

    private static DateTimeOffset? ParseDate(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ---------------------------------------------------------------- vault (saved cards)

    public Task<VaultedCard> SaveCardAsync(string requestKey, CardInput card, string? existingCustomerId, CancellationToken ct) =>
        Call("save card", write: true, ct, async t =>
        {
            SetupTokenResponse setup;
            try
            {
                setup = await _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
                {
                    PayPalRequestId = "eshop-st-" + requestKey,
                    Body = new SetupTokenRequest
                    {
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Name = card.Name,
                                Number = card.Number,
                                Expiry = card.Expiry,
                                SecurityCode = card.SecurityCode,
                                BillingAddress = ToAddress(card.BillingAddress),
                            },
                        },
                        Customer = existingCustomerId is null ? null : new Customer { Id = existingCustomerId },
                    },
                }, cancellationToken: t);
            }
            catch (ApiException<CreateSetupTokenError> ex)
            {
                throw Typed("save card", ex, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null);
            }

            if (setup.Status == PaymentTokenStatus.PayerActionRequired)
                throw new PaymentException(422,
                    "PayPal requires the shopper to approve this card in a browser (payer action required). That flow is not supported; try another card.");

            PaymentTokenResponse token;
            try
            {
                token = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
                {
                    PayPalRequestId = "eshop-pt-" + requestKey,
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken },
                        },
                        Customer = existingCustomerId is null ? null : new Customer { Id = existingCustomerId },
                    },
                }, cancellationToken: t);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                throw Typed("save card", ex, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null);
            }

            var c = token.PaymentSource?.Card;
            var last4 = c?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits;
            var brand = c?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value;
            var expiry = c?.Expiry ?? setup.PaymentSource?.Card?.Expiry;
            if (string.IsNullOrEmpty(token.Id))
                throw new PaymentException(502, "PayPal did not return a vault token for the card.");
            return new VaultedCard(token.Id, token.Customer?.Id, brand ?? "UNKNOWN", last4 ?? "????", expiry);
        });

    public Task DeleteVaultTokenAsync(string vaultId, CancellationToken ct) =>
        Call("delete card", write: true, ct, async t =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t);
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                // A token PayPal no longer holds is the outcome the caller asked for.
                if (ex.StatusCode == System.Net.HttpStatusCode.NotFound) return true;
                throw Typed("delete card", ex, ex.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null);
            }
            return true;
        });

    // ---------------------------------------------------------------- orders / authorization

    public Task<string> CreateOrderAsync(string requestId, int localOrderId, decimal total, CancellationToken ct) =>
        Call("create order", write: true, ct, async t =>
        {
            try
            {
                var o = await _client.Orders.CreateOrder(new CreateOrderRequest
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
                                Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(total) },
                                CustomId = localOrderId.ToString(CultureInfo.InvariantCulture),
                            },
                        ],
                    },
                }, cancellationToken: t);
                return o.Id ?? throw new PaymentException(502, "PayPal did not return an order id.");
            }
            catch (ApiException<CreateOrderError> ex)
            {
                throw Typed("create order", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    /// <summary>Authorizes (holds) the PayPal order with either a one-off card or a vaulted card.</summary>
    public Task<AuthorizeResult> AuthorizeAsync(string requestId, string paypalOrderId, CardInput? card, string? vaultId, CancellationToken ct) =>
        Call("authorize", write: true, ct, async t =>
        {
            try
            {
                var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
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
                                    BillingAddress = ToAddress(card.BillingAddress),
                                },
                        },
                    },
                }, cancellationToken: t);
                var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                return new AuthorizeResult(
                    r.Status?.Value ?? "UNKNOWN",
                    auth is null ? null : ToInfo(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime),
                    r.PaymentSource?.Card?.Brand?.Value,
                    r.PaymentSource?.Card?.LastDigits,
                    r.Status == OrderStatus.PayerActionRequired);
            }
            catch (ApiException<AuthorizeOrderError> ex)
            {
                throw Typed("authorize", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    public Task<PayPalOrderSnapshot> GetOrderAsync(string paypalOrderId, CancellationToken ct) =>
        Call("get order", write: false, ct, async t =>
        {
            try
            {
                var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: t);
                var pay = o.PurchaseUnits?.FirstOrDefault()?.Payments;
                return new PayPalOrderSnapshot(
                    o.Id ?? paypalOrderId,
                    o.Status?.Value ?? "UNKNOWN",
                    (pay?.Authorizations ?? []).Select(a => ToInfo(a.Id, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)!).ToList(),
                    (pay?.Captures ?? []).Select(c => new CaptureInfo(c.Id ?? "", c.Status?.Value ?? "UNKNOWN",
                        Parse(c.SellerReceivableBreakdown?.GrossAmount ?? c.Amount), Parse(c.SellerReceivableBreakdown?.PaypalFee),
                        Parse(c.SellerReceivableBreakdown?.NetAmount))).ToList(),
                    (pay?.Refunds ?? []).Select(r => new RefundInfo(r.Id ?? "", r.Status?.Value ?? "UNKNOWN", Parse(r.Amount), r.CustomId)).ToList());
            }
            catch (ApiException<GetOrderError> ex)
            {
                throw Typed("get order", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    // ---------------------------------------------------------------- authorization lifecycle

    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Call("get authorization", write: false, ct, async t =>
        {
            try
            {
                var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t);
                return ToInfo(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)!;
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                throw Typed("get authorization", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    public Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, CancellationToken ct) =>
        Call("reauthorize", write: true, ct, async t =>
        {
            try
            {
                var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                }, cancellationToken: t);
                return ToInfo(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)!;
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                throw Typed("reauthorize", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    public Task VoidAsync(string requestId, string authorizationId, CancellationToken ct) =>
        Call("void authorization", write: true, ct, async t =>
        {
            try
            {
                await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: t);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                throw Typed("void authorization", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
            catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
            {
                // Empty / minimal 2xx body: the caller confirms through GetAuthorizationAsync.
            }
            return true;
        });

    public Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, string? invoiceId, CancellationToken ct) =>
        Call("capture", write: true, ct, async t =>
        {
            try
            {
                var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true, InvoiceId = invoiceId },
                }, cancellationToken: t);
                return new CaptureInfo(c.Id ?? throw new PaymentException(502, "PayPal did not return a capture id."),
                    c.Status?.Value ?? "UNKNOWN",
                    Parse(c.SellerReceivableBreakdown?.GrossAmount ?? c.Amount),
                    Parse(c.SellerReceivableBreakdown?.PaypalFee),
                    Parse(c.SellerReceivableBreakdown?.NetAmount));
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                throw Typed("capture", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Call("get capture", write: false, ct, async t =>
        {
            try
            {
                var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t);
                return new CaptureInfo(c.Id ?? captureId, c.Status?.Value ?? "UNKNOWN",
                    Parse(c.SellerReceivableBreakdown?.GrossAmount ?? c.Amount),
                    Parse(c.SellerReceivableBreakdown?.PaypalFee),
                    Parse(c.SellerReceivableBreakdown?.NetAmount));
            }
            catch (ApiException<GetCapturedPaymentError> ex)
            {
                throw Typed("get capture", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    public Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal amount, string customId, string? note, CancellationToken ct) =>
        Call("refund", write: true, ct, async t =>
        {
            try
            {
                var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = customId, NoteToPayer = note },
                }, cancellationToken: t);
                return new RefundInfo(r.Id ?? throw new PaymentException(502, "PayPal did not return a refund id."),
                    r.Status?.Value ?? "UNKNOWN", Parse(r.Amount) ?? amount, r.CustomId);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw Typed("refund", ex, ex.Error.TryGetError(out var e) ? e : null);
            }
        });

    // ---------------------------------------------------------------- transaction search

    /// <summary>One page of PayPal's transaction report for a window of at most 31 days.</summary>
    public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct) =>
        Call("transaction search", write: false, ct, async t =>
        {
            try
            {
                var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                {
                    StartDate = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    EndDate = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    PageSize = 500,
                    Page = page,
                    BalanceAffectingRecordsOnly = "N",
                }, cancellationToken: t);
                var txs = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new PayPalTransaction(
                    i!.TransactionId,
                    i.PaypalReferenceId,
                    i.PaypalReferenceIdType?.Value,
                    i.TransactionEventCode,
                    i.TransactionStatus,
                    i.TransactionInitiationDate,
                    Parse(i.TransactionAmount?.Value),
                    i.TransactionAmount?.CurrencyCode,
                    Parse(i.FeeAmount?.Value),
                    i.InvoiceId,
                    i.CustomField)).ToList();
                return new TransactionPage(txs, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
            }
            catch (ApiException<RawError> ex)
            {
                throw Raw("transaction search", ex);
            }
        });

    // ---------------------------------------------------------------- plumbing

    private static Address? ToAddress(BillingAddressInput? a) =>
        a is null ? null : new Address
        {
            AddressLine1 = a.AddressLine1,
            AddressLine2 = a.AddressLine2,
            AdminArea1 = a.AdminArea1,
            AdminArea2 = a.AdminArea2,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode ?? "US",
        };

    private static AuthorizationInfo? ToInfo(string? id, AuthorizationStatus? status, Money? amount, string? created, string? expires) =>
        id is null ? null : new AuthorizationInfo(id, status?.Value ?? "UNKNOWN", Parse(amount), ParseDate(created), ParseDate(expires));

    private async Task<T> Call<T>(string op, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (PaymentException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!write && ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: unreadable response (HTTP {Status}).", op, (int)ex.StatusCode);
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw new PaymentException(ok ? 502 : MapStatus((int)ex.StatusCode),
                ok ? $"PayPal {op}: the response could not be processed; the outcome is unknown." : $"PayPal {op} was rejected (HTTP {(int)ex.StatusCode}).");
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {Status}.", op, (int)ex.StatusCode);
            throw new PaymentException(MapStatus((int)ex.StatusCode), $"PayPal {op} failed (HTTP {(int)ex.StatusCode}).");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out.", op);
            throw new PaymentException(504, $"PayPal {op} timed out{(write ? "; the outcome is unknown, repeat the request to settle it" : "")}.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation}: connection failure.", op);
            throw new PaymentException(502, $"PayPal could not be reached for {op}{(write ? "; the outcome is unknown, repeat the request to settle it" : "")}.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were missing or rejected for {Operation}.", op);
            throw new PaymentException(502, "The payment provider is unavailable (credentials rejected).");
        }
    }

    /// <summary>Case-A error: carries PayPal's name, message, issues and debug id.</summary>
    private PaymentException Typed(string op, ApiException ex, Error? body) =>
        Describe(op, ex, body?.Name, body?.Message, body?.DebugId, body?.Details?.Select(d => d.Issue));

    private PaymentException Typed(string op, ApiException ex, ErrorPaymentMethodTokens? body) =>
        Describe(op, ex, body?.Name, body?.Message, body?.DebugId, body?.Details?.Select(d => d.Issue));

    private PaymentException Raw(string op, ApiException<RawError> ex) =>
        Describe(op, ex, null, null, null, null);

    private PaymentException Describe(string op, ApiException ex, string? name, string? message, string? debugId, IEnumerable<string>? issues)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} {Issues} debug_id={DebugId}",
            op, status, name, issues is null ? "" : string.Join(",", issues), debugId);
        var detail = string.Join("; ", new[] { name, issues is null ? null : string.Join(",", issues), message }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new PaymentException(MapStatus(status),
            $"PayPal {op} failed (HTTP {status}){(detail.Length > 0 ? ": " + detail : "")}{(debugId is null ? "" : $" [PayPal debug id {debugId}]")}",
            debugId, ex);
    }

    // 4xx that the caller can act on keep their status; our credentials / quota / unknowns are 5xx.
    private static int MapStatus(int s) => s switch
    {
        401 or 403 => 502,
        429 => 503,
        404 => 502,
        >= 400 and < 500 => s,
        _ => 502,
    };
}
