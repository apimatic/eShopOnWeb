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

public record CardInput(string Number, string Expiry, string SecurityCode, string? Name, BillingAddressInput? BillingAddress);
public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string CountryCode);

public record VaultedCard(string TokenId, string? CustomerId, string? Brand, string? Last4, string? Expiry);
public record AuthorizationInfo(string? PayPalOrderId, string AuthorizationId, string Status, decimal Amount,
    DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Brand, string? Last4);
public record CaptureInfo(string CaptureId, string Status, decimal Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string RefundId, string Status, decimal Amount);
public record PayPalTransaction(string TransactionId, string? Status, decimal Amount, string? Currency, string? InvoiceId, string? EventCode, string? Date);
public record TransactionPage(IReadOnlyList<PayPalTransaction> Items, int TotalPages);

/// <summary>
/// The only place that talks to PayPal, always through PayPalServerSdk.
/// Card details pass through here but are never logged or stored.
/// </summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;
    public string Currency { get; }

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        Currency = options.Value.Currency!.Trim().ToUpperInvariant();
    }

    public static string FormatAmount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal ParseAmount(string? v) => decimal.Parse(v ?? "0", CultureInfo.InvariantCulture);
    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    private Money Money(decimal amount) => new() { CurrencyCode = Currency, Value = FormatAmount(amount) };

    // ---------- error boundary: one ladder for every call ----------
    private async Task<T> Run<T>(string op, Func<Task<T>> call)
    {
        try { return await call(); }
        catch (PayPalException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            var st = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {Op}: unreadable response (HTTP {Status})", op, st);
            throw st is >= 200 and < 300
                ? new PayPalException(PayPalFailure.Unknown, "PayPal returned a response that could not be processed.", st, inner: ex)
                : FromStatus(st, "PayPal rejected the request.", null, null, ex);
        }
        catch (ApiException<RawError> ex) { throw FromStatus((int)ex.StatusCode, "PayPal rejected the request.", null, null, ex); }
        catch (ApiException ex) { throw FromStatus((int)ex.StatusCode, "PayPal rejected the request.", null, null, ex); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Op}: timed out", op);
            throw new PayPalException(PayPalFailure.Unknown, "PayPal did not answer in time.", inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Op}: connection failure", op);
            throw new PayPalException(PayPalFailure.Unknown, "PayPal is unreachable.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException, "PayPal {Op}: authentication with PayPal failed", op);
            throw new PayPalException(PayPalFailure.Configuration, "Payment provider credentials are missing or rejected.", inner: ex);
        }
    }

    private PayPalException FromStatus(int status, string message, IReadOnlyList<string>? issues, string? debugId, Exception inner)
    {
        _logger.LogWarning("PayPal error HTTP {Status} issues={Issues} debug_id={DebugId}", status,
            issues == null ? "" : string.Join(",", issues), debugId);
        return status switch
        {
            401 or 403 => new PayPalException(PayPalFailure.Configuration, "Payment provider credentials are missing or rejected.", status, issues, debugId, inner),
            404 => new PayPalException(PayPalFailure.NotFound, message, status, issues, debugId, inner),
            >= 500 => new PayPalException(PayPalFailure.Unknown, "PayPal had an internal error.", status, issues, debugId, inner),
            _ => new PayPalException(PayPalFailure.Rejected, message, status, issues, debugId, inner)
        };
    }

    private PayPalException Detail(int status, Error? e, Exception inner, string fallback)
    {
        var issues = e?.Details?.Select(d => d.Issue).ToList();
        var text = e?.Details?.FirstOrDefault()?.Description ?? e?.Message ?? fallback;
        return FromStatus(status, text, issues, e?.DebugId, inner);
    }

    private PayPalException Detail(int status, ErrorPaymentMethodTokens? e, Exception inner)
    {
        var issues = e?.Details?.Select(d => d.Issue).ToList();
        var text = e?.Details?.FirstOrDefault()?.Description ?? e?.Message ?? "PayPal rejected the card.";
        return FromStatus(status, text, issues, e?.DebugId, inner);
    }

    // ---------- Vault ----------
    public Task<VaultedCard> SaveCardAsync(CardInput card, string? customerId, string merchantCustomerId, string requestKey, CancellationToken ct) =>
        Run("vault.save", async () =>
        {
            var token = await ErrTok(() => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestKey,
                Body = new PaymentTokenRequest
                {
                    Customer = customerId != null ? new Customer { Id = customerId } : new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: ct));

            if (token.Links?.Any(l => l.Rel == "payer-action") ?? false)
                throw new PayPalException(PayPalFailure.ChallengeRequired, "PayPal requires the shopper to approve this card in a browser; this API does not support that.");

            var c = token.PaymentSource?.Card;
            _logger.LogInformation("Vaulted PayPal payment token {TokenId}", token.Id);
            return new VaultedCard(token.Id!, token.Customer?.Id ?? customerId,
                c?.Brand?.ToString(), c?.LastDigits, c?.Expiry);
        });

    private async Task<T> ErrTok<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<CreateSetupTokenError> ex)
        {
            throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex), raw => FromStatus((int)ex.StatusCode, "PayPal rejected the card.", null, null, ex));
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex), raw => FromStatus((int)ex.StatusCode, "PayPal rejected the card.", null, null, ex));
        }
    }

    public Task DeleteCardAsync(string tokenId, CancellationToken ct) =>
        Run("vault.delete", async () =>
        {
            try { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct); }
            catch (ApiException ex) when ((int)ex.StatusCode == 404)
            {
                _logger.LogInformation("PayPal payment token {TokenId} already gone", tokenId); // already deleted = success
            }
            return 0;
        });

    private static Address? ToAddress(BillingAddressInput? a) => a == null ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode
    };

    // ---------- Orders: authorize ----------
    /// <summary>Puts a hold on <paramref name="amount"/>. Exactly one of card / vaultTokenId is used.</summary>
    public Task<AuthorizationInfo> AuthorizeAsync(decimal amount, string invoiceId, string requestId,
        CardInput? card, string? vaultTokenId, CancellationToken ct) =>
        Run("orders.authorize", async () =>
        {
            var source = new CardRequest();
            if (vaultTokenId != null) source = new CardRequest { VaultId = vaultTokenId };
            else if (card != null) source = new CardRequest
            {
                Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode,
                Name = card.Name, BillingAddress = ToAddress(card.BillingAddress)
            };
            else throw new ArgumentException("A card or a saved payment method is required.");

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
                        PurchaseUnits = new[]
                        {
                            new PurchaseUnitRequest
                            {
                                ReferenceId = invoiceId,
                                InvoiceId = invoiceId,
                                CustomId = invoiceId,
                                Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatAmount(amount) }
                            }
                        },
                        PaymentSource = new PaymentSource { Card = source }
                    }
                }, cancellationToken: ct);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal declined the payment."),
                    raw => FromStatus((int)ex.StatusCode, "PayPal declined the payment.", null, null, ex));
            }

            EnsureNoChallenge(order.Status, order.Links);
            var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            string? brand = order.PaymentSource?.Card?.Brand?.ToString(), last4 = order.PaymentSource?.Card?.LastDigits;

            if (auth == null)
            {
                // Create did not authorize by itself: authorize the order now.
                try
                {
                    var done = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                    {
                        Id = order.Id!,
                        PayPalRequestId = requestId + "-a",
                        Prefer = "return=representation"
                    }, cancellationToken: ct);
                    EnsureNoChallenge(done.Status, done.Links);
                    auth = done.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                    brand ??= done.PaymentSource?.Card?.Brand?.ToString();
                    last4 ??= done.PaymentSource?.Card?.LastDigits;
                }
                catch (ApiException<AuthorizeOrderError> ex)
                {
                    throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal declined the payment."),
                        raw => FromStatus((int)ex.StatusCode, "PayPal declined the payment.", null, null, ex));
                }
            }

            if (auth?.Id == null)
                throw new PayPalException(PayPalFailure.Rejected, "PayPal did not authorize the payment.");
            if (auth.Status == AuthorizationStatus.Denied)
                throw new PayPalException(PayPalFailure.Rejected, "The card was declined.");

            return new AuthorizationInfo(order.Id, auth.Id, auth.Status?.ToString() ?? "CREATED", ParseAmount(auth.Amount?.Value),
                ParseTime(auth.CreateTime), ParseTime(auth.ExpirationTime), brand, last4);
        });

    private static void EnsureNoChallenge(OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        if (status == OrderStatus.PayerActionRequired || (links?.Any(l => l.Rel == "payer-action") ?? false))
            throw new PayPalException(PayPalFailure.ChallengeRequired,
                "PayPal requires the shopper to approve this payment in a browser; this API does not support that.");
    }

    // ---------- Payments ----------
    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Run("payments.getAuthorization", async () =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return ToAuth(a);
        });

    private static AuthorizationInfo ToAuth(PaymentAuthorization a) =>
        new(null, a.Id!, a.Status?.ToString() ?? "", ParseAmount(a.Amount?.Value), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), null, null);

    public Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Run("payments.reauthorize", async () =>
        {
            try
            {
                var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest { Amount = Money(amount) }
                }, cancellationToken: ct);
                return ToAuth(a);
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal could not renew the authorization."),
                    raw => FromStatus((int)ex.StatusCode, "PayPal could not renew the authorization.", null, null, ex),
                    _ => FromStatus((int)ex.StatusCode, "PayPal could not renew the authorization.", null, null, ex));
            }
        });

    public Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string? invoiceId, string requestId, CancellationToken ct) =>
        Run("payments.capture", async () =>
        {
            CapturedPayment c;
            try
            {
                c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true, InvoiceId = invoiceId }
                }, cancellationToken: ct);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal could not capture the payment."),
                    raw => FromStatus((int)ex.StatusCode, "PayPal could not capture the payment.", null, null, ex),
                    _ => FromStatus((int)ex.StatusCode, "PayPal could not capture the payment.", null, null, ex));
            }
            if (c.SellerReceivableBreakdown?.PaypalFee == null && c.Id != null && c.Status == CaptureStatus.Completed)
                c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = c.Id }, cancellationToken: ct);
            return ToCapture(c);
        });

    private static CaptureInfo ToCapture(CapturedPayment c) =>
        new(c.Id!, c.Status?.ToString() ?? "", ParseAmount(c.Amount?.Value),
            c.SellerReceivableBreakdown?.PaypalFee == null ? null : ParseAmount(c.SellerReceivableBreakdown.PaypalFee.Value),
            c.SellerReceivableBreakdown?.NetAmount == null ? null : ParseAmount(c.SellerReceivableBreakdown.NetAmount.Value));

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Run("payments.getCapture", async () =>
            ToCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct)));

    public Task VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Run("payments.void", async () =>
        {
            try
            {
                await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: ct);
            }
            catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
            {
                // PayPal answers a successful void with 204 and no body, which the generated model cannot read.
                // The 2xx status is the success signal; there is nothing in the body to lose.
                _logger.LogInformation("PayPal void acknowledged with HTTP {Status}", (int)ex.StatusCode);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal could not release the hold."),
                    raw => FromStatus((int)ex.StatusCode, "PayPal could not release the hold.", null, null, ex),
                    _ => FromStatus((int)ex.StatusCode, "PayPal could not release the hold.", null, null, ex));
            }
            return 0;
        });

    public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestId, string customId, CancellationToken ct) =>
        Run("payments.refund", async () =>
        {
            try
            {
                var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest { Amount = Money(amount), CustomId = customId }
                }, cancellationToken: ct);
                return new RefundInfo(r.Id!, r.Status?.ToString() ?? "", ParseAmount(r.Amount?.Value ?? FormatAmount(amount)));
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw ex.Error.Match(e => Detail((int)ex.StatusCode, e, ex, "PayPal could not refund the payment."),
                    raw => FromStatus((int)ex.StatusCode, "PayPal could not refund the payment.", null, null, ex),
                    _ => FromStatus((int)ex.StatusCode, "PayPal could not refund the payment.", null, null, ex));
            }
        });

    // ---------- Transaction search ----------
    public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct) =>
        Run("transactionSearch", async () =>
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Page = page,
                PageSize = pageSize,
                BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: ct);
            var items = (r.TransactionDetails ?? new List<TransactionDetails>())
                .Where(t => t.TransactionInfo?.TransactionId != null)
                .Select(t => t.TransactionInfo!)
                .Select(i => new PayPalTransaction(i.TransactionId!, i.TransactionStatus,
                    ParseAmount(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, i.InvoiceId,
                    i.TransactionEventCode, i.TransactionInitiationDate))
                .ToList();
            return new TransactionPage(items, r.TotalPages ?? 1);
        });
}
