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

public sealed class PayPalServerSdkGateway : IPayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(20);
    private const int MaxReconciliationPages = 500;
    private const int ReconciliationPageSize = 500;
    private const int MaxReconciliationChunks = 240;

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalServerSdkGateway> _logger;

    public PayPalServerSdkGateway(PayPalServerSdkClient client, ILogger<PayPalServerSdkGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<PayPalOrderCreatedResult> CreateOrderAsync(
        decimal amount,
        string currency,
        string description,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new PayPalServerSdk.Requests.Orders.CreateOrderRequest
        {
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown
                        {
                            CurrencyCode = currency,
                            Value = FormatMoney(amount)
                        },
                        Description = description,
                        CustomId = customId,
                        InvoiceId = invoiceId
                    }
                ]
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        Order response;
        try
        {
            response = await Bounded("CreateOrder", token => _client.Orders.CreateOrder(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<CreateOrderError> ex)
        {
            throw ProviderRejected("CreateOrder", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("CreateOrder", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                response = await Bounded("CreateOrder", token => _client.Orders.CreateOrder(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (ApiException<CreateOrderError> retryEx)
            {
                throw ProviderRejected("CreateOrder", retryEx, retryEx.Error.TryGetError(out var error) ? error : null, retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                throw ProviderRejected("CreateOrder", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                throw UnknownOutcome("CreateOrder", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("CreateOrder", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("CreateOrder", ex);
        }

        var status = response.Status?.Value ?? "UNKNOWN";
        return new PayPalOrderCreatedResult(response.Id ?? string.Empty, status, IsBrowserChallenge(response.Status, response.Links));
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardDetails? card,
        string? vaultTokenId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        CardRequest cardRequest;
        if (!string.IsNullOrWhiteSpace(vaultTokenId))
        {
            cardRequest = new CardRequest { VaultId = vaultTokenId };
        }
        else if (card is not null)
        {
            cardRequest = new CardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = MapAddress(card.BillingAddress)
            };
        }
        else
        {
            throw new PayPalGatewayException("No card details or saved-card token were supplied.", "AuthorizeOrder", PayPalFailureKind.ProviderRejected);
        }

        var request = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource
                {
                    Card = cardRequest
                }
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        OrderAuthorizeResponse response;
        try
        {
            response = await Bounded("AuthorizeOrder", token => _client.Orders.AuthorizeOrder(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            throw ProviderRejected("AuthorizeOrder", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("AuthorizeOrder", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            var settled = await TrySettleAuthorizationAsync(payPalOrderId, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            try
            {
                response = await Bounded("AuthorizeOrder", token => _client.Orders.AuthorizeOrder(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (ApiException<AuthorizeOrderError> retryEx)
            {
                throw ProviderRejected("AuthorizeOrder", retryEx, retryEx.Error.TryGetError(out var error) ? error : null, retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                throw ProviderRejected("AuthorizeOrder", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                throw UnknownOutcome("AuthorizeOrder", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("AuthorizeOrder", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("AuthorizeOrder", ex);
        }

        if (IsBrowserChallenge(response.Status, response.Links))
        {
            return new PayPalAuthorizationResult(response.Id ?? payPalOrderId, string.Empty, "PAYER_ACTION_REQUIRED", null, amount, currency, true);
        }

        var authorization = FindAuthorization(response);
        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PayPalGatewayException("PayPal did not return an authorization id for the order.", "AuthorizeOrder", PayPalFailureKind.ProviderRejected);
        }

        return new PayPalAuthorizationResult(
            response.Id ?? payPalOrderId,
            authorization.Id,
            authorization.Status?.Value ?? "UNKNOWN",
            ParseDateTime(authorization.ExpirationTime),
            ParseMoney(authorization.Amount?.Value),
            authorization.Amount?.CurrencyCode ?? currency,
            false);
    }

    public async Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded("GetOrder", token => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: token), cancellationToken);
            return MapOrderSnapshot(response);
        }
        catch (ApiException<GetOrderError> ex)
        {
            throw ProviderRejected("GetOrder", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("GetOrder", ex, null, null);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("GetOrder", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("GetOrder", ex);
        }
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded("GetAuthorizedPayment", token => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token), cancellationToken);
            return MapAuthorization(response, authorizationId);
        }
        catch (ApiException<GetAuthorizedPaymentError> ex)
        {
            throw ProviderRejected("GetAuthorizedPayment", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetNoContent(out var noContent) ? noContent : ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("GetAuthorizedPayment", ex, null, null);
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("GetAuthorizedPayment", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("GetAuthorizedPayment", ex);
        }
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            Body = new CaptureRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount)
                },
                InvoiceId = invoiceId,
                FinalCapture = true
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        CapturedPayment response;
        try
        {
            response = await Bounded("CaptureAuthorizedPayment", token => _client.Payments.CaptureAuthorizedPayment(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            throw ProviderRejected("CaptureAuthorizedPayment", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetNoContent(out var noContent) ? noContent : ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("CaptureAuthorizedPayment", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            var settled = await TrySettleCaptureAsync(payPalOrderId, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            try
            {
                response = await Bounded("CaptureAuthorizedPayment", token => _client.Payments.CaptureAuthorizedPayment(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> retryEx)
            {
                throw ProviderRejected("CaptureAuthorizedPayment", retryEx, retryEx.Error.TryGetError(out var error) ? error : null, retryEx.Error.TryGetNoContent(out var noContent) ? noContent : retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                throw ProviderRejected("CaptureAuthorizedPayment", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                throw UnknownOutcome("CaptureAuthorizedPayment", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("CaptureAuthorizedPayment", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("CaptureAuthorizedPayment", ex);
        }

        var result = MapCapture(response, amount, currency);
        if ((result.PayPalFee is null || result.NetAmount is null) && !string.IsNullOrWhiteSpace(payPalOrderId))
        {
            var enriched = await TrySettleCaptureAsync(payPalOrderId, cancellationToken);
            if (enriched is not null)
            {
                return enriched with { CaptureId = string.IsNullOrWhiteSpace(result.CaptureId) ? enriched.CaptureId : result.CaptureId };
            }
        }

        if (string.IsNullOrWhiteSpace(result.CaptureId))
        {
            throw new PayPalGatewayException("PayPal did not return a capture id.", "CaptureAuthorizedPayment", PayPalFailureKind.ProviderRejected);
        }

        return result;
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            Body = new ReauthorizeRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount)
                }
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        PaymentAuthorization response;
        try
        {
            response = await Bounded("ReauthorizePayment", token => _client.Payments.ReauthorizePayment(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            throw ProviderRejected("ReauthorizePayment", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetNoContent(out var noContent) ? noContent : ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("ReauthorizePayment", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                response = await Bounded("ReauthorizePayment", token => _client.Payments.ReauthorizePayment(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (Exception retryEx)
            {
                var settled = await TryGetAuthorizationSafeAsync(authorizationId, cancellationToken);
                if (settled is not null)
                {
                    return settled;
                }

                throw UnknownOutcome("ReauthorizePayment", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("ReauthorizePayment", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("ReauthorizePayment", ex);
        }

        return MapAuthorization(response, authorizationId);
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        PaymentAuthorization response;
        try
        {
            response = await Bounded("VoidPayment", token => _client.Payments.VoidPayment(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<VoidPaymentError> ex)
        {
            var settled = await TryGetAuthorizationSafeAsync(authorizationId, cancellationToken);
            if (settled is not null && string.Equals(settled.Status, AuthorizationStatus.Voided.Value, StringComparison.OrdinalIgnoreCase))
            {
                return settled;
            }

            throw ProviderRejected("VoidPayment", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetNoContent(out var noContent) ? noContent : ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("VoidPayment", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            var settled = await TryGetAuthorizationSafeAsync(authorizationId, cancellationToken);
            if (settled is not null && string.Equals(settled.Status, AuthorizationStatus.Voided.Value, StringComparison.OrdinalIgnoreCase))
            {
                return settled;
            }

            try
            {
                response = await Bounded("VoidPayment", token => _client.Payments.VoidPayment(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (Exception retryEx)
            {
                settled = await TryGetAuthorizationSafeAsync(authorizationId, cancellationToken);
                if (settled is not null && string.Equals(settled.Status, AuthorizationStatus.Voided.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return settled;
                }

                throw UnknownOutcome("VoidPayment", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("VoidPayment", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("VoidPayment", ex);
        }

        return MapAuthorization(response, authorizationId);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string payPalOrderId,
        string captureId,
        decimal amount,
        string currency,
        string customId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            Body = new RefundRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount)
                },
                CustomId = customId
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        Refund response;
        try
        {
            response = await Bounded("RefundCapturedPayment", token => _client.Payments.RefundCapturedPayment(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            throw ProviderRejected("RefundCapturedPayment", ex, ex.Error.TryGetError(out var error) ? error : null, ex.Error.TryGetNoContent(out var noContent) ? noContent : ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejected("RefundCapturedPayment", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            var settled = await TrySettleRefundAsync(payPalOrderId, customId, amount, currency, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            try
            {
                response = await Bounded("RefundCapturedPayment", token => _client.Payments.RefundCapturedPayment(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (ApiException<RefundCapturedPaymentError> retryEx)
            {
                throw ProviderRejected("RefundCapturedPayment", retryEx, retryEx.Error.TryGetError(out var error) ? error : null, retryEx.Error.TryGetNoContent(out var noContent) ? noContent : retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                throw ProviderRejected("RefundCapturedPayment", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                settled = await TrySettleRefundAsync(payPalOrderId, customId, amount, currency, cancellationToken);
                if (settled is not null)
                {
                    return settled;
                }

                throw UnknownOutcome("RefundCapturedPayment", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejected("RefundCapturedPayment", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("RefundCapturedPayment", ex);
        }

        return MapRefund(response, amount, currency);
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string customerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new CreatePaymentTokenRequest
        {
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = MapAddress(card.BillingAddress)
                    }
                }
            },
            PayPalRequestId = requestId
        };

        PaymentTokenResponse response;
        try
        {
            response = await Bounded("CreatePaymentToken", token => _client.Vault.CreatePaymentToken(request, cancellationToken: token), cancellationToken);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw ProviderRejectedVault("CreatePaymentToken", ex, ex.Error.TryGetErrorPaymentMethodTokens(out var error) ? error : null, ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw ProviderRejectedVault("CreatePaymentToken", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                response = await Bounded("CreatePaymentToken", token => _client.Vault.CreatePaymentToken(request, cancellationToken: token), cancellationToken, SettlementBudget);
            }
            catch (ApiException<CreatePaymentTokenError> retryEx)
            {
                throw ProviderRejectedVault("CreatePaymentToken", retryEx, retryEx.Error.TryGetErrorPaymentMethodTokens(out var error) ? error : null, retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                throw ProviderRejectedVault("CreatePaymentToken", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                throw UnknownOutcome("CreatePaymentToken", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejectedVault("CreatePaymentToken", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("CreatePaymentToken", ex);
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PayPalGatewayException("PayPal did not return a payment token id.", "CreatePaymentToken", PayPalFailureKind.ProviderRejected);
        }

        var responseCard = response.PaymentSource?.Card;
        return new PayPalPaymentTokenResult(
            response.Id,
            responseCard?.LastDigits ?? Last4(card.Number),
            responseCard?.Brand?.Value,
            responseCard?.Expiry ?? card.Expiry,
            responseCard?.Name ?? card.Name);
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        var request = new DeletePaymentTokenRequest { Id = tokenId };
        try
        {
            await Bounded("DeletePaymentToken", async token =>
            {
                await _client.Vault.DeletePaymentToken(request, cancellationToken: token);
                return true;
            }, cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw ProviderRejectedVault("DeletePaymentToken", ex, ex.Error.TryGetErrorPaymentMethodTokens(out var error) ? error : null, ex.Error.TryGetRawError(out var raw) ? raw : null);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw ProviderRejectedVault("DeletePaymentToken", ex, null, null);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                await Bounded("DeletePaymentToken", async token =>
                {
                    await _client.Vault.DeletePaymentToken(request, cancellationToken: token);
                    return true;
                }, cancellationToken, SettlementBudget);
            }
            catch (ApiException<DeletePaymentTokenError> retryEx)
            {
                if (retryEx.StatusCode == HttpStatusCode.NotFound)
                {
                    return;
                }

                throw ProviderRejectedVault("DeletePaymentToken", retryEx, retryEx.Error.TryGetErrorPaymentMethodTokens(out var error) ? error : null, retryEx.Error.TryGetRawError(out var raw) ? raw : null);
            }
            catch (ApiException retryEx)
            {
                if (retryEx.StatusCode == HttpStatusCode.NotFound)
                {
                    return;
                }

                throw ProviderRejectedVault("DeletePaymentToken", retryEx, null, null);
            }
            catch (Exception retryEx)
            {
                throw UnknownOutcome("DeletePaymentToken", ex, retryEx);
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw ProviderRejectedVault("DeletePaymentToken", ex, null, null);
        }
        catch (AuthSchemeException ex)
        {
            throw AuthenticationFailure("DeletePaymentToken", ex);
        }
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int totalItems = 0;
        int totalPages = 0;
        int pagesFetched = 0;
        int chunks = 0;
        bool truncated = false;
        string? truncationReason = null;

        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        var current = start;

        while (current <= end)
        {
            if (++chunks > MaxReconciliationChunks)
            {
                truncated = true;
                truncationReason = $"date range exceeds {MaxReconciliationChunks} 31-day chunks";
                break;
            }

            var chunkEnd = current.AddDays(30);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            var page = 1;
            int chunkTotalItems = 0;
            int chunkTotalPages = 0;
            while (true)
            {
                if (pagesFetched >= MaxReconciliationPages)
                {
                    truncated = true;
                    truncationReason = $"PayPal transaction search exceeded the {MaxReconciliationPages}-page safety cap";
                    break;
                }

                var request = new SearchTransactionsRequest
                {
                    StartDate = FormatRfc3339(current),
                    EndDate = FormatRfc3339(chunkEnd),
                    Page = page,
                    PageSize = ReconciliationPageSize,
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "Y"
                };

                SearchResponse response;
                try
                {
                    response = await Bounded("SearchTransactions", token => _client.TransactionSearch.SearchTransactions(request, cancellationToken: token), cancellationToken);
                }
                catch (ApiException<RawError> ex)
                {
                    throw ProviderRejected("SearchTransactions", ex, null, ex.Error);
                }
                catch (ApiException ex) when (ex is not ResponseDeserializationException)
                {
                    throw ProviderRejected("SearchTransactions", ex, null, null);
                }
                catch (ResponseDeserializationException ex)
                {
                    throw ProviderRejected("SearchTransactions", ex, null, null);
                }
                catch (AuthSchemeException ex)
                {
                    throw AuthenticationFailure("SearchTransactions", ex);
                }

                pagesFetched++;
                if (page == 1)
                {
                    chunkTotalItems = response.TotalItems ?? 0;
                    chunkTotalPages = response.TotalPages ?? 0;
                }

                var details = response.TransactionDetails ?? [];
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    var key = string.Join("|",
                        info.TransactionId ?? string.Empty,
                        info.TransactionEventCode ?? string.Empty,
                        info.TransactionInitiationDate ?? string.Empty,
                        info.TransactionAmount?.Value ?? string.Empty);
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    transactions.Add(new PayPalTransaction(
                        info.TransactionId,
                        info.PaypalReferenceId,
                        info.PaypalReferenceIdType?.Value,
                        info.TransactionEventCode,
                        info.TransactionStatus,
                        ParseDateTime(info.TransactionInitiationDate),
                        ParseMoney(info.TransactionAmount?.Value),
                        info.TransactionAmount?.CurrencyCode,
                        ParseMoney(info.FeeAmount?.Value),
                        info.InvoiceId,
                        info.CustomField));
                }

                if (truncated)
                {
                    break;
                }

                var totalPagesForChunk = response.TotalPages ?? 0;
                if (totalPagesForChunk > 0)
                {
                    if (page >= totalPagesForChunk)
                    {
                        break;
                    }
                }
                else if (details.Count < ReconciliationPageSize)
                {
                    break;
                }

                page++;
            }

            totalItems += chunkTotalItems;
            totalPages += chunkTotalPages;

            if (truncated)
            {
                break;
            }

            if (chunkEnd >= end)
            {
                break;
            }

            current = chunkEnd.AddSeconds(1);
        }

        return new PayPalTransactionSearchResult(transactions, totalItems, totalPages, pagesFetched, truncated, truncationReason);
    }

    private async Task<T> Bounded<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken,
        TimeSpan? budget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(budget ?? CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "PayPal {Operation} exceeded the call budget", operation);
            throw new PayPalGatewayException(
                $"PayPal {operation} did not complete within the call timeout.",
                operation,
                PayPalFailureKind.Timeout,
                outcomeUnknown: true,
                innerException: ex);
        }
    }

    private async Task<PayPalAuthorizationResult?> TrySettleAuthorizationAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await GetOrderAsync(payPalOrderId, cancellationToken);
            var authorization = snapshot.Authorizations.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.AuthorizationId));
            if (authorization is not null)
            {
                return new PayPalAuthorizationResult(
                    snapshot.PayPalOrderId,
                    authorization.AuthorizationId,
                    authorization.Status,
                    authorization.ExpiresAt,
                    authorization.Amount,
                    authorization.Currency,
                    false);
            }

            if (string.Equals(snapshot.Status, OrderStatus.PayerActionRequired.Value, StringComparison.OrdinalIgnoreCase))
            {
                return new PayPalAuthorizationResult(snapshot.PayPalOrderId, string.Empty, "PAYER_ACTION_REQUIRED", null, null, null, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PayPal AuthorizeOrder settlement read failed for order {PayPalOrderId}", payPalOrderId);
        }

        return null;
    }

    private async Task<PayPalCaptureResult?> TrySettleCaptureAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            return null;
        }

        try
        {
            var snapshot = await GetOrderAsync(payPalOrderId, cancellationToken);
            var capture = snapshot.Captures.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.CaptureId));
            if (capture is not null)
            {
                return new PayPalCaptureResult(
                    capture.CaptureId,
                    capture.Status,
                    capture.Amount,
                    capture.Currency,
                    capture.PayPalFee,
                    capture.NetAmount);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PayPal CaptureAuthorizedPayment settlement read failed for order {PayPalOrderId}", payPalOrderId);
        }

        return null;
    }

    private async Task<PayPalRefundResult?> TrySettleRefundAsync(
        string payPalOrderId,
        string customId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            return null;
        }

        try
        {
            var snapshot = await GetOrderAsync(payPalOrderId, cancellationToken);
            var refund = snapshot.Refunds.FirstOrDefault(r =>
                string.Equals(r.CustomId, customId, StringComparison.Ordinal) &&
                r.Amount == amount);
            if (refund is not null)
            {
                return new PayPalRefundResult(
                    refund.RefundId,
                    refund.Status,
                    refund.Amount,
                    refund.Currency,
                    null,
                    null,
                    null);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PayPal RefundCapturedPayment settlement read failed for order {PayPalOrderId}", payPalOrderId);
        }

        return null;
    }

    private async Task<PayPalAuthorizationResult?> TryGetAuthorizationSafeAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await GetAuthorizationAsync(authorizationId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PayPal GetAuthorizedPayment settlement read failed for authorization {AuthorizationId}", authorizationId);
            return null;
        }
    }

    private PayPalGatewayException ProviderRejected<TError>(string operation, ApiException<TError> ex, Error? error, RawError? raw)
    {
        var name = error?.Name;
        var message = error?.Message;
        var debugId = error?.DebugId;
        if (error is null && raw is not null)
        {
            var parsed = TryParseRawError(raw);
            name = parsed?.Name;
            message = parsed?.Message;
            debugId = parsed?.DebugId;
            if (string.IsNullOrWhiteSpace(message))
            {
                message = SafeRawBody(raw);
            }
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = "The payment provider rejected the request.";
        }

        var details = FormatDetails(error?.Details);
        if (!string.IsNullOrWhiteSpace(details))
        {
            message = $"{message} [{details}]";
        }

        _logger.LogWarning(
            "PayPal {Operation} rejected with HTTP {StatusCode}, error {ProviderError}, debug_id {DebugId}: {ProviderMessage}",
            operation,
            (int)ex.StatusCode,
            name ?? "unknown",
            debugId ?? "none",
            message);

        return new PayPalGatewayException(
            $"PayPal rejected {operation}: {message ?? "unknown error"}",
            operation,
            PayPalFailureKind.ProviderRejected,
            (int)ex.StatusCode,
            name,
            debugId,
            false,
            ex);
    }

    private PayPalGatewayException ProviderRejected(string operation, ApiException ex, Error? error, RawError? raw)
    {
        string? name = error?.Name;
        string? message = error?.Message;
        string? debugId = error?.DebugId;
        if (error is null && raw is not null)
        {
            var parsed = TryParseRawError(raw);
            name = parsed?.Name;
            message = parsed?.Message;
            debugId = parsed?.DebugId;
            if (string.IsNullOrWhiteSpace(message))
            {
                message = SafeRawBody(raw);
            }
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = "The payment provider rejected the request.";
        }

        var details = FormatDetails(error?.Details);
        if (!string.IsNullOrWhiteSpace(details))
        {
            message = $"{message} [{details}]";
        }

        _logger.LogWarning(
            "PayPal {Operation} rejected with HTTP {StatusCode}, error {ProviderError}, debug_id {DebugId}: {ProviderMessage}",
            operation,
            (int)ex.StatusCode,
            name ?? "unknown",
            debugId ?? "none",
            message);

        return new PayPalGatewayException(
            $"PayPal rejected {operation}: {message}",
            operation,
            PayPalFailureKind.ProviderRejected,
            (int)ex.StatusCode,
            name,
            debugId,
            false,
            ex);
    }

    private PayPalGatewayException ProviderRejectedVault(string operation, ApiException ex, ErrorPaymentMethodTokens? error, RawError? raw)
    {
        var name = error?.Name;
        var message = error?.Message;
        var debugId = error?.DebugId;
        if (error is null && raw is not null)
        {
            var parsed = TryParseRawError(raw);
            name = parsed?.Name;
            message = parsed?.Message;
            debugId = parsed?.DebugId;
            if (string.IsNullOrWhiteSpace(message))
            {
                message = SafeRawBody(raw);
            }
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = "The payment provider rejected the request.";
        }

        var details = FormatDetails(error?.Details);
        if (!string.IsNullOrWhiteSpace(details))
        {
            message = $"{message} [{details}]";
        }

        _logger.LogWarning(
            "PayPal {Operation} rejected with HTTP {StatusCode}, error {ProviderError}, debug_id {DebugId}: {ProviderMessage}",
            operation,
            (int)ex.StatusCode,
            name ?? "unknown",
            debugId ?? "none",
            message);

        return new PayPalGatewayException(
            $"PayPal rejected {operation}: {message}",
            operation,
            PayPalFailureKind.ProviderRejected,
            (int)ex.StatusCode,
            name,
            debugId,
            false,
            ex);
    }

    private static string? FormatDetails(IReadOnlyList<ErrorDetails>? details)
    {
        if (details is null || details.Count == 0)
        {
            return null;
        }

        return string.Join("; ", details.Select(detail =>
            string.IsNullOrWhiteSpace(detail.Description) ? detail.Issue : $"{detail.Issue}: {detail.Description}"));
    }

    private static string? FormatDetails(IReadOnlyList<ErrorDetailsPaymentMethodTokens>? details)
    {
        if (details is null || details.Count == 0)
        {
            return null;
        }

        return string.Join("; ", details.Select(detail =>
            string.IsNullOrWhiteSpace(detail.Description) ? detail.Issue : $"{detail.Issue}: {detail.Description}"));
    }

    private PayPalGatewayException AuthenticationFailure(string operation, AuthSchemeException ex)
    {
        _logger.LogError(ex, "PayPal {Operation} authentication failed", operation);
        return new PayPalGatewayException(
            "PayPal authentication failed; check the configured PayPal credentials.",
            operation,
            PayPalFailureKind.Authentication,
            innerException: ex);
    }

    private PayPalGatewayException UnknownOutcome(string operation, Exception original, Exception? retry)
    {
        _logger.LogError(original, "PayPal {Operation} outcome could not be confirmed", operation);
        return new PayPalGatewayException(
            $"PayPal {operation} outcome could not be confirmed; retry the operation to reconcile it.",
            operation,
            PayPalFailureKind.UnknownOutcome,
            outcomeUnknown: true,
            innerException: retry ?? original);
    }

    private static Error? TryParseRawError(RawError raw)
    {
        try
        {
            return raw.ReadAsJson<Error>();
        }
        catch
        {
            return null;
        }
    }

    private static string SafeRawBody(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return $"HTTP {(int)raw.StatusCode}";
            }

            return text.Length <= 300 ? text : text[..300];
        }
        catch
        {
            return $"HTTP {(int)raw.StatusCode}";
        }
    }

    private static PayPalOrderSnapshot MapOrderSnapshot(Order order)
    {
        var authorizations = new List<PayPalAuthorizationSnapshot>();
        var captures = new List<PayPalCaptureSnapshot>();
        var refunds = new List<PayPalRefundSnapshot>();

        foreach (var unit in order.PurchaseUnits ?? [])
        {
            var payments = unit.Payments;
            if (payments is null)
            {
                continue;
            }

            foreach (var authorization in payments.Authorizations ?? [])
            {
                if (string.IsNullOrWhiteSpace(authorization.Id))
                {
                    continue;
                }

                authorizations.Add(new PayPalAuthorizationSnapshot(
                    authorization.Id,
                    authorization.Status?.Value ?? "UNKNOWN",
                    ParseDateTime(authorization.ExpirationTime),
                    ParseMoney(authorization.Amount?.Value),
                    authorization.Amount?.CurrencyCode));
            }

            foreach (var capture in payments.Captures ?? [])
            {
                if (string.IsNullOrWhiteSpace(capture.Id))
                {
                    continue;
                }

                captures.Add(new PayPalCaptureSnapshot(
                    capture.Id,
                    capture.Status?.Value ?? "UNKNOWN",
                    ParseMoney(capture.Amount?.Value) ?? 0m,
                    capture.Amount?.CurrencyCode ?? string.Empty,
                    ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
                    ParseMoney(capture.SellerReceivableBreakdown?.NetAmount?.Value),
                    capture.CustomId,
                    capture.InvoiceId));
            }

            foreach (var refund in payments.Refunds ?? [])
            {
                if (string.IsNullOrWhiteSpace(refund.Id))
                {
                    continue;
                }

                refunds.Add(new PayPalRefundSnapshot(
                    refund.Id,
                    refund.Status?.Value ?? "UNKNOWN",
                    ParseMoney(refund.Amount?.Value) ?? 0m,
                    refund.Amount?.CurrencyCode ?? string.Empty,
                    refund.CustomId,
                    refund.InvoiceId));
            }
        }

        return new PayPalOrderSnapshot(
            order.Id ?? string.Empty,
            order.Status?.Value,
            authorizations,
            captures,
            refunds);
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(OrderAuthorizeResponse response)
    {
        return response.PurchaseUnits?
            .SelectMany(unit => unit.Payments?.Authorizations ?? [])
            .FirstOrDefault(authorization => !string.IsNullOrWhiteSpace(authorization.Id));
    }

    private static PayPalAuthorizationResult MapAuthorization(PaymentAuthorization authorization, string fallbackAuthorizationId)
    {
        return new PayPalAuthorizationResult(
            null,
            authorization.Id ?? fallbackAuthorizationId,
            authorization.Status?.Value ?? "UNKNOWN",
            ParseDateTime(authorization.ExpirationTime),
            ParseMoney(authorization.Amount?.Value),
            authorization.Amount?.CurrencyCode,
            false);
    }

    private static PayPalCaptureResult MapCapture(CapturedPayment captured, decimal requestedAmount, string currency)
    {
        var breakdown = captured.SellerReceivableBreakdown;
        return new PayPalCaptureResult(
            captured.Id ?? string.Empty,
            captured.Status?.Value ?? "UNKNOWN",
            ParseMoney(captured.Amount?.Value) ?? requestedAmount,
            captured.Amount?.CurrencyCode ?? currency,
            ParseMoney(breakdown?.PaypalFee?.Value),
            ParseMoney(breakdown?.NetAmount?.Value));
    }

    private static PayPalRefundResult MapRefund(Refund refund, decimal requestedAmount, string currency)
    {
        var breakdown = refund.SellerPayableBreakdown;
        return new PayPalRefundResult(
            refund.Id ?? string.Empty,
            refund.Status?.Value ?? "UNKNOWN",
            ParseMoney(refund.Amount?.Value) ?? requestedAmount,
            refund.Amount?.CurrencyCode ?? currency,
            ParseMoney(breakdown?.PaypalFee?.Value),
            ParseMoney(breakdown?.NetAmount?.Value),
            ParseMoney(breakdown?.TotalRefundedAmount?.Value));
    }

    private static Address? MapAddress(PayPalAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        var countryCode = string.IsNullOrWhiteSpace(address.CountryCode)
            ? "US"
            : address.CountryCode.Trim().ToUpperInvariant();

        return new Address
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea1 = address.AdminArea1,
            AdminArea2 = address.AdminArea2,
            PostalCode = address.PostalCode,
            CountryCode = countryCode
        };
    }

    private static bool IsBrowserChallenge(OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        if (status == OrderStatus.PayerActionRequired)
        {
            return true;
        }

        return links?.Any(link => string.Equals(link.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static string FormatMoney(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    private static DateTimeOffset? ParseDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result
            : null;
    }

    private static string FormatRfc3339(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string? Last4(string number)
    {
        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }
}
