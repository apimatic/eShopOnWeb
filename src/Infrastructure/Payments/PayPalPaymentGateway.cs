using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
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

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// <see cref="IPaymentGateway"/> over the PayPal Server SDK (Orders v2, Payments v2, Payment Method Tokens v3,
/// Transaction Search v1). Every write carries a PayPal-Request-Id idempotency key; when a write's connection fails
/// after it may have reached PayPal, the outcome is settled here — by re-reading PayPal state or replaying with the
/// same key — before anything is reported to the caller.
/// </summary>
public sealed class PayPalPaymentGateway : IPaymentGateway
{
    private const string ReturnRepresentation = "return=representation";
    private static readonly TimeSpan MaxSearchWindow = TimeSpan.FromDays(31) - TimeSpan.FromSeconds(1);
    private const int SearchPageSize = 500;
    private const int MaxVaultPages = 10;
    private const int VaultPageSize = 5;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency!;

    // ================================================================ authorize

    public async Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new PurchaseUnitRequest
                {
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = command.Currency,
                        Value = CurrencyRules.Format(command.Amount, command.Currency),
                    },
                    InvoiceId = command.InvoiceId,
                    CustomId = command.CustomId,
                    Description = command.Description,
                }
            ],
            // No card attributes / verification / experience context: nothing in the request asks for a 3-D Secure
            // challenge or a browser round-trip.
            PaymentSource = new PaymentSource
            {
                Card = command.Card is not null
                    ? new CardRequest
                    {
                        Number = command.Card.Number,
                        Expiry = command.Card.Expiry,
                        SecurityCode = command.Card.SecurityCode,
                        Name = command.Card.Name,
                        BillingAddress = ToAddress(command.Card.BillingAddress),
                    }
                    : new CardRequest { VaultId = command.VaultTokenId },
            },
        };

        Order order;
        try
        {
            order = await CreateOrderAsync(body, command.RequestId, cancellationToken);
        }
        catch (UncertainOutcomeException first)
        {
            // CreateOrder may have landed. Replaying with the same PayPal-Request-Id returns the original order
            // instead of creating a second one.
            _logger.LogWarning(first, "PayPal CreateOrder outcome unknown ({Reason}); replaying with the same request id", first.Message);
            try
            {
                order = await CreateOrderAsync(body, command.RequestId, cancellationToken);
            }
            catch (UncertainOutcomeException second)
            {
                return Unknown(null, $"PayPal did not confirm whether the order was created ({second.Message}). Repeat the payment request to settle it.");
            }
        }

        return await CompleteAuthorizationAsync(order, order.PaymentSource?.Card, cancellationToken);
    }

    public async Task<AuthorizationResult> FindAuthorizationAsync(string providerOrderId, CancellationToken cancellationToken)
    {
        Order order;
        try
        {
            order = await GetOrderAsync(providerOrderId, cancellationToken);
        }
        catch (UncertainOutcomeException ex)
        {
            return Unknown(providerOrderId, $"PayPal could not be reached to settle the payment ({ex.Message}).");
        }
        return await CompleteAuthorizationAsync(order, order.PaymentSource?.Card, cancellationToken);
    }

    private async Task<AuthorizationResult> CompleteAuthorizationAsync(Order order, CardResponse? card, CancellationToken cancellationToken)
    {
        var orderId = order.Id ?? throw new PaymentProviderException("PayPal returned an order without an id.", PaymentProviderFailure.Unavailable);

        if (order.Status is not null && order.Status == OrderStatus.PayerActionRequired)
        {
            _logger.LogWarning("PayPal order {PayPalOrderId} requires payer action (browser approval) — not supported", orderId);
            return new AuthorizationResult(AuthorizationOutcome.PayerActionRequired, orderId, null, null, null, null, null, null,
                card?.Brand?.Value, card?.LastDigits, "PAYER_ACTION_REQUIRED");
        }

        var authorization = FirstAuthorization(order.PurchaseUnits);
        if (authorization is not null)
        {
            return ToResult(orderId, authorization, card);
        }

        if (order.Status is not null && (order.Status == OrderStatus.Created || order.Status == OrderStatus.Approved))
        {
            // The card did not authorize as part of creation: authorize the order explicitly.
            OrderAuthorizeResponse authorized;
            try
            {
                authorized = await AuthorizeOrderAsync(orderId, cancellationToken);
            }
            catch (UncertainOutcomeException first)
            {
                _logger.LogWarning(first, "PayPal AuthorizeOrder outcome unknown for {PayPalOrderId}; re-reading the order", orderId);
                try
                {
                    var reread = await GetOrderAsync(orderId, cancellationToken);
                    var found = FirstAuthorization(reread.PurchaseUnits);
                    if (found is not null) return ToResult(orderId, found, card);
                    authorized = await AuthorizeOrderAsync(orderId, cancellationToken); // same request id: a replay at worst
                }
                catch (UncertainOutcomeException second)
                {
                    return Unknown(orderId, $"PayPal did not confirm the authorization ({second.Message}). Repeat the payment request to settle it.");
                }
            }

            if (authorized.Status is not null && authorized.Status == OrderStatus.PayerActionRequired)
            {
                return new AuthorizationResult(AuthorizationOutcome.PayerActionRequired, orderId, null, null, null, null, null, null,
                    card?.Brand?.Value, card?.LastDigits, "PAYER_ACTION_REQUIRED");
            }
            var auth = FirstAuthorization(authorized.PurchaseUnits);
            if (auth is not null)
            {
                return ToResult(orderId, auth, card);
            }
        }

        if (order.Status is not null && order.Status == OrderStatus.Voided)
        {
            return new AuthorizationResult(AuthorizationOutcome.Declined, orderId, null, null, null, null, null, null,
                card?.Brand?.Value, card?.LastDigits, "PayPal voided the order.");
        }

        return Unknown(orderId, $"PayPal order {orderId} is {order.Status?.Value ?? "in an unknown state"} with no authorization.");
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();

    private static AuthorizationResult ToResult(string orderId, AuthorizationWithAdditionalData auth, CardResponse? card)
    {
        var status = auth.Status?.Value;
        var outcome = status switch
        {
            "CREATED" => AuthorizationOutcome.Authorized,
            "PENDING" => AuthorizationOutcome.Pending,
            "DENIED" or "VOIDED" => AuthorizationOutcome.Declined,
            _ => AuthorizationOutcome.Unknown,
        };
        var detail = auth.StatusDetails?.Reason?.Value;
        return new AuthorizationResult(outcome, orderId, auth.Id, status,
            CurrencyRules.TryParse(auth.Amount?.Value), auth.Amount?.CurrencyCode,
            ParseTime(auth.CreateTime), ParseTime(auth.ExpirationTime),
            card?.Brand?.Value, card?.LastDigits,
            outcome == AuthorizationOutcome.Declined ? $"PayPal authorization {auth.Id} is {status}{(detail is null ? "" : $" ({detail})")}." : detail);
    }

    private static AuthorizationResult Unknown(string? orderId, string detail) =>
        new(AuthorizationOutcome.Unknown, orderId, null, null, null, null, null, null, null, null, detail);

    private Task<Order> CreateOrderAsync(OrderRequest body, string requestId, CancellationToken ct) =>
        Send("CreateOrder", async t =>
        {
            try
            {
                return await _client.Orders.CreateOrder(new CreateOrderRequest
                {
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = ReturnRepresentation,
                }, cancellationToken: t);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                throw ex.Error.Match(onError: e => FromError("CreateOrder", ex, e), otherwise: _ => FromError("CreateOrder", ex, null));
            }
        }, ct);

    private Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string orderId, CancellationToken ct) =>
        Send("AuthorizeOrder", async t =>
        {
            try
            {
                return await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = orderId,
                    // Deterministic per PayPal order, so a settle-and-retry from a later request is a replay, not a second hold.
                    PayPalRequestId = $"authorize-{orderId}",
                    Prefer = ReturnRepresentation,
                }, cancellationToken: t);
            }
            catch (ApiException<AuthorizeOrderError> ex)
            {
                throw ex.Error.Match(onError: e => FromError("AuthorizeOrder", ex, e), otherwise: _ => FromError("AuthorizeOrder", ex, null));
            }
        }, ct);

    private Task<Order> GetOrderAsync(string orderId, CancellationToken ct) =>
        Send("GetOrder", async t =>
        {
            try
            {
                return await _client.Orders.GetOrder(new GetOrderRequest { Id = orderId }, cancellationToken: t);
            }
            catch (ApiException<GetOrderError> ex)
            {
                throw ex.Error.Match(onError: e => FromError("GetOrder", ex, e), otherwise: _ => FromError("GetOrder", ex, null));
            }
        }, ct);

    // ================================================================ authorization reads / renewals

    public Task<AuthorizationSnapshot> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken) =>
        Read(async ct => ToSnapshot(await GetAuthorizedPaymentAsync(authorizationId, ct)), cancellationToken);

    private Task<PaymentAuthorization> GetAuthorizedPaymentAsync(string authorizationId, CancellationToken ct) =>
        Send("GetAuthorizedPayment", async t =>
        {
            try
            {
                return await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t);
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("GetAuthorizedPayment", ex, e),
                    onNoContent: _ => FromError("GetAuthorizedPayment", ex, null),
                    otherwise: _ => FromError("GetAuthorizedPayment", ex, null));
            }
        }, ct);

    public async Task<AuthorizationSnapshot> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId,
        CancellationToken cancellationToken)
    {
        Task<PaymentAuthorization> Call() => Send("ReauthorizePayment", async t =>
        {
            try
            {
                return await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = ReturnRepresentation,
                    Body = new ReauthorizeRequest { Amount = ToMoney(amount, currency) },
                }, cancellationToken: t);
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("ReauthorizePayment", ex, e),
                    onNoContent: _ => FromError("ReauthorizePayment", ex, null),
                    otherwise: _ => FromError("ReauthorizePayment", ex, null));
            }
        }, cancellationToken);

        try
        {
            return ToSnapshot(await Call());
        }
        catch (UncertainOutcomeException first)
        {
            _logger.LogWarning(first, "PayPal ReauthorizePayment outcome unknown for {AuthorizationId}; replaying with the same request id", authorizationId);
            try
            {
                return ToSnapshot(await Call());
            }
            catch (UncertainOutcomeException second)
            {
                throw OutcomeUnknown("renewing the payment hold", second);
            }
        }
    }

    private static AuthorizationSnapshot ToSnapshot(PaymentAuthorization auth) =>
        new(auth.Id ?? throw new PaymentProviderException("PayPal returned an authorization without an id.", PaymentProviderFailure.Unavailable),
            auth.Status?.Value,
            CurrencyRules.TryParse(auth.Amount?.Value),
            ParseTime(auth.CreateTime),
            ParseTime(auth.ExpirationTime));

    // ================================================================ capture

    public async Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId,
        string requestId, string? providerOrderId, CancellationToken cancellationToken)
    {
        Task<CapturedPayment> Call() => Send("CaptureAuthorizedPayment", async t =>
        {
            try
            {
                return await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    // A minimal response omits seller_receivable_breakdown (fee / net).
                    Prefer = ReturnRepresentation,
                    Body = new CaptureRequest
                    {
                        Amount = ToMoney(amount, currency),
                        InvoiceId = invoiceId,
                        FinalCapture = true, // the default (false) would leave the hold open
                    },
                }, cancellationToken: t);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("CaptureAuthorizedPayment", ex, e),
                    onNoContent: _ => FromError("CaptureAuthorizedPayment", ex, null),
                    otherwise: _ => FromError("CaptureAuthorizedPayment", ex, null));
            }
        }, cancellationToken);

        CapturedPayment captured;
        try
        {
            captured = await Call();
        }
        catch (UncertainOutcomeException first)
        {
            _logger.LogWarning(first, "PayPal capture outcome unknown for authorization {AuthorizationId}; settling", authorizationId);
            CaptureResult? found = null;
            if (providerOrderId is not null)
            {
                try
                {
                    found = await FindCaptureCoreAsync(providerOrderId, cancellationToken);
                }
                catch (UncertainOutcomeException)
                {
                    // fall through to the replay
                }
            }
            if (found is not null) return found;
            try
            {
                captured = await Call(); // same PayPal-Request-Id: PayPal returns the original capture if there was one
            }
            catch (UncertainOutcomeException second)
            {
                throw OutcomeUnknown("capturing the payment", second);
            }
        }

        return await WithBreakdownAsync(ToCaptureResult(captured), cancellationToken);
    }

    public Task<CaptureResult?> FindCaptureAsync(string providerOrderId, CancellationToken cancellationToken) =>
        Read(ct => FindCaptureCoreAsync(providerOrderId, ct), cancellationToken);

    private async Task<CaptureResult?> FindCaptureCoreAsync(string providerOrderId, CancellationToken ct)
    {
        var order = await GetOrderAsync(providerOrderId, ct);
        var capture = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        if (capture?.Id is null) return null;
        var result = new CaptureResult(capture.Id, capture.Status?.Value, CurrencyRules.TryParse(capture.Amount?.Value), capture.Amount?.CurrencyCode,
            CurrencyRules.TryParse(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
            CurrencyRules.TryParse(capture.SellerReceivableBreakdown?.NetAmount?.Value));
        return await WithBreakdownAsync(result, ct);
    }

    /// <summary>Fetches fee/net from the capture itself when the response that produced it did not carry them.</summary>
    private async Task<CaptureResult> WithBreakdownAsync(CaptureResult result, CancellationToken ct)
    {
        if (result.ProviderFee is not null && result.NetAmount is not null) return result;
        try
        {
            var captured = await Send("GetCapturedPayment", async t =>
            {
                try
                {
                    return await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = result.CaptureId }, cancellationToken: t);
                }
                catch (ApiException<GetCapturedPaymentError> ex)
                {
                    throw ex.Error.Match(
                        onError: e => FromError("GetCapturedPayment", ex, e),
                        onNoContent: _ => FromError("GetCapturedPayment", ex, null),
                        otherwise: _ => FromError("GetCapturedPayment", ex, null));
                }
            }, ct);
            var refreshed = ToCaptureResult(captured);
            return refreshed with { Status = refreshed.Status ?? result.Status, Amount = refreshed.Amount ?? result.Amount };
        }
        catch (Exception ex) when (ex is UncertainOutcomeException or PaymentProviderException)
        {
            // The capture itself is settled; only the fee breakdown is missing for now.
            _logger.LogWarning(ex, "Could not read the fee breakdown of capture {CaptureId}", result.CaptureId);
            return result;
        }
    }

    private static CaptureResult ToCaptureResult(CapturedPayment captured) =>
        new(captured.Id ?? throw new PaymentProviderException("PayPal returned a capture without an id.", PaymentProviderFailure.Unavailable),
            captured.Status?.Value,
            CurrencyRules.TryParse(captured.Amount?.Value),
            captured.Amount?.CurrencyCode,
            CurrencyRules.TryParse(captured.SellerReceivableBreakdown?.PaypalFee?.Value),
            CurrencyRules.TryParse(captured.SellerReceivableBreakdown?.NetAmount?.Value));

    // ================================================================ void

    public async Task<AuthorizationSnapshot> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        Task<PaymentAuthorization> Call() => Send("VoidPayment", async t =>
        {
            try
            {
                return await _client.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = ReturnRepresentation,
                }, cancellationToken: t);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("VoidPayment", ex, e),
                    onNoContent: _ => FromError("VoidPayment", ex, null),
                    otherwise: _ => FromError("VoidPayment", ex, null));
            }
        }, cancellationToken);

        try
        {
            return ToSnapshot(await Call());
        }
        catch (UncertainOutcomeException first)
        {
            // Includes a 2xx whose body could not be read: look at the hold itself.
            _logger.LogWarning(first, "PayPal void outcome unknown for {AuthorizationId}; re-reading the authorization", authorizationId);
            try
            {
                var snapshot = ToSnapshot(await GetAuthorizedPaymentAsync(authorizationId, cancellationToken));
                if (snapshot.Status == "VOIDED") return snapshot;
                return ToSnapshot(await Call()); // same PayPal-Request-Id
            }
            catch (UncertainOutcomeException second)
            {
                throw OutcomeUnknown("releasing the payment hold", second);
            }
        }
    }

    // ================================================================ refunds

    public async Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId,
        string? providerOrderId, CancellationToken cancellationToken)
    {
        Task<Refund> Call() => Send("RefundCapturedPayment", async t =>
        {
            try
            {
                return await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = ReturnRepresentation,
                    // Always explicit: the amount the app reserved against the refundable balance.
                    Body = new RefundRequest { Amount = ToMoney(amount, currency), CustomId = customId },
                }, cancellationToken: t);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("RefundCapturedPayment", ex, e),
                    onNoContent: _ => FromError("RefundCapturedPayment", ex, null),
                    otherwise: _ => FromError("RefundCapturedPayment", ex, null));
            }
        }, cancellationToken);

        try
        {
            return ToRefundResult(await Call());
        }
        catch (UncertainOutcomeException first)
        {
            _logger.LogWarning(first, "PayPal refund outcome unknown for capture {CaptureId}; replaying with the same request id", captureId);
            try
            {
                return ToRefundResult(await Call()); // same PayPal-Request-Id: no second refund
            }
            catch (UncertainOutcomeException second)
            {
                if (providerOrderId is not null)
                {
                    try
                    {
                        var order = await GetOrderAsync(providerOrderId, cancellationToken);
                        var refund = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(r => r.CustomId == customId);
                        if (refund is not null) return ToRefundResult(refund);
                    }
                    catch (UncertainOutcomeException)
                    {
                        // still unknown
                    }
                }
                throw OutcomeUnknown("refunding the payment", second);
            }
        }
    }

    private static RefundResult ToRefundResult(Refund refund) =>
        new(refund.Id ?? throw new PaymentProviderException("PayPal returned a refund without an id.", PaymentProviderFailure.Unavailable),
            refund.Status?.Value,
            CurrencyRules.TryParse(refund.Amount?.Value));

    // ================================================================ vault (saved cards)

    public async Task<VaultedCard> VaultCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken cancellationToken)
    {
        var body = new PaymentTokenRequest
        {
            Customer = customerId is null ? null : new Customer { Id = customerId },
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    Name = card.Name,
                    BillingAddress = ToAddress(card.BillingAddress),
                },
            },
        };

        Task<PaymentTokenResponse> Call() => Send("CreatePaymentToken", async t =>
        {
            try
            {
                return await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId }, cancellationToken: t);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                throw ex.Error.Match(
                    onErrorPaymentMethodTokens: e => FromVaultError("CreatePaymentToken", ex, e),
                    otherwise: _ => FromVaultError("CreatePaymentToken", ex, null));
            }
        }, cancellationToken);

        PaymentTokenResponse token;
        try
        {
            token = await Call();
        }
        catch (UncertainOutcomeException first)
        {
            _logger.LogWarning(first, "PayPal CreatePaymentToken outcome unknown; replaying with the same request id");
            try
            {
                token = await Call();
            }
            catch (UncertainOutcomeException second)
            {
                throw OutcomeUnknown("saving the card", second);
            }
        }

        return ToVaultedCard(token) ?? throw new PaymentProviderException("PayPal returned a saved card without an id.", PaymentProviderFailure.Unavailable);
    }

    public Task<VaultedCard?> FindVaultedCardAsync(string customerId, string lastDigits, string expiry, IReadOnlySet<string> knownTokenIds,
        CancellationToken cancellationToken) =>
        Read(async ct =>
        {
            // The endpoint caps paging at 10 pages of 5 tokens.
            for (var page = 1; page <= MaxVaultPages; page++)
            {
                var response = await Send("ListCustomerPaymentTokens", async t =>
                {
                    try
                    {
                        return await _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                        {
                            CustomerId = customerId,
                            Page = page,
                            PageSize = VaultPageSize,
                            TotalRequired = true,
                        }, cancellationToken: t);
                    }
                    catch (ApiException<ListCustomerPaymentTokensError> ex)
                    {
                        throw ex.Error.Match(
                            onErrorPaymentMethodTokens: e => FromVaultError("ListCustomerPaymentTokens", ex, e),
                            otherwise: _ => FromVaultError("ListCustomerPaymentTokens", ex, null));
                    }
                }, ct);

                var match = response.PaymentTokens?
                    .Select(ToVaultedCard)
                    .FirstOrDefault(c => c is not null && !knownTokenIds.Contains(c.TokenId) && c.LastDigits == lastDigits && c.Expiry == expiry);
                if (match is not null) return match;
                if (response.PaymentTokens is null || response.PaymentTokens.Count < VaultPageSize
                    || (response.TotalPages is not null && page >= response.TotalPages)) break;
            }
            return null;
        }, cancellationToken);

    private static VaultedCard? ToVaultedCard(PaymentTokenResponse token)
    {
        if (token.Id is null) return null;
        var card = token.PaymentSource?.Card;
        return new VaultedCard(token.Id, token.Customer?.Id, card?.Brand?.Value, card?.LastDigits, card?.Expiry);
    }

    public async Task DeleteVaultedCardAsync(string tokenId, CancellationToken cancellationToken)
    {
        Task Call() => Send("DeletePaymentToken", async t =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t);
            }
            catch (ApiException<DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone: that is the outcome we want.
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                throw ex.Error.Match(
                    onErrorPaymentMethodTokens: e => FromVaultError("DeletePaymentToken", ex, e),
                    otherwise: _ => FromVaultError("DeletePaymentToken", ex, null));
            }
            return true;
        }, cancellationToken);

        try
        {
            await Call();
        }
        catch (UncertainOutcomeException first)
        {
            // No idempotency key on this operation: settle by looking the token up.
            _logger.LogWarning(first, "PayPal DeletePaymentToken outcome unknown for {TokenId}; re-reading the token", tokenId);
            try
            {
                if (await TokenExistsAsync(tokenId, cancellationToken))
                {
                    await Call(); // DELETE of the same token is safe to repeat
                }
            }
            catch (UncertainOutcomeException second)
            {
                throw OutcomeUnknown("removing the saved card", second);
            }
        }
    }

    private Task<bool> TokenExistsAsync(string tokenId, CancellationToken ct) =>
        Send("GetPaymentToken", async t =>
        {
            try
            {
                await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t);
                return true;
            }
            catch (ApiException<GetPaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
            catch (ApiException<GetPaymentTokenError> ex)
            {
                throw ex.Error.Match(
                    onErrorPaymentMethodTokens: e => FromVaultError("GetPaymentToken", ex, e),
                    otherwise: _ => FromVaultError("GetPaymentToken", ex, null));
            }
        }, ct);

    // ================================================================ transaction search

    public async Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_settings.ReportBudget);

        var transactions = new List<ProviderTransaction>();
        var pagesRead = 0;
        string? lastRefreshed = null;

        // The API accepts at most 31 days per request: walk the range window by window, page by page.
        for (var windowStart = from; windowStart < to; windowStart += MaxSearchWindow)
        {
            var windowEnd = windowStart + MaxSearchWindow < to ? windowStart + MaxSearchWindow : to;
            for (var page = 1; ; page++)
            {
                if (pagesRead >= _settings.MaxReportPages)
                {
                    return new TransactionSearchResult(transactions, false,
                        $"Stopped after {pagesRead} pages (limit {_settings.MaxReportPages}); results from {windowStart:u} onward may be missing. Narrow the range.",
                        pagesRead, lastRefreshed);
                }

                SearchResponse response;
                try
                {
                    response = await SearchPageAsync(windowStart, windowEnd, page, budget.Token);
                }
                catch (UncertainOutcomeException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    return new TransactionSearchResult(transactions, false,
                        $"PayPal stopped answering while reading page {page} of the window starting {windowStart:u} ({ex.Message}); the report is partial.",
                        pagesRead, lastRefreshed);
                }

                pagesRead++;
                lastRefreshed = response.LastRefreshedDatetime ?? lastRefreshed;
                var details = response.TransactionDetails ?? [];
                foreach (var info in details.Select(d => d.TransactionInfo))
                {
                    if (info?.TransactionId is not null) transactions.Add(ToTransaction(info));
                }

                var totalPages = response.TotalPages;
                var more = totalPages is not null ? page < totalPages : details.Count >= SearchPageSize;
                if (!more) break;
            }
        }

        return new TransactionSearchResult(transactions, true, null, pagesRead, lastRefreshed);
    }

    private Task<SearchResponse> SearchPageAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct) =>
        Send("SearchTransactions", async t =>
        {
            try
            {
                return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
                {
                    StartDate = start.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    EndDate = end.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    Page = page,
                    PageSize = SearchPageSize,
                    Fields = "transaction_info",
                    // "N": include non-balance-affecting records (authorizations, voids) as well.
                    BalanceAffectingRecordsOnly = "N",
                }, cancellationToken: t);
            }
            catch (ApiException<RawError> ex)
            {
                // Case B: no typed body. This path carries no card data, so the body may be logged.
                var raw = SafeRead(ex.Error);
                _logger.LogWarning("PayPal SearchTransactions returned {Status}: {Body}", (int)ex.StatusCode, raw);
                var status = (int)ex.StatusCode;
                throw new PaymentProviderException($"PayPal transaction search failed with HTTP {status}: {Truncate(raw, 500)}",
                    Classify(status), status, inner: ex);
            }
        }, ct);

    private static ProviderTransaction ToTransaction(TransactionInformation info) =>
        new(info.TransactionId!,
            info.TransactionEventCode,
            info.TransactionStatus,
            ParseTime(info.TransactionInitiationDate),
            CurrencyRules.TryParse(info.TransactionAmount?.Value),
            info.TransactionAmount?.CurrencyCode,
            CurrencyRules.TryParse(info.FeeAmount?.Value),
            info.InvoiceId,
            info.CustomField,
            info.PaypalReferenceId);

    // ================================================================ plumbing

    /// <summary>
    /// Runs one SDK call under the per-operation budget and turns every SDK failure into either a
    /// <see cref="PaymentProviderException"/> (the provider answered) or an <see cref="UncertainOutcomeException"/>
    /// (no usable answer — a write may still have landed). Typed provider errors are translated by the caller's own catch.
    /// </summary>
    private async Task<T> Send<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogWarning(ex, "PayPal {Operation} succeeded with HTTP {Status} but its body could not be read as {Type}",
                operation, (int)ex.StatusCode, ex.TargetType.Name);
            throw new UncertainOutcomeException($"PayPal's {operation} response could not be read", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "PayPal {Operation} failed with HTTP {Status} and an unreadable error body", operation, status);
            throw new PaymentProviderException($"PayPal refused the {operation} request (HTTP {status}).", Classify(status), status, inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} did not answer within {Timeout}", operation, ex.Timeout);
            throw new UncertainOutcomeException($"PayPal did not answer {operation} in time", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failed", operation);
            throw new UncertainOutcomeException($"the connection to PayPal failed during {operation}", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException ?? ex, "PayPal {Operation}: merchant credentials missing or rejected", operation);
            throw new PaymentProviderException("PayPal rejected the merchant credentials; check PayPal:ClientId and PayPal:ClientSecret.",
                PaymentProviderFailure.Unavailable, inner: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the {Budget} budget", operation, _settings.CallBudget);
            throw new UncertainOutcomeException($"PayPal did not complete {operation} within {_settings.CallBudget.TotalSeconds:0}s", ex);
        }
        catch (ApiException ex)
        {
            // Any typed error an operation's own catch did not translate.
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "PayPal {Operation} failed with HTTP {Status}", operation, status);
            throw new PaymentProviderException($"PayPal refused the {operation} request (HTTP {status}).", Classify(status), status, inner: ex);
        }
    }

    /// <summary>For reads: no answer means "unavailable" — a read changes nothing, so there is nothing to settle.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken);
        }
        catch (UncertainOutcomeException ex)
        {
            throw new PaymentProviderException($"PayPal could not be reached ({ex.Message}). Retry shortly.", PaymentProviderFailure.Unavailable, inner: ex);
        }
    }

    private PaymentProviderException FromError(string operation, ApiException ex, Error? body)
    {
        var status = (int)ex.StatusCode;
        // Issue codes and descriptions only — never the echoed field values, which can contain card data.
        var issues = body?.Details?.Select(d => d.Description is null ? d.Issue : $"{d.Issue}: {d.Description}").ToList() ?? new List<string>();
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
            operation, status, body?.Name ?? "-", body?.DebugId ?? "-", string.Join(", ", issues));
        var message = body is null
            ? $"PayPal refused the {operation} request (HTTP {status})."
            : $"{body.Message}{(issues.Count > 0 ? $" ({string.Join("; ", issues)})" : "")} [PayPal debug_id {body.DebugId}]";
        return new PaymentProviderException(message, Classify(status), status, body?.Name, body?.DebugId, issues, ex);
    }

    private PaymentProviderException FromVaultError(string operation, ApiException ex, ErrorPaymentMethodTokens? body)
    {
        var status = (int)ex.StatusCode;
        var issues = body?.Details?.Select(d => d.Description is null ? d.Issue : $"{d.Issue}: {d.Description}").ToList() ?? new List<string>();
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
            operation, status, body?.Name ?? "-", body?.DebugId ?? "-", string.Join(", ", issues));
        var message = body is null
            ? $"PayPal refused the {operation} request (HTTP {status})."
            : $"{body.Message}{(issues.Count > 0 ? $" ({string.Join("; ", issues)})" : "")} [PayPal debug_id {body.DebugId}]";
        return new PaymentProviderException(message, Classify(status), status, body?.Name, body?.DebugId, issues, ex);
    }

    /// <summary>401/403 (our credentials), 429 (our quota) and 5xx are not the caller's fault; other 4xx are refusals.</summary>
    private static PaymentProviderFailure Classify(int status) =>
        status is 401 or 403 or 408 or 429 || status >= 500 ? PaymentProviderFailure.Unavailable : PaymentProviderFailure.Rejected;

    private static PaymentProviderException OutcomeUnknown(string what, Exception inner) =>
        new($"The outcome of {what} is unknown: PayPal did not give a readable answer. Repeat the same request to settle it — it will not be applied twice.",
            PaymentProviderFailure.OutcomeUnknown, inner: inner);

    private static Money ToMoney(decimal amount, string currency) =>
        new() { CurrencyCode = currency, Value = CurrencyRules.Format(amount, currency) };

    private static PayPalServerSdk.Models.Address ToAddress(BillingAddress address) => new()
    {
        AddressLine1 = address.Line1,
        AddressLine2 = string.IsNullOrWhiteSpace(address.Line2) ? null : address.Line2,
        AdminArea2 = address.City,
        AdminArea1 = string.IsNullOrWhiteSpace(address.State) ? null : address.State,
        PostalCode = address.PostalCode,
        CountryCode = address.CountryCode,
    };

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    private static string SafeRead(RawError error)
    {
        try
        {
            return error.ReadAsString();
        }
        catch (Exception)
        {
            return "(unreadable body)";
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    /// <summary>No usable answer from PayPal: the call may or may not have taken effect.</summary>
    private sealed class UncertainOutcomeException : Exception
    {
        public UncertainOutcomeException(string message, Exception? inner) : base(message, inner) { }
    }
}
