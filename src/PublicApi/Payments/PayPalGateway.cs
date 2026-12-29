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

/// <summary>The only class that talks to PayPal, and only through paypal-server-sdk.</summary>
public sealed class PayPalGateway : IPayPalGateway
{
    private const string Representation = "return=representation";
    // Writes are never resent by the SDK: a repeat is settled by the caller (Converge) against PayPal's record.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    private sealed record ProviderError(string Name, string Message, string DebugId, string? Issue);

    private static ProviderError? Read(PayPalServerSdk.Models.Error? e) =>
        e is null ? null : new ProviderError(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    private static ProviderError? Read(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new ProviderError(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    /// <summary>One catch ladder for every operation: failures become caller-safe <see cref="PaymentException"/>s.</summary>
    private async Task<T> Run<T, TErr>(string op, Func<Task<T>> call, Func<TErr, ProviderError?> read) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            throw Map(op, (int)ex.StatusCode, read(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Map(op, (int)ex.StatusCode, null, ex, unreadable: true);
        }
        catch (ApiException ex)
        {
            throw Map(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Op}: no answer within {Timeout}; outcome unknown", op, ex.Timeout);
            throw new PaymentException(502, "PayPal did not answer in time; the outcome is unknown. Repeat the request to settle it.",
                "UNKNOWN_OUTCOME", fromProvider: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Op}: connection failed; outcome unknown", op);
            throw new PaymentException(502, "PayPal could not be reached; the outcome is unknown. Repeat the request to settle it.",
                "UNKNOWN_OUTCOME", fromProvider: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException, "PayPal {Op}: credentials missing or rejected", op);
            throw new PaymentException(502, "Could not authenticate with PayPal (the access-token request failed: wrong credentials or PayPal unreachable); nothing was sent.", "PROVIDER_AUTH");
        }
    }

    private PaymentException Map(string op, int status, ProviderError? e, Exception inner, bool unreadable = false)
    {
        _logger.LogWarning("PayPal {Op} failed: HTTP {Status} {Name} {Issue} debug_id={DebugId}", op, status, e?.Name, e?.Issue, e?.DebugId);
        var code = e?.Issue ?? e?.Name;
        if (unreadable)
        {
            return new PaymentException(502, "PayPal returned a response that could not be processed.", "UNREADABLE_RESPONSE",
                fromProvider: true, inner: inner);
        }
        var detail = e is null ? $"HTTP {status}" : $"{e.Name}{(e.Issue is null ? "" : "/" + e.Issue)}: {e.Message}";
        return status switch
        {
            400 or 404 or 409 or 422 => new PaymentException(422, $"PayPal refused the request ({op}): {detail}", code, e?.DebugId, true, inner),
            401 or 403 => new PaymentException(502, $"PayPal denied this application's access ({op}): {detail}", code, e?.DebugId, true, inner),
            429 => new PaymentException(503, "PayPal is rate limiting requests; try again shortly.", code, e?.DebugId, true, inner),
            _ => new PaymentException(502, $"PayPal failed to process the request ({op}): {detail}", code, e?.DebugId, true, inner)
        };
    }

    internal static decimal? Dec(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? Time(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static Money Money_(string amount, string currency) => new() { CurrencyCode = currency, Value = amount };

    private static AuthInfo ToAuth(string id, AuthorizationStatus? status, Money? amount, string? created, string? expires) =>
        new(id, status?.Value, Dec(amount?.Value), Time(created), Time(expires));

    private static CaptureInfo ToCapture(string id, CaptureStatus? status, Money? amount, SellerReceivableBreakdown? b) =>
        new(id, status?.Value, Dec(amount?.Value), Dec(b?.PaypalFee?.Value), Dec(b?.NetAmount?.Value));

    // ---------------------------------------------------------------- orders

    public async Task<string> CreateOrderAsync(string requestId, string referenceId, string invoiceId, string amount, string currency, CancellationToken ct)
    {
        var order = await Run<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", () => _client.Orders.CreateOrder(
            new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = referenceId,
                            InvoiceId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amount }
                        }
                    ]
                }
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);
        if (string.IsNullOrEmpty(order.Id))
            throw new PaymentException(502, "PayPal did not return an order id.", "UNREADABLE_RESPONSE", fromProvider: true);
        return order.Id;
    }

    public async Task<AuthInfo> AuthorizeAsync(string paypalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        CardRequest cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Number = card!.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = card.Name,
                BillingAddress = card.BillingAddress is null ? null : new PayPalServerSdk.Models.Address
                {
                    AddressLine1 = card.BillingAddress.AddressLine1,
                    AddressLine2 = card.BillingAddress.AddressLine2,
                    AdminArea2 = card.BillingAddress.City,
                    AdminArea1 = card.BillingAddress.State,
                    PostalCode = card.BillingAddress.PostalCode,
                    CountryCode = card.BillingAddress.CountryCode
                }
            };

