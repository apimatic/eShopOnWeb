using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

/// <summary>
/// paypal-server-sdk backed gateway. Every write carries a deterministic PayPal-Request-Id, so when a call dies with an
/// unknown outcome the identical call is replayed once with the same key (PayPal returns the original result rather than acting twice).
/// </summary>
public class PayPalGateway : IPayPalGateway
{
    // Total budget for one gateway call, across SDK retries, replay and token requests.
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    // ---- orders -----------------------------------------------------------------------------------------------

    public Task<string> CreateOrderAsync(string requestId, string invoiceId, string customId, decimal total, CancellationToken ct) =>
        RunAsync<string, CreateOrderError>("create order", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
        {
            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            InvoiceId = invoiceId,
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = PayPalServiceCollectionExtensions.Money(total) },
                        },
                    ],
                },
            }, cancellationToken: token);
            return order.Id ?? throw new PayPalException("PayPal did not return an order id.", null, true);
        });

    public Task<AuthorizeResult> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct) =>
        RunAsync<AuthorizeResult, AuthorizeOrderError>("authorize", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
        {
            var cardRequest = new CardRequest
            {
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                },
            };
            if (vaultId is not null)
            {
                cardRequest = cardRequest with { VaultId = vaultId };
            }
            else if (card is not null)
            {
                cardRequest = cardRequest with
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = ToAddress(card.BillingAddress),
                };
            }

            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest },
                },
            }, cancellationToken: token);

            var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var payerAction = r.Status?.Value == "PAYER_ACTION_REQUIRED"
                              || (r.Links?.Any(l => l.Rel == "payer-action") ?? false);
            return new AuthorizeResult(
                r.Status?.Value,
                payerAction,
                auth?.Id,
                auth?.Status?.Value,
                ParseTime(auth?.CreateTime),
                ParseTime(auth?.ExpirationTime),
                ParseMoney(auth?.Amount?.Value),
                r.PaymentSource?.Card?.Brand?.Value,
                r.PaymentSource?.Card?.LastDigits);
        });

    public Task<OrderPaymentsSnapshot> GetOrderPaymentsAsync(string payPalOrderId, CancellationToken ct) =>
        RunAsync<OrderPaymentsSnapshot, GetOrderError>("read order", e => Err(e.TryGetError(out var v) ? v : null), false, ct, async token =>
        {
            var order = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: token);
            var payments = order.PurchaseUnits?.FirstOrDefault()?.Payments;
            return new OrderPaymentsSnapshot(
                (payments?.Authorizations ?? []).Select(a => new AuthorizationInfo(a.Id, a.Status?.Value, ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), ParseMoney(a.Amount?.Value))).ToList(),
                (payments?.Captures ?? []).Select(c => ToCapture(c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown)).ToList(),
                (payments?.Refunds ?? []).Select(f => new RefundInfo(f.Id, f.Status?.Value, ParseMoney(f.Amount?.Value))).ToList());
        });

    // ---- payments ---------------------------------------------------------------------------------------------

    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        RunAsync<AuthorizationInfo, GetAuthorizedPaymentError>("read authorization", e => Err(e.TryGetError(out var v) ? v : null), false, ct, async token =>
            ToAuth(await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token)));

    public Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct) =>
        RunAsync<AuthorizationInfo, ReauthorizePaymentError>("reauthorize", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
            ToAuth(await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = _settings.CurrencyCode, Value = PayPalServiceCollectionExtensions.Money(amount) } },
            }, cancellationToken: token)));

    public Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct) =>
        RunAsync<CaptureInfo, CaptureAuthorizedPaymentError>("capture", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = _settings.CurrencyCode, Value = PayPalServiceCollectionExtensions.Money(amount) },
                    FinalCapture = true,
                },
            }, cancellationToken: token);
            return ToCapture(c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown);
        });

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        RunAsync<CaptureInfo, GetCapturedPaymentError>("read capture", e => Err(e.TryGetError(out var v) ? v : null), false, ct, async token =>
        {
            var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: token);
            return ToCapture(c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown);
        });

    public Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct) =>
        RunAsync<AuthorizationInfo, VoidPaymentError>("void authorization", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
        {
            var r = await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: token);
            // A minimal/empty body still means success; the caller re-reads the status when it is absent.
            return r is null ? new AuthorizationInfo(authorizationId, null, null, null, null) : ToAuth(r);
        });

    public Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal amount, CancellationToken ct) =>
        RunAsync<RefundInfo, RefundCapturedPaymentError>("refund", e => Err(e.TryGetError(out var v) ? v : null), true, ct, async token =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = new Money { CurrencyCode = _settings.CurrencyCode, Value = PayPalServiceCollectionExtensions.Money(amount) } },
            }, cancellationToken: token);
            return new RefundInfo(r.Id, r.Status?.Value, ParseMoney(r.Amount?.Value));
        });

    // ---- vault ------------------------------------------------------------------------------------------------

    public Task<VaultedCard> CreateVaultedCardAsync(string requestId, string? customerId, string merchantCustomerId, CardInput card, CancellationToken ct) =>
        RunAsync<VaultedCard, CreatePaymentTokenError>("save card", e => ErrV(e.TryGetErrorPaymentMethodTokens(out var v) ? v : null), true, ct, async token =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = customerId is not null
                        ? new Customer { Id = customerId }
                        : new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress),
                        },
                    },
                },
            }, cancellationToken: token);
            return ToVaulted(r) ?? throw new PayPalException("PayPal did not return a vault token id.", null, true);
        });

    public Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct) =>
        RunAsync<bool, DeletePaymentTokenError>("delete saved card", e => ErrV(e.TryGetErrorPaymentMethodTokens(out var v) ? v : null), false, ct, async token =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: token);
            return true;
        });

    // ---- reporting --------------------------------------------------------------------------------------------

    public async Task<TransactionPage> SearchTransactionsPageAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page,
            }, cancellationToken: cts.Token);
            var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(t => t is not null).Select(t => new PayPalTransaction(
                t!.TransactionId,
                t.PaypalReferenceId,
                t.TransactionEventCode,
                t.TransactionStatus,
                ParseMoney(t.TransactionAmount?.Value),
                t.TransactionAmount?.CurrencyCode,
                ParseMoney(t.FeeAmount?.Value),
                t.InvoiceId,
                ParseTime(t.TransactionInitiationDate))).ToList();
            return new TransactionPage(items, r.TotalPages ?? 1, r.LastRefreshedDatetime);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal transaction search rejected: HTTP {Status}", (int)ex.StatusCode);
            throw new PayPalException($"PayPal rejected the transaction search (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode, false, null, ex);
        }
        catch (Exception ex) when (ex is SdkException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new PayPalException("PayPal transaction search: no usable response.", 504, false, null, ex);
        }
    }

    // ---- plumbing ---------------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T, TErr>(string op, Func<TErr, string?> describe, bool isWrite, CancellationToken ct, Func<CancellationToken, Task<T>> call)
        where TErr : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        var attempts = isWrite ? 2 : 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call(cts.Token);
            }
            catch (PayPalException)
            {
                throw;
            }
            catch (ApiException<TErr> ex)
            {
                var status = (int)ex.StatusCode;
                var detail = describe(ex.Error);
                _logger.LogWarning("PayPal {Operation} rejected: HTTP {Status} {Detail}", op, status, detail);
                if (isWrite && status >= 500)
                {
                    // A 5xx on a write does not prove nothing happened: replay once with the same request id, then report unknown.
                    if (attempt < attempts && !cts.IsCancellationRequested)
                        continue;
                    throw new PayPalException($"PayPal {op} failed on PayPal's side (HTTP {status}); its outcome could not be confirmed. Try again.", status, true, detail, ex) { ServerError = true };
                }
                throw new PayPalException($"PayPal rejected {op} (HTTP {status}){(detail is null ? "" : ": " + detail)}", status, false, detail, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                // 2xx: the call may have succeeded and its result is unreadable (unknown). Otherwise PayPal rejected it.
                var status = (int)ex.StatusCode;
                var ok = status is >= 200 and < 300;
                _logger.LogWarning("PayPal {Operation}: unreadable response, HTTP {Status}", op, status);
                throw new PayPalException(
                    ok ? $"PayPal {op}: the response could not be read; the outcome is unknown. Repeat the same request to settle it."
                       : $"PayPal rejected {op} (HTTP {status}).",
                    status, ok && isWrite, null, ex);
            }
            catch (ApiException ex)
            {
                var status = (int)ex.StatusCode;
                _logger.LogWarning("PayPal {Operation} rejected: HTTP {Status}", op, status);
                throw new PayPalException($"PayPal rejected {op} (HTTP {status}).", status, false, null, ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "PayPal credentials missing or rejected");
                throw new PayPalException($"PayPal {op}: the merchant credentials were rejected or are not configured.", 502, false, null, ex);
            }
            catch (Exception ex) when (ex is SdkConnectionException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // Transport failure or budget timeout: the write may have landed. Replaying the same call with the
                // same request id returns the original result instead of acting twice.
                if (attempt < attempts && !ct.IsCancellationRequested && !cts.IsCancellationRequested)
                {
                    _logger.LogWarning("PayPal {Operation}: outcome unknown, replaying with the same request id", op);
                    continue;
                }
                throw new PayPalException($"PayPal {op}: no usable response{(isWrite ? "; the outcome is unknown. Repeat the same request to settle it" : "")}.", 504, isWrite, null, ex);
            }
        }
    }

    private static string? Err(Error? v) => v is null ? null : Fmt(v.Name, v.Message, v.DebugId, v.Details?.Select(d => d.Issue));

    private static string? ErrV(ErrorPaymentMethodTokens? v) => v is null ? null : Fmt(v.Name, v.Message, v.DebugId, v.Details?.Select(d => d.Issue));

    private static string Fmt(string name, string message, string debugId, IEnumerable<string>? issues)
    {
        var issueText = issues is null ? "" : string.Join(",", issues);
        return $"{name}: {message}{(issueText.Length > 0 ? " [" + issueText + "]" : "")} (debug_id {debugId})";
    }

    private static AuthorizationInfo ToAuth(PaymentAuthorization a) =>
        new(a.Id, a.Status?.Value, ParseTime(a.CreateTime), ParseTime(a.ExpirationTime), ParseMoney(a.Amount?.Value));

    private static CaptureInfo ToCapture(string? id, string? status, Money? amount, SellerReceivableBreakdown? breakdown) =>
        new(id, status, ParseMoney(amount?.Value), ParseMoney(breakdown?.PaypalFee?.Value), ParseMoney(breakdown?.NetAmount?.Value));

    private static VaultedCard? ToVaulted(PaymentTokenResponse t)
    {
        if (t.Id is null)
        {
            return null;
        }
        var card = t.PaymentSource?.Card;
        return new VaultedCard(t.Id, t.Customer?.Id, card?.Brand?.Value, card?.LastDigits, card?.Expiry, card?.VerificationStatus?.Value);
    }

    private static PayPalServerSdk.Models.Address? ToAddress(BillingAddressInput? a) =>
        a is null || string.IsNullOrWhiteSpace(a.CountryCode)
            ? null
            : new PayPalServerSdk.Models.Address
            {
                AddressLine1 = a.AddressLine1,
                AddressLine2 = a.AddressLine2,
                AdminArea2 = a.AdminArea2,
                AdminArea1 = a.AdminArea1,
                PostalCode = a.PostalCode,
                CountryCode = a.CountryCode!,
            };

    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
