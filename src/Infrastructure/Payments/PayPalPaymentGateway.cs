using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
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
using PayPalAuthorization = PayPalServerSdk.Models.PaymentAuthorization;
using PayPalCapturedPayment = PayPalServerSdk.Models.CapturedPayment;
using PayPalError = PayPalServerSdk.Models.Error;
using PayPalOrderModel = PayPalServerSdk.Models.Order;
using PayPalRefundModel = PayPalServerSdk.Models.Refund;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalPaymentGateway : IPaymentGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(PayPalServerSdkClient client, ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        int localOrderId,
        decimal amount,
        string currency,
        string? vaultId,
        CardDetailsInput? card,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var requestTail = requestId.Length > 12 ? requestId[^12..] : requestId;
            var body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown
                        {
                            CurrencyCode = currency,
                            Value = FormatAmount(amount)
                        },
                        CustomId = $"eshop-order-{localOrderId}",
                        InvoiceId = $"eshop-order-{localOrderId}-{requestTail}",
                        Description = $"eShop order {localOrderId}"
                    }
                ],
                PaymentSource = new PaymentSource
                {
                    Card = BuildCardRequest(vaultId, card)
                }
            };

            var response = await Bounded(
                ct => _client.Orders.CreateOrder(
                    new CreateOrderRequest
                    {
                        Body = body,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapOrder(response);
        }
        catch (ApiException<CreateOrderError> ex)
        {
            throw MapOrderError("CreateOrder", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("CreateOrder", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("CreateOrder", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("CreateOrder", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("CreateOrder", ex);
        }
    }

    public async Task<PayPalOrderResult> AuthorizeOrderAsync(
        string payPalOrderId,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Orders.AuthorizeOrder(
                    new AuthorizeOrderRequest
                    {
                        Id = payPalOrderId,
                        Body = new OrderAuthorizeRequest(),
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapAuthorizeResponse(response);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            throw MapOrderError("AuthorizeOrder", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("AuthorizeOrder", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("AuthorizeOrder", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("AuthorizeOrder", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("AuthorizeOrder", ex);
        }
    }

    public async Task<PayPalOrderResult> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Orders.GetOrder(
                    new GetOrderRequest { Id = payPalOrderId },
                    cancellationToken: ct),
                cancellationToken);
            return MapOrder(response);
        }
        catch (ApiException<GetOrderError> ex)
        {
            throw MapOrderError("GetOrder", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("GetOrder", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("GetOrder", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("GetOrder", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("GetOrder", ex);
        }
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.GetAuthorizedPayment(
                    new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                    cancellationToken: ct),
                cancellationToken);
            return MapAuthorization(response);
        }
        catch (ApiException<GetAuthorizedPaymentError> ex)
        {
            throw MapAuthorizationError("GetAuthorizedPayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("GetAuthorizedPayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("GetAuthorizedPayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("GetAuthorizedPayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("GetAuthorizedPayment", ex);
        }
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.ReauthorizePayment(
                    new ReauthorizePaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        Body = new ReauthorizeRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            }
                        },
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapAuthorization(response);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            throw MapAuthorizationError("ReauthorizePayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("ReauthorizePayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("ReauthorizePayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("ReauthorizePayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("ReauthorizePayment", ex);
        }
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.CaptureAuthorizedPayment(
                    new CaptureAuthorizedPaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        Body = new CaptureRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            },
                            FinalCapture = true
                        },
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapCapture(response);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            throw MapCaptureError("CaptureAuthorizedPayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("CaptureAuthorizedPayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("CaptureAuthorizedPayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("CaptureAuthorizedPayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("CaptureAuthorizedPayment", ex);
        }
    }

    public async Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.GetCapturedPayment(
                    new GetCapturedPaymentRequest { CaptureId = captureId },
                    cancellationToken: ct),
                cancellationToken);
            return MapCapture(response);
        }
        catch (ApiException<GetCapturedPaymentError> ex)
        {
            throw MapCaptureError("GetCapturedPayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("GetCapturedPayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("GetCapturedPayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("GetCapturedPayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("GetCapturedPayment", ex);
        }
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.VoidPayment(
                    new VoidPaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapAuthorization(response);
        }
        catch (ApiException<VoidPaymentError> ex)
        {
            throw MapAuthorizationError("VoidPayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("VoidPayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("VoidPayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("VoidPayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("VoidPayment", ex);
        }
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string customId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = captureId,
                        Body = new RefundRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            },
                            CustomId = customId
                        },
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapRefund(response);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            throw MapRefundError("RefundCapturedPayment", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("RefundCapturedPayment", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("RefundCapturedPayment", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("RefundCapturedPayment", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("RefundCapturedPayment", ex);
        }
    }

    public async Task<PayPalRefundResult> GetRefundAsync(string refundId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.Payments.GetRefund(
                    new GetRefundRequest { RefundId = refundId },
                    cancellationToken: ct),
                cancellationToken);
            return MapRefund(response);
        }
        catch (ApiException<GetRefundError> ex)
        {
            throw MapRefundError("GetRefund", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("GetRefund", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("GetRefund", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("GetRefund", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("GetRefund", ex);
        }
    }

    public async Task<PayPalPaymentTokenResult> CreateCardTokenAsync(
        CardDetailsInput card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            var normalized = PaymentInputNormalizer.NormalizeCard(card);
            var body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = normalized.Name,
                        Number = normalized.Number,
                        Expiry = normalized.Expiry,
                        SecurityCode = normalized.SecurityCode,
                        Brand = MapBrand(normalized.Brand),
                        BillingAddress = MapAddress(normalized.BillingAddress)
                    }
                }
            };

            var response = await Bounded(
                ct => _client.Vault.CreatePaymentToken(
                    new CreatePaymentTokenRequest
                    {
                        Body = body,
                        PayPalRequestId = requestId
                    },
                    cancellationToken: ct),
                cancellationToken);
            return MapPaymentToken(response);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw MapPaymentTokenError("CreatePaymentToken", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("CreatePaymentToken", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("CreatePaymentToken", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("CreatePaymentToken", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("CreatePaymentToken", ex);
        }
    }

    public async Task DeleteCardTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        try
        {
            await Bounded(
                async ct =>
                {
                    await _client.Vault.DeletePaymentToken(
                        new DeletePaymentTokenRequest { Id = tokenId },
                        cancellationToken: ct);
                    return true;
                },
                cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw MapPaymentTokenError("DeletePaymentToken", ex.StatusCode, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("DeletePaymentToken", ex);
        }
        catch (SdkConnectionException ex)
        {
            var unknown = MapTransport("DeletePaymentToken", ex);
            try
            {
                var lookup = await Bounded(
                    ct => _client.Vault.GetPaymentToken(
                        new GetPaymentTokenRequest { Id = tokenId },
                        cancellationToken: ct),
                    cancellationToken);
                if (lookup.Id is null)
                {
                    return;
                }
            }
            catch (ApiException<GetPaymentTokenError> getEx) when (getEx.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }
            catch (ApiException<GetPaymentTokenError> getEx) when (getEx.StatusCode == HttpStatusCode.Forbidden)
            {
                _logger.LogWarning(getEx, "PayPal GetPaymentToken during delete reconciliation was forbidden.");
            }
            catch (SdkException)
            {
            }

            throw unknown;
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("DeletePaymentToken", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("DeletePaymentToken", ex);
        }
    }

    public async Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        string startDate,
        string endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Bounded(
                ct => _client.TransactionSearch.SearchTransactions(
                    new SearchTransactionsRequest
                    {
                        StartDate = startDate,
                        EndDate = endDate,
                        Page = page,
                        PageSize = pageSize,
                        Fields = "transaction_info",
                        BalanceAffectingRecordsOnly = "Y"
                    },
                    cancellationToken: ct),
                cancellationToken);
            var items = (response.TransactionDetails ?? Array.Empty<TransactionDetails>())
                .Select(detail =>
                {
                    var info = detail.TransactionInfo;
                    return new PayPalTransactionSearchItem(
                        info?.TransactionId,
                        info?.PaypalReferenceId,
                        info?.PaypalReferenceIdType?.Value,
                        info?.TransactionEventCode,
                        info?.TransactionStatus,
                        info?.TransactionInitiationDate,
                        info?.TransactionAmount?.Value,
                        info?.TransactionAmount?.CurrencyCode,
                        info?.FeeAmount?.Value,
                        info?.InvoiceId,
                        info?.CustomField,
                        info?.InstrumentType,
                        info?.InstrumentSubType);
                })
                .ToList();
            return new PayPalTransactionSearchPage(items, response.Page ?? page, response.TotalItems, response.TotalPages);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRawError("SearchTransactions", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserialization("SearchTransactions", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw MapTransport("SearchTransactions", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuth("SearchTransactions", ex);
        }
        catch (SdkException ex)
        {
            throw MapUnknownSdk("SearchTransactions", ex);
        }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentException(504, "The PayPal request exceeded the configured call budget.", "provider_timeout");
        }
    }

    private static CardRequest BuildCardRequest(string? vaultId, CardDetailsInput? card)
    {
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            return new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
        }

        if (card is null)
        {
            throw new PaymentException(400, "Card details or a saved payment method are required.", "missing_payment_source");
        }

        var normalized = PaymentInputNormalizer.NormalizeCard(card);
        return new CardRequest
        {
            Name = normalized.Name,
            Number = normalized.Number,
            Expiry = normalized.Expiry,
            SecurityCode = normalized.SecurityCode,
            BillingAddress = MapAddress(normalized.BillingAddress)
        };
    }

    private static Address? MapAddress(CardBillingAddressInput? address)
    {
        if (address is null)
        {
            return null;
        }

        var countryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode.Trim().ToUpperInvariant();
        countryCode = countryCode switch
        {
            "USA" or "UNITEDSTATES" or "UNITEDSTATESOFAMERICA" => "US",
            "UK" or "UNITEDKINGDOM" => "GB",
            _ => countryCode
        };
        if (countryCode.Length != 2)
        {
            throw new PaymentException(400, "Billing address country code must be a 2-character ISO code.", "invalid_billing_address");
        }

        return new Address
        {
            AddressLine1 = address.Line1,
            AddressLine2 = address.Line2,
            AdminArea2 = address.City,
            AdminArea1 = address.State,
            PostalCode = address.PostalCode,
            CountryCode = countryCode
        };
    }

    private static CardBrand? MapBrand(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand))
        {
            return null;
        }

        return brand.Trim().ToUpperInvariant() switch
        {
            "VISA" => CardBrand.Visa,
            "MASTERCARD" => CardBrand.Mastercard,
            "AMEX" => CardBrand.Amex,
            "DISCOVER" => CardBrand.Discover,
            _ => CardBrand.Unknown
        };
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static PayPalOrderResult MapOrder(PayPalOrderModel order)
    {
        var unit = order.PurchaseUnits?.FirstOrDefault();
        var authorization = unit?.Payments?.Authorizations?.FirstOrDefault();
        var capture = unit?.Payments?.Captures?.FirstOrDefault();
        var payerAction = order.Status == OrderStatus.PayerActionRequired
            || (order.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        return new PayPalOrderResult(
            order.Id,
            order.Status?.Value,
            payerAction,
            authorization?.Id,
            authorization?.Status?.Value,
            authorization?.ExpirationTime,
            unit?.Amount?.CurrencyCode,
            capture?.Id,
            capture?.Status?.Value,
            capture?.Amount?.CurrencyCode,
            capture?.Amount?.Value,
            capture?.SellerReceivableBreakdown?.PaypalFee?.Value,
            capture?.SellerReceivableBreakdown?.NetAmount?.Value);
    }

    private static PayPalOrderResult MapAuthorizeResponse(OrderAuthorizeResponse order)
    {
        var unit = order.PurchaseUnits?.FirstOrDefault();
        var authorization = unit?.Payments?.Authorizations?.FirstOrDefault();
        var capture = unit?.Payments?.Captures?.FirstOrDefault();
        var payerAction = order.Status == OrderStatus.PayerActionRequired
            || (order.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        return new PayPalOrderResult(
            order.Id,
            order.Status?.Value,
            payerAction,
            authorization?.Id,
            authorization?.Status?.Value,
            authorization?.ExpirationTime,
            unit?.Amount?.CurrencyCode,
            capture?.Id,
            capture?.Status?.Value,
            capture?.Amount?.CurrencyCode,
            capture?.Amount?.Value,
            capture?.SellerReceivableBreakdown?.PaypalFee?.Value,
            capture?.SellerReceivableBreakdown?.NetAmount?.Value);
    }

    private static PayPalAuthorizationResult MapAuthorization(PayPalAuthorization authorization) =>
        new(
            authorization.Id,
            authorization.Status?.Value,
            authorization.ExpirationTime,
            authorization.Amount?.CurrencyCode,
            authorization.Amount?.Value);

    private static PayPalCaptureResult MapCapture(PayPalCapturedPayment capture) =>
        new(
            capture.Id,
            capture.Status?.Value,
            capture.Amount?.CurrencyCode,
            capture.Amount?.Value,
            capture.SellerReceivableBreakdown?.PaypalFee?.Value,
            capture.SellerReceivableBreakdown?.NetAmount?.Value);

    private static PayPalRefundResult MapRefund(PayPalRefundModel refund) =>
        new(
            refund.Id,
            refund.Status?.Value,
            refund.Amount?.CurrencyCode,
            refund.Amount?.Value);

    private static PayPalPaymentTokenResult MapPaymentToken(PaymentTokenResponse token)
    {
        var card = token.PaymentSource?.Card;
        return new PayPalPaymentTokenResult(
            token.Id,
            card?.Brand?.Value,
            card?.LastDigits,
            card?.Expiry,
            card?.Name);
    }

    private PaymentProviderException MapOrderError(string operation, HttpStatusCode status, CreateOrderError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapOrderError(string operation, HttpStatusCode status, AuthorizeOrderError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapOrderError(string operation, HttpStatusCode status, GetOrderError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapAuthorizationError(string operation, HttpStatusCode status, GetAuthorizedPaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapAuthorizationError(string operation, HttpStatusCode status, ReauthorizePaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapAuthorizationError(string operation, HttpStatusCode status, VoidPaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapCaptureError(string operation, HttpStatusCode status, CaptureAuthorizedPaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapCaptureError(string operation, HttpStatusCode status, GetCapturedPaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapRefundError(string operation, HttpStatusCode status, RefundCapturedPaymentError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapRefundError(string operation, HttpStatusCode status, GetRefundError error)
    {
        if (error.TryGetError(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MapProviderRawError(operation, status, noContent);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapPaymentTokenError(string operation, HttpStatusCode status, CreatePaymentTokenError error)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapPaymentTokenError(string operation, HttpStatusCode status, DeletePaymentTokenError error)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var payload))
        {
            return MapProviderError(operation, status, payload);
        }

        error.TryGetRawError(out var raw);
        return MapProviderRawError(operation, status, raw);
    }

    private PaymentProviderException MapProviderError(string operation, HttpStatusCode status, PayPalError error)
    {
        var issues = error.Details?
            .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}")
            .ToList() ?? new List<string>();
        return BuildProviderException(operation, status, error.Name, error.Message, error.DebugId, issues);
    }

    private PaymentProviderException MapProviderError(string operation, HttpStatusCode status, ErrorPaymentMethodTokens error)
    {
        var issues = error.Details?
            .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}")
            .ToList() ?? new List<string>();
        return BuildProviderException(operation, status, error.Name, error.Message, error.DebugId, issues);
    }

    private PaymentProviderException MapProviderRawError(string operation, HttpStatusCode status, RawError? raw)
    {
        if (raw is null)
        {
            return BuildProviderException(operation, status, null, null, null, new List<string>());
        }

        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();
        try
        {
            var body = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = document.RootElement;
                    name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
                    message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                    debugId = root.TryGetProperty("debug_id", out var d) ? d.GetString() : null;
                    if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in details.EnumerateArray())
                        {
                            var issue = item.TryGetProperty("issue", out var i) ? i.GetString() : null;
                            var description = item.TryGetProperty("description", out var desc) ? desc.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(issue))
                            {
                                issues.Add(string.IsNullOrWhiteSpace(description) ? issue : $"{issue}: {description}");
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return BuildProviderException(operation, status, name, message, debugId, issues);
    }

    private PaymentProviderException MapRawError(string operation, ApiException<RawError> ex)
    {
        return MapProviderRawError(operation, ex.StatusCode, ex.Error);
    }

    private PaymentProviderException BuildProviderException(
        string operation,
        HttpStatusCode providerStatus,
        string? name,
        string? message,
        string? debugId,
        IReadOnlyList<string> issues)
    {
        var statusCode = (int)providerStatus;
        _logger.LogWarning(
            "PayPal {Operation} failed with HTTP {ProviderStatus} ({ProviderError}, debug_id {DebugId}): {Issues}",
            operation,
            statusCode,
            name ?? "unknown",
            debugId ?? "n/a",
            issues.Count == 0 ? "none" : string.Join("; ", issues));

        var mappedStatus = statusCode switch
        {
            401 or 403 => 502,
            429 => 503,
            400 or 404 or 409 or 422 => statusCode,
            _ => 502
        };

        string safeMessage;
        if (mappedStatus == 502)
        {
            var baseMessage = statusCode is 401 or 403
                ? "PayPal rejected the merchant credentials or authorization."
                : "PayPal is unavailable or rejected the request.";
            safeMessage = AppendProviderIdentity(baseMessage, name, statusCode, debugId, issues);
        }
        else if (mappedStatus == 503)
        {
            safeMessage = AppendProviderIdentity("PayPal is rate limiting requests; try again shortly.", name, statusCode, debugId, issues);
        }
        else
        {
            var detail = string.IsNullOrWhiteSpace(message) ? "PayPal rejected the request." : message!;
            safeMessage = AppendProviderIdentity(detail, name, statusCode, debugId, issues);
        }

        return new PaymentProviderException(
            mappedStatus,
            safeMessage,
            name ?? "paypal_error",
            statusCode,
            debugId,
            false,
            issues);
    }

    private static string AppendProviderIdentity(
        string baseMessage,
        string? name,
        int providerStatus,
        string? debugId,
        IReadOnlyList<string> issues)
    {
        var detail = baseMessage;
        if (issues.Count > 0)
        {
            detail = $"{detail} ({string.Join("; ", issues)})";
        }

        var identity = string.IsNullOrWhiteSpace(name) ? "paypal_error" : name;
        detail = $"{detail} [PayPal {identity}, HTTP {providerStatus}";
        if (!string.IsNullOrWhiteSpace(debugId))
        {
            detail = $"{detail}, debug_id {debugId}";
        }

        return $"{detail}]";
    }

    private PaymentProviderException MapDeserialization(string operation, ResponseDeserializationException ex)
    {
        var statusCode = (int)ex.StatusCode;
        _logger.LogWarning(ex, "PayPal {Operation} returned an unreadable response (HTTP {Status}).", operation, statusCode);
        if (statusCode is >= 200 and < 300)
        {
            return new PaymentProviderException(
                502,
                "PayPal returned a response that could not be processed; the operation outcome is unknown.",
                "invalid_provider_response",
                statusCode,
                outcomeUnknown: true,
                innerException: ex);
        }

        var mappedStatus = statusCode is 400 or 404 or 409 or 422 ? statusCode : 502;
        return new PaymentProviderException(
            mappedStatus,
            "PayPal returned an error response that could not be processed.",
            "invalid_provider_response",
            statusCode,
            innerException: ex);
    }

    private PaymentProviderException MapTransport(string operation, SdkConnectionException ex)
    {
        _logger.LogWarning(ex, "PayPal {Operation} transport failure; outcome may be unknown.", operation);
        var message = ex is SdkTimeoutException timeout
            ? $"PayPal did not answer within {timeout.Timeout}; the operation outcome is unknown."
            : "PayPal could not be reached; the operation outcome is unknown.";
        return new PaymentProviderException(
            502,
            message,
            "provider_unreachable",
            outcomeUnknown: true,
            innerException: ex);
    }

    private PaymentProviderException MapAuth(string operation, AuthSchemeException ex)
    {
        _logger.LogError(ex, "PayPal {Operation} authentication failed.", operation);
        return new PaymentProviderException(
            502,
            "PayPal authentication failed; check the configured merchant credentials.",
            "provider_auth_failed",
            innerException: ex);
    }

    private PaymentProviderException MapUnknownSdk(string operation, SdkException ex)
    {
        _logger.LogError(ex, "PayPal {Operation} failed with an SDK exception.", operation);
        return new PaymentProviderException(
            502,
            "PayPal request failed.",
            "provider_sdk_error",
            innerException: ex);
    }
}