        var response = await Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } }
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);

        if (response.Status == OrderStatus.PayerActionRequired)
        {
            throw new PaymentException(422,
                "PayPal requires the payer to approve this card payment in a browser (payer action required); this API does not support that flow.",
                "PAYER_ACTION_REQUIRED", fromProvider: false);
        }
        var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null)
            throw new PaymentException(422, $"PayPal did not authorize the payment (order status {response.Status?.Value ?? "unknown"}).", "NOT_AUTHORIZED");
        return ToAuth(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime);
    }

    private async Task<PayPalServerSdk.Models.Order> GetOrderAsync(string paypalOrderId, CancellationToken ct) =>
        await Run<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder",
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Read(x) : null);

    public async Task<AuthInfo?> FindAuthorizationAsync(string paypalOrderId, CancellationToken ct)
    {
        var order = await GetOrderAsync(paypalOrderId, ct);
        var a = order.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault(x => x.Id is not null);
        return a is null ? null : ToAuth(a.Id!, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<CaptureInfo?> FindCaptureAsync(string paypalOrderId, CancellationToken ct)
    {
        var order = await GetOrderAsync(paypalOrderId, ct);
        var c = order.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? [])
            .FirstOrDefault(x => x.Id is not null);
        return c is null ? null : ToCapture(c.Id!, c.Status, c.Amount, c.SellerReceivableBreakdown);
    }

    public async Task<RefundInfo?> FindRefundAsync(string paypalOrderId, string invoiceId, CancellationToken ct)
    {
        var order = await GetOrderAsync(paypalOrderId, ct);
        var r = order.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? [])
            .FirstOrDefault(x => x.Id is not null && x.InvoiceId == invoiceId);
        return r is null ? null : new RefundInfo(r.Id!, r.Status?.Value, Dec(r.Amount?.Value));
    }

    // -------------------------------------------------------------- payments

    public async Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Read(x) : null);
        return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, string amount, string currency, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
            () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = Money_(amount, currency) }
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);
        return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
            () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { FinalCapture = true }
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);
        if (c.Id is null)
            throw new PaymentException(502, "PayPal did not return a capture id.", "UNREADABLE_RESPONSE", fromProvider: true);
        return ToCapture(c.Id, c.Status, c.Amount, c.SellerReceivableBreakdown);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Read(x) : null);
        return ToCapture(c.Id ?? captureId, c.Status, c.Amount, c.SellerReceivableBreakdown);
    }

    public async Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, VoidPaymentError>("VoidPayment",
            () => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);
        return ToAuth(a?.Id ?? authorizationId, a?.Status ?? AuthorizationStatus.Voided, a?.Amount, a?.CreateTime, a?.ExpirationTime);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, string requestId, string invoiceId, string amount, string currency, CancellationToken ct)
    {
        var r = await Run<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment",
            () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = Money_(amount, currency), InvoiceId = invoiceId }
            }, NoRetry, ct), e => e.TryGetError(out var x) ? Read(x) : null);
        if (r.Id is null)
            throw new PaymentException(502, "PayPal did not return a refund id.", "UNREADABLE_RESPONSE", fromProvider: true);
        return new RefundInfo(r.Id, r.Status?.Value, Dec(r.Amount?.Value) ?? Dec(amount));
    }

    // ----------------------------------------------------------------- vault

    public async Task<VaultedCard> VaultCardAsync(string customerId, string requestId, CardInput card, CancellationToken ct)
    {
        var setup = await Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
            () => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = customerId },
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = card.BillingAddress is null ? null : new PayPalServerSdk.Models.Address
                            {
                                AddressLine1 = card.BillingAddress.AddressLine1,
                                AddressLine2 = card.BillingAddress.AddressLine2,
                                AdminArea2 = card.BillingAddress.City,
                                AdminArea1 = card.BillingAddress.State,
                                PostalCode = card.BillingAddress.PostalCode,
                                CountryCode = card.BillingAddress.CountryCode
                            }
                        }
                    }
                }
            }, NoRetry, ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Read(x) : null);

        if (setup.Id is null)
            throw new PaymentException(502, "PayPal did not return a setup token.", "UNREADABLE_RESPONSE", fromProvider: true);
        if (setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new PaymentException(422,
                "PayPal requires the payer to approve saving this card in a browser (payer action required); this API does not support that flow.",
                "PAYER_ACTION_REQUIRED");

        var token = await Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
            () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = "eshop-pt-" + setup.Id,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, NoRetry, ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Read(x) : null);

        if (token.Id is null)
            throw new PaymentException(502, "PayPal did not return a payment token.", "UNREADABLE_RESPONSE", fromProvider: true);
        var c = token.PaymentSource?.Card;
        return new VaultedCard(token.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry);
    }

    public async Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: ct);
                return true;
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Read(x) : null);
        }
        catch (PaymentException ex) when (ex.FromProvider && ex.Code is "INVALID_RESOURCE_ID" or "RESOURCE_NOT_FOUND")
        {
            // already gone at PayPal: the delete converged
        }
    }

    // --------------------------------------------------- transaction search

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        const string Fmt = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        var r = await Run<SearchResponse, RawError>("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(
            new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString(Fmt, CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString(Fmt, CultureInfo.InvariantCulture),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                PageSize = 100,
                Page = page
            }, cancellationToken: ct), _ => null);

        var items = (r.TransactionDetails ?? [])
            .Select(d => d.TransactionInfo)
            .Where(t => t?.TransactionId is not null)
            .Select(t => new TransactionInfo(t!.TransactionId!, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus, t.InvoiceId,
                Dec(t.TransactionAmount?.Value), t.TransactionAmount?.CurrencyCode, Dec(t.FeeAmount?.Value), Time(t.TransactionInitiationDate)))
            .ToList();
        return new TransactionPage(items, r.Page ?? page, r.TotalPages ?? 1);
    }
}
