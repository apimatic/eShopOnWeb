using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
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
using SdkOrder = PayPalServerSdk.Models.Order;
using PayPalError = PayPalServerSdk.Models.Error;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalGateway : IPaymentGateway
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalGateway> _logger;
    private readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    public PayPalGateway(
        PayPalServerSdkClient client,
        PayPalOptions options,
        ILogger<PayPalGateway> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        int orderId,
        string invoiceId,
        decimal amount,
        string currency,
        PayPalCardDetails? card,
        string? vaultId,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        PaymentSource paymentSource;
        if (card is not null)
        {
            paymentSource = new PaymentSource
            {
                Card = new CardRequest
                {
                    Name = card.CardholderName,
                    Number = card.CardNumber,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = MapAddress(card.BillingAddress)
                }
            };
        }
        else if (!string.IsNullOrWhiteSpace(vaultId))
        {
            paymentSource = new PaymentSource
            {
                Card = new CardRequest
                {
                    VaultId = vaultId
                }
            };
        }
        else
        {
            throw new PaymentOperationException(400, "Card details or a saved payment method are required.");
        }

        var orderNumber = orderId.ToString(CultureInfo.InvariantCulture);
        var createRequest = new CreateOrderRequest
        {
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        ReferenceId = "default",
                        Amount = new AmountWithBreakdown
                        {
                            CurrencyCode = currency,
                            Value = FormatAmount(amount, currency)
                        },
                        InvoiceId = invoiceId,
                        CustomId = invoiceId,
                        Description = $"eShop order {orderNumber}"
                    }
                },
                PaymentSource = paymentSource
            }
        };

        var order = await CreateOrderWithRecoveryAsync(createRequest, cancellationToken);
        var payPalOrderId = order.Id;
        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            throw new PaymentOperationException(502, "PayPal did not return an order id.");
        }

        _logger.LogInformation(
            "Created PayPal order {PayPalOrderId} for eShop order {OrderId} amount {Amount} {Currency}",
            payPalOrderId, orderId, amount, currency);

        var createdActionUrl = FindActionUrl(order.Links);
        if (order.Status == OrderStatus.PayerActionRequired || createdActionUrl is not null)
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = payPalOrderId,
                OrderStatus = order.Status?.Value,
                RequiresPayerAction = true,
                PayerActionUrl = createdActionUrl,
                CardBrand = order.PaymentSource?.Card?.Brand?.Value,
                CardLast4 = order.PaymentSource?.Card?.LastDigits
            };
        }

        var createdAuthorization = FindAuthorization(order);
        if (createdAuthorization is not null && !string.IsNullOrWhiteSpace(createdAuthorization.Id))
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = payPalOrderId,
                AuthorizationId = createdAuthorization.Id,
                AuthorizationStatus = createdAuthorization.Status?.Value,
                AuthorizationExpirationTime = createdAuthorization.ExpirationTime,
                OrderStatus = order.Status?.Value,
                CardBrand = order.PaymentSource?.Card?.Brand?.Value,
                CardLast4 = order.PaymentSource?.Card?.LastDigits
            };
        }

        if (order.Status == OrderStatus.Completed)
        {
            throw new PaymentOperationException(502, "PayPal completed the order but did not return an authorization identifier.");
        }

        var authorizeRequest = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = AppendSuffix(payPalRequestId, "-auth"),
            Prefer = "return=representation"
        };

        try
        {
            var response = await Bounded(
                token => _client.Orders.AuthorizeOrder(authorizeRequest, WriteOptions, token),
                cancellationToken);
            return BuildAuthorizeResult(payPalOrderId, response);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            Extract(ex.Error, out var error, out var raw);
            _logger.LogWarning(
                "PayPal authorize failed for order {OrderId} / PayPal order {PayPalOrderId}: status {Status} debug_id {DebugId}",
                orderId, payPalOrderId, (int)ex.StatusCode, error?.DebugId);
            if ((int)ex.StatusCode == 422 && ErrorTextContains(error, "ORDER_ALREADY_AUTHORIZED"))
            {
                return await SettleAuthorizationFromOrderAsync(orderId, payPalOrderId, ex, cancellationToken);
            }
            throw TranslateError((int)ex.StatusCode, error, raw, "PayPal authorization failed");
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleAuthorizationFromOrderAsync(orderId, payPalOrderId, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleAuthorizationFromOrderAsync(orderId, payPalOrderId, ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw TranslateAuth(ex);
        }
    }

    public async Task<PayPalReauthorizeResult> ReauthorizeAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount, currency)
                }
            }
        };

        try
        {
            var response = await Bounded(
                token => _client.Payments.ReauthorizePayment(request, WriteOptions, token),
                cancellationToken);
            return new PayPalReauthorizeResult
            {
                AuthorizationId = string.IsNullOrWhiteSpace(response.Id) ? authorizationId : response.Id,
                Status = response.Status?.Value,
                ExpirationTime = response.ExpirationTime
            };
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            Extract(ex.Error, out var error, out var raw);
            _logger.LogWarning(
                "PayPal reauthorize failed for authorization {AuthorizationId}: status {Status} debug_id {DebugId}",
                authorizationId, (int)ex.StatusCode, error?.DebugId);
            throw TranslateError((int)ex.StatusCode, error, raw, "PayPal authorization renewal failed");
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleReauthorizeAsync(payPalOrderId, authorizationId, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleReauthorizeAsync(payPalOrderId, authorizationId, ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw TranslateAuth(ex);
        }
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount, currency)
                },
                InvoiceId = invoiceId,
                FinalCapture = true
            }
        };

        try
        {
            var response = await Bounded(
                token => _client.Payments.CaptureAuthorizedPayment(request, WriteOptions, token),
                cancellationToken);
            return await BuildCaptureResultAsync(response, amount, currency, cancellationToken);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            Extract(ex.Error, out var error, out var raw);
            var stale = LooksLikeStaleAuthorization((int)ex.StatusCode, error);
            _logger.LogWarning(
                "PayPal capture failed for authorization {AuthorizationId}: status {Status} stale {Stale} debug_id {DebugId}",
                authorizationId, (int)ex.StatusCode, stale, error?.DebugId);
            throw TranslateError((int)ex.StatusCode, error, raw, "PayPal capture failed", staleAuthorization: stale);
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleCaptureAsync(payPalOrderId, amount, currency, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleCaptureAsync(payPalOrderId, amount, currency, ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw TranslateAuth(ex);
        }
    }

    public async Task VoidAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        var request = new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation"
        };

        try
        {
            await Bounded(
                token => _client.Payments.VoidPayment(request, WriteOptions, token),
                cancellationToken);
        }
        catch (ApiException<VoidPaymentError> ex)
        {
            Extract(ex.Error, out var error, out var raw);
            if ((int)ex.StatusCode is 404 or 409 or 422)
            {
                var settled = await TryGetAuthorizationAsync(authorizationId, cancellationToken);
                if (settled is not null && settled.Status == AuthorizationStatus.Voided)
                {
                    return;
                }
                if (settled is not null &&
                    (settled.Status == AuthorizationStatus.Captured || settled.Status == AuthorizationStatus.PartiallyCaptured))
                {
                    throw new PaymentOperationException(409, "The authorization was already captured and can no longer be cancelled.", ex);
                }
            }

            _logger.LogWarning(
                "PayPal void failed for authorization {AuthorizationId}: status {Status} debug_id {DebugId}",
                authorizationId, (int)ex.StatusCode, error?.DebugId);
            throw TranslateError((int)ex.StatusCode, error, raw, "PayPal cancellation failed");
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            await SettleVoidAsync(payPalOrderId, authorizationId, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            await SettleVoidAsync(payPalOrderId, authorizationId, ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw TranslateAuth(ex);
        }
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string payPalOrderId,
        string captureId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount, currency)
                },
                InvoiceId = invoiceId,
                CustomId = customId
            }
        };

        try
        {
            var response = await Bounded(
                token => _client.Payments.RefundCapturedPayment(request, WriteOptions, token),
                cancellationToken);
            return BuildRefundResult(response, amount, currency);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            Extract(ex.Error, out var error, out var raw);
            _logger.LogWarning(
                "PayPal refund failed for capture {CaptureId}: status {Status} debug_id {DebugId}",
                captureId, (int)ex.StatusCode, error?.DebugId);
            throw TranslateError((int)ex.StatusCode, error, raw, "PayPal refund failed");
        }
        catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
        {
            return await SettleRefundAsync(payPalOrderId, invoiceId, customId, amount, currency, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleRefundAsync(payPalOrderId, invoiceId, customId, amount, currency, ex, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            throw TranslateDeserialization(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw TranslateAuth(ex);
        }
    }

    public async Task<PayPalVaultResult> SaveCardAsync(
        PayPalCardDetails card,
        string buyerId,
        string payPalRequestId,
        CancellationToken cancellationToken)
    {
        var request = new CreatePaymentTokenRequest
        {
            PayPalRequestId = payPalRequestId,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.CardholderName,
                        Number = card.CardNumber,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = MapAddress(card.BillingAddress)
                    }
                }
            }
        };

        PaymentTokenResponse response = null!;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                response = await Bounded(
                    token => _client.Vault.CreatePaymentToken(request, WriteOptions, token),
                    cancellationToken);
                break;
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                Extract(ex.Error, out var error, out var raw);
                _logger.LogWarning(
                    "PayPal vault create failed: status {Status} debug_id {DebugId}",
                    (int)ex.StatusCode, error?.DebugId);
                throw TranslatePaymentTokenError((int)ex.StatusCode, error, raw, "Saving the card failed");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode) && attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal vault create returned an unreadable response; retrying with the same request id.");
            }
            catch (SdkConnectionException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal vault create connection failed; retrying with the same request id.");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
            {
                throw new PaymentOperationException(502, "Payment provider returned an unreadable response while saving the card.", ex, outcomeUnknown: true);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentOperationException(502, "Payment provider did not respond while saving the card.", ex, outcomeUnknown: true);
            }
            catch (ResponseDeserializationException ex)
            {
                throw TranslateDeserialization(ex);
            }
            catch (AuthSchemeException ex)
            {
                throw TranslateAuth(ex);
            }
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a saved card identifier.");
        }

        if (HasActionLink(response.Links))
        {
            throw new PaymentOperationException(409, "PayPal requires shopper approval in a browser before this card can be saved.");
        }

        var cardResponse = response.PaymentSource?.Card;
        var digits = new string(card.CardNumber.Where(char.IsDigit).ToArray());
        var fallbackLast4 = digits.Length >= 4 ? digits[^4..] : digits;
        var brand = cardResponse?.Brand?.Value ?? DetectBrand(digits);

        return new PayPalVaultResult
        {
            TokenId = response.Id,
            Brand = brand,
            Last4 = cardResponse?.LastDigits ?? fallbackLast4,
            Expiry = cardResponse?.Expiry ?? card.Expiry,
            CardholderName = cardResponse?.Name ?? card.CardholderName
        };
    }

    public async Task DeleteSavedCardAsync(string tokenId, CancellationToken cancellationToken)
    {
        var request = new DeletePaymentTokenRequest { Id = tokenId };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await Bounded(
                    token => _client.Vault.DeletePaymentToken(request, WriteOptions, token),
                    cancellationToken);
                return;
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return;
                }

                Extract(ex.Error, out var error, out var raw);
                _logger.LogWarning(
                    "PayPal vault delete failed for token {TokenId}: status {Status} debug_id {DebugId}",
                    tokenId, (int)ex.StatusCode, error?.DebugId);
                throw TranslatePaymentTokenError((int)ex.StatusCode, error, raw, "Deleting the saved card failed");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode) && attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal vault delete returned an unreadable response; retrying.");
            }
            catch (SdkConnectionException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal vault delete connection failed; retrying.");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
            {
                throw new PaymentOperationException(502, "Payment provider returned an unreadable response while deleting the saved card.", ex, outcomeUnknown: true);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentOperationException(502, "Payment provider did not respond while deleting the saved card.", ex, outcomeUnknown: true);
            }
            catch (ResponseDeserializationException ex)
            {
                throw TranslateDeserialization(ex);
            }
            catch (AuthSchemeException ex)
            {
                throw TranslateAuth(ex);
            }
        }
    }

    public async Task<PayPalSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        const int maxPagesPerChunk = 1000;

        var transactions = new List<PayPalTransactionDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagesFetched = 0;
        var totalPagesSum = 0;
        var totalItemsSum = 0;
        var complete = true;

        var chunkStart = from.ToUniversalTime();
        var endUtc = to.ToUniversalTime();
        while (chunkStart <= endUtc)
        {
            var chunkEnd = chunkStart.AddDays(30);
            if (chunkEnd > endUtc)
            {
                chunkEnd = endUtc;
            }

            var page = 1;
            int? chunkTotalPages = null;
            while (true)
            {
                var request = new SearchTransactionsRequest
                {
                    StartDate = FormatRfc3339(chunkStart),
                    EndDate = FormatRfc3339(chunkEnd),
                    Page = page,
                    PageSize = pageSize,
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "N"
                };

                SearchResponse response;
                try
                {
                    response = await Bounded(
                        token => _client.TransactionSearch.SearchTransactions(request, cancellationToken: token),
                        cancellationToken);
                }
                catch (ApiException<RawError> ex)
                {
                    _logger.LogWarning(
                        "PayPal transaction search failed: status {Status} body {Body}",
                        (int)ex.StatusCode, Truncate(ex.Error.ReadAsString(), 300));
                    throw TranslateError((int)ex.StatusCode, null, ex.Error, "PayPal transaction search failed");
                }
                catch (ResponseDeserializationException ex)
                {
                    throw TranslateDeserialization(ex);
                }
                catch (SdkConnectionException ex)
                {
                    throw new PaymentOperationException(502, "Payment provider did not respond while searching transactions.", ex);
                }
                catch (AuthSchemeException ex)
                {
                    throw TranslateAuth(ex);
                }

                pagesFetched++;
                if (response.TotalPages.HasValue)
                {
                    chunkTotalPages = response.TotalPages.Value;
                }
                if (response.TotalItems.HasValue)
                {
                    totalItemsSum += response.TotalItems.Value;
                }

                var details = response.TransactionDetails ?? Array.Empty<TransactionDetails>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    var dto = new PayPalTransactionDto
                    {
                        TransactionId = info.TransactionId,
                        ReferenceId = info.PaypalReferenceId,
                        ReferenceIdType = info.PaypalReferenceIdType?.Value,
                        EventCode = info.TransactionEventCode,
                        Status = info.TransactionStatus,
                        Amount = ParseDecimal(info.TransactionAmount?.Value),
                        Currency = info.TransactionAmount?.CurrencyCode,
                        FeeAmount = ParseDecimal(info.FeeAmount?.Value),
                        InvoiceId = info.InvoiceId,
                        CustomField = info.CustomField,
                        InitiationDate = info.TransactionInitiationDate
                    };
                    var key = string.Join("|",
                        dto.TransactionId,
                        dto.ReferenceId,
                        dto.EventCode,
                        dto.Status,
                        dto.Amount?.ToString(CultureInfo.InvariantCulture),
                        dto.InvoiceId,
                        dto.CustomField);
                    if (seen.Add(key))
                    {
                        transactions.Add(dto);
                    }
                }

                if (details.Count == 0)
                {
                    break;
                }

                if (chunkTotalPages.HasValue)
                {
                    if (page >= chunkTotalPages.Value)
                    {
                        break;
                    }
                }
                else if (details.Count < pageSize)
                {
                    break;
                }

                if (page >= maxPagesPerChunk)
                {
                    complete = false;
                    _logger.LogWarning("PayPal transaction search hit the page cap for range {From}..{To}", chunkStart, chunkEnd);
                    break;
                }

                page++;
            }

            if (chunkTotalPages.HasValue)
            {
                totalPagesSum += chunkTotalPages.Value;
            }

            if (chunkEnd >= endUtc)
            {
                break;
            }
            chunkStart = chunkEnd.AddSeconds(1);
        }

        return new PayPalSearchResult
        {
            Transactions = transactions,
            IsComplete = complete,
            PagesFetched = pagesFetched,
            TotalPages = totalPagesSum == 0 ? null : totalPagesSum,
            TotalItems = totalItemsSum == 0 ? null : totalItemsSum
        };
    }

    private async Task<SdkOrder> CreateOrderWithRecoveryAsync(
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await Bounded(
                    token => _client.Orders.CreateOrder(request, WriteOptions, token),
                    cancellationToken);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                Extract(ex.Error, out var error, out var raw);
                if (attempt == 0 && IsRetryableStatus(ex.StatusCode))
                {
                    _logger.LogWarning(
                        "PayPal create order returned retryable status {Status} debug_id {DebugId}; retrying with the same request id.",
                        (int)ex.StatusCode, error?.DebugId);
                    continue;
                }

                _logger.LogWarning(
                    "PayPal create order failed: status {Status} debug_id {DebugId}",
                    (int)ex.StatusCode, error?.DebugId);
                throw TranslateError((int)ex.StatusCode, error, raw, "PayPal order creation failed");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode) && attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal create order returned an unreadable response; retrying with the same request id.");
            }
            catch (SdkConnectionException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "PayPal create order connection failed; retrying with the same request id.");
            }
            catch (ResponseDeserializationException ex) when (IsSuccess(ex.StatusCode))
            {
                throw new PaymentOperationException(502, "Payment provider returned an unreadable response while creating the order; no money was taken.", ex);
            }
            catch (SdkConnectionException ex)
            {
                throw new PaymentOperationException(502, "Payment provider did not respond while creating the order; no money was taken.", ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw TranslateDeserialization(ex);
            }
            catch (AuthSchemeException ex)
            {
                throw TranslateAuth(ex);
            }
        }

        throw new PaymentOperationException(502, "Payment provider did not respond while creating the order; no money was taken.");
    }

    private async Task<PayPalAuthorizationResult> SettleAuthorizationFromOrderAsync(
        int orderId,
        string payPalOrderId,
        Exception cause,
        CancellationToken cancellationToken)
    {
        var order = await TryGetOrderAsync(payPalOrderId, cancellationToken);
        if (order is null)
        {
            _logger.LogWarning(cause, "PayPal authorization outcome unknown for order {OrderId}; could not re-read PayPal order {PayPalOrderId}", orderId, payPalOrderId);
            throw new PaymentOperationException(
                502,
                "PayPal did not confirm the authorization outcome. The payment may still be processing; check the order before retrying.",
                cause,
                outcomeUnknown: true);
        }

        var actionUrl = FindActionUrl(order.Links);
        if (order.Status == OrderStatus.PayerActionRequired || actionUrl is not null)
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = payPalOrderId,
                OrderStatus = order.Status?.Value,
                RequiresPayerAction = true,
                PayerActionUrl = actionUrl,
                CardBrand = order.PaymentSource?.Card?.Brand?.Value,
                CardLast4 = order.PaymentSource?.Card?.LastDigits
            };
        }

        var authorization = FindAuthorization(order);
        if (authorization is not null && !string.IsNullOrWhiteSpace(authorization.Id))
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = payPalOrderId,
                AuthorizationId = authorization.Id,
                AuthorizationStatus = authorization.Status?.Value,
                AuthorizationExpirationTime = authorization.ExpirationTime,
                OrderStatus = order.Status?.Value,
                CardBrand = order.PaymentSource?.Card?.Brand?.Value,
                CardLast4 = order.PaymentSource?.Card?.LastDigits
            };
        }

        throw new PaymentOperationException(
            502,
            "PayPal did not authorize the payment and no funds are held. Please try again.",
            cause);
    }

    private async Task<PayPalCaptureResult> SettleCaptureAsync(
        string payPalOrderId,
        decimal amount,
        string currency,
        Exception cause,
        CancellationToken cancellationToken)
    {
        var order = await TryGetOrderAsync(payPalOrderId, cancellationToken);
        var capture = order is null ? null : FindCapture(order);
        if (order is null || capture is null || string.IsNullOrWhiteSpace(capture.Id))
        {
            _logger.LogWarning(cause, "PayPal capture outcome unknown for PayPal order {PayPalOrderId}", payPalOrderId);
            throw new PaymentOperationException(
                502,
                "PayPal did not confirm whether the capture succeeded. Do not retry fulfilment; check the order/reconciliation first.",
                cause,
                outcomeUnknown: true);
        }

        var result = new PayPalCaptureResult
        {
            CaptureId = capture.Id,
            Status = capture.Status?.Value,
            CapturedAmount = ParseDecimal(capture.Amount?.Value) ?? amount,
            PayPalFee = ParseDecimal(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
            NetAmount = ParseDecimal(capture.SellerReceivableBreakdown?.NetAmount?.Value),
            Currency = capture.Amount?.CurrencyCode ?? currency
        };

        if (result.PayPalFee is null || result.NetAmount is null)
        {
            var detailed = await TryGetCapturedPaymentAsync(capture.Id, cancellationToken);
            if (detailed?.SellerReceivableBreakdown is not null)
            {
                result = new PayPalCaptureResult
                {
                    CaptureId = result.CaptureId,
                    Status = result.Status,
                    CapturedAmount = ParseDecimal(detailed.Amount?.Value) ?? result.CapturedAmount,
                    PayPalFee = ParseDecimal(detailed.SellerReceivableBreakdown.PaypalFee?.Value) ?? result.PayPalFee,
                    NetAmount = ParseDecimal(detailed.SellerReceivableBreakdown.NetAmount?.Value) ?? result.NetAmount,
                    Currency = detailed.Amount?.CurrencyCode ?? result.Currency
                };
            }
        }

        return result;
    }

    private async Task<PayPalReauthorizeResult> SettleReauthorizeAsync(
        string payPalOrderId,
        string authorizationId,
        Exception cause,
        CancellationToken cancellationToken)
    {
        var order = await TryGetOrderAsync(payPalOrderId, cancellationToken);
        if (order is null)
        {
            _logger.LogWarning(cause, "PayPal reauthorize outcome unknown for authorization {AuthorizationId}", authorizationId);
            throw new PaymentOperationException(
                502,
                "PayPal did not confirm the authorization renewal outcome. Check the order before retrying fulfilment.",
                cause,
                outcomeUnknown: true);
        }

        var authorizations = order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .Where(a => !string.IsNullOrWhiteSpace(a.Id))
            .ToList() ?? new List<AuthorizationWithAdditionalData>();

        var renewed = authorizations.FirstOrDefault(a => a.Id != authorizationId &&
            (a.Status == AuthorizationStatus.Created || a.Status == AuthorizationStatus.Pending))
            ?? authorizations.FirstOrDefault(a => a.Status == AuthorizationStatus.Created || a.Status == AuthorizationStatus.Pending);

        if (renewed is null)
        {
            throw new PaymentOperationException(
                502,
                "PayPal did not confirm the authorization renewal outcome. Check the order before retrying fulfilment.",
                cause,
                outcomeUnknown: true);
        }

        return new PayPalReauthorizeResult
        {
            AuthorizationId = renewed.Id!,
            Status = renewed.Status?.Value,
            ExpirationTime = renewed.ExpirationTime
        };
    }

    private async Task SettleVoidAsync(
        string payPalOrderId,
        string authorizationId,
        Exception cause,
        CancellationToken cancellationToken)
    {
        var authorization = await TryGetAuthorizationAsync(authorizationId, cancellationToken);
        if (authorization is not null && authorization.Status == AuthorizationStatus.Voided)
        {
            return;
        }

        if (authorization is not null &&
            (authorization.Status == AuthorizationStatus.Captured || authorization.Status == AuthorizationStatus.PartiallyCaptured))
        {
            throw new PaymentOperationException(409, "The authorization was already captured and can no longer be cancelled.", cause);
        }

        _logger.LogWarning(cause, "PayPal void outcome unknown for authorization {AuthorizationId}", authorizationId);
        throw new PaymentOperationException(
            502,
            "PayPal did not confirm the cancellation outcome. Check the order before retrying.",
            cause,
            outcomeUnknown: true);
    }

    private async Task<PayPalRefundResult> SettleRefundAsync(
        string payPalOrderId,
        string invoiceId,
        string customId,
        decimal amount,
        string currency,
        Exception cause,
        CancellationToken cancellationToken)
    {
        var order = await TryGetOrderAsync(payPalOrderId, cancellationToken);
        var refund = order?.PurchaseUnits?
            .SelectMany(u => u.Payments?.Refunds ?? Array.Empty<Refund>())
            .FirstOrDefault(r =>
                string.Equals(r.CustomId, customId, StringComparison.Ordinal) ||
                (string.Equals(r.InvoiceId, invoiceId, StringComparison.Ordinal) &&
                 ParseDecimal(r.Amount?.Value) == amount));

        if (refund is null || string.IsNullOrWhiteSpace(refund.Id))
        {
            _logger.LogWarning(cause, "PayPal refund outcome unknown for PayPal order {PayPalOrderId}", payPalOrderId);
            throw new PaymentOperationException(
                502,
                "PayPal did not confirm whether the refund succeeded. Do not retry with a different key; check the order/reconciliation first.",
                cause,
                outcomeUnknown: true);
        }

        return BuildRefundResult(refund, amount, currency);
    }

    private async Task<PayPalCaptureResult> BuildCaptureResultAsync(
        CapturedPayment response,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var captureId = response.Id;
        if (string.IsNullOrWhiteSpace(captureId))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture identifier.");
        }

        var result = new PayPalCaptureResult
        {
            CaptureId = captureId,
            Status = response.Status?.Value,
            CapturedAmount = ParseDecimal(response.Amount?.Value) ?? amount,
            PayPalFee = ParseDecimal(response.SellerReceivableBreakdown?.PaypalFee?.Value),
            NetAmount = ParseDecimal(response.SellerReceivableBreakdown?.NetAmount?.Value),
            Currency = response.Amount?.CurrencyCode ?? currency
        };

        if (result.PayPalFee is null || result.NetAmount is null)
        {
            var detailed = await TryGetCapturedPaymentAsync(captureId, cancellationToken);
            if (detailed?.SellerReceivableBreakdown is not null)
            {
                result = new PayPalCaptureResult
                {
                    CaptureId = result.CaptureId,
                    Status = result.Status,
                    CapturedAmount = ParseDecimal(detailed.Amount?.Value) ?? result.CapturedAmount,
                    PayPalFee = ParseDecimal(detailed.SellerReceivableBreakdown.PaypalFee?.Value) ?? result.PayPalFee,
                    NetAmount = ParseDecimal(detailed.SellerReceivableBreakdown.NetAmount?.Value) ?? result.NetAmount,
                    Currency = detailed.Amount?.CurrencyCode ?? result.Currency
                };
            }
        }

        return result;
    }

    private static PayPalAuthorizationResult BuildAuthorizeResult(string payPalOrderId, OrderAuthorizeResponse response)
    {
        var actionUrl = FindActionUrl(response.Links);
        var authorization = response.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));

        if (response.Status == OrderStatus.PayerActionRequired || (authorization is null && actionUrl is not null))
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = payPalOrderId,
                OrderStatus = response.Status?.Value,
                RequiresPayerAction = true,
                PayerActionUrl = actionUrl,
                CardBrand = response.PaymentSource?.Card?.Brand?.Value,
                CardLast4 = response.PaymentSource?.Card?.LastDigits
            };
        }

        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return an authorization identifier.");
        }

        return new PayPalAuthorizationResult
        {
            PayPalOrderId = payPalOrderId,
            AuthorizationId = authorization.Id,
            AuthorizationStatus = authorization.Status?.Value,
            AuthorizationExpirationTime = authorization.ExpirationTime,
            OrderStatus = response.Status?.Value,
            CardBrand = response.PaymentSource?.Card?.Brand?.Value,
            CardLast4 = response.PaymentSource?.Card?.LastDigits
        };
    }

    private static PayPalRefundResult BuildRefundResult(Refund response, decimal fallbackAmount, string fallbackCurrency)
    {
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a refund identifier.");
        }

        return new PayPalRefundResult
        {
            RefundId = response.Id,
            Status = response.Status?.Value,
            Amount = ParseDecimal(response.Amount?.Value) ?? fallbackAmount,
            Currency = response.Amount?.CurrencyCode ?? fallbackCurrency
        };
    }

    private async Task<SdkOrder?> TryGetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        try
        {
            return await Bounded(
                token => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: token),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal order {PayPalOrderId} to settle an unknown outcome.", payPalOrderId);
            return null;
        }
    }

    private async Task<PaymentAuthorization?> TryGetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await Bounded(
                token => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal authorization {AuthorizationId}.", authorizationId);
            return null;
        }
    }

    private async Task<CapturedPayment?> TryGetCapturedPaymentAsync(string captureId, CancellationToken cancellationToken)
    {
        try
        {
            return await Bounded(
                token => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: token),
                cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal capture {CaptureId}.", captureId);
            return null;
        }
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, "Payment provider request timed out.");
        }
    }

    private async Task Bounded(Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_budget);
        try
        {
            await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, "Payment provider request timed out.");
        }
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(SdkOrder order)
    {
        return order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static OrdersCapture? FindCapture(SdkOrder order)
    {
        return order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>())
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));
    }

    private static string? FindActionUrl(IReadOnlyList<LinkDescription>? links)
    {
        if (links is null)
        {
            return null;
        }

        var link = links.FirstOrDefault(l =>
            string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase));
        return link?.Href;
    }

    private static bool HasActionLink(IReadOnlyList<LinkDescription>? links) => FindActionUrl(links) is not null;

    private static Address? MapAddress(BillingAddressDto? address)
    {
        if (address is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(address.AddressLine1) &&
            string.IsNullOrWhiteSpace(address.AddressLine2) &&
            string.IsNullOrWhiteSpace(address.City) &&
            string.IsNullOrWhiteSpace(address.State) &&
            string.IsNullOrWhiteSpace(address.PostalCode))
        {
            return null;
        }

        return new Address
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea2 = address.City,
            AdminArea1 = address.State,
            PostalCode = address.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode.Trim().ToUpperInvariant()
        };
    }

    private static string FormatAmount(decimal amount, string currency)
        => Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatRfc3339(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static decimal? ParseDecimal(string? value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static string AppendSuffix(string value, string suffix)
    {
        var max = 108;
        var combined = value + suffix;
        return combined.Length <= max ? combined : combined[..max];
    }

    private static string DetectBrand(string digits)
    {
        if (digits.StartsWith("4", StringComparison.Ordinal)) return "VISA";
        if (digits.StartsWith("5", StringComparison.Ordinal) || digits.StartsWith("2", StringComparison.Ordinal)) return "MASTERCARD";
        if (digits.StartsWith("34", StringComparison.Ordinal) || digits.StartsWith("37", StringComparison.Ordinal)) return "AMEX";
        if (digits.StartsWith("6011", StringComparison.Ordinal) || digits.StartsWith("65", StringComparison.Ordinal)) return "DISCOVER";
        return "UNKNOWN";
    }

    private static bool IsSuccess(HttpStatusCode statusCode)
        => (int)statusCode >= 200 && (int)statusCode < 300;

    private static bool IsRetryableStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            or (HttpStatusCode)408
            or (HttpStatusCode)425;

    private static bool ErrorTextContains(PayPalError? error, string needle)
    {
        if (error is null)
        {
            return false;
        }

        var details = error.Details is null
            ? string.Empty
            : string.Join(" ", error.Details.Select(d => $"{d.Issue} {d.Description}"));
        var text = $"{error.Name} {error.Message} {details}";
        return text.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeStaleAuthorization(int status, PayPalError? error)
    {
        if (status != 400 && status != 409 && status != 422)
        {
            return false;
        }

        var details = error?.Details is null
            ? string.Empty
            : string.Join(" ", error.Details.Select(d => $"{d.Issue} {d.Description}"));
        var text = $"{error?.Name} {error?.Message} {details}".ToUpperInvariant();
        return text.Contains("EXPIRED", StringComparison.Ordinal) ||
               text.Contains("VOIDED", StringComparison.Ordinal) ||
               text.Contains("REAUTHOR", StringComparison.Ordinal) ||
               text.Contains("HONOR", StringComparison.Ordinal) ||
               text.Contains("AUTHORIZATION", StringComparison.Ordinal) ||
               text.Contains("STALE", StringComparison.Ordinal);
    }

    private static void Extract(CreateOrderError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(AuthorizeOrderError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(GetOrderError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(GetAuthorizedPaymentError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        if (error.TryGetNoContent(out var noContent)) { typed = null; raw = noContent; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(CaptureAuthorizedPaymentError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        if (error.TryGetNoContent(out var noContent)) { typed = null; raw = noContent; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(ReauthorizePaymentError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        if (error.TryGetNoContent(out var noContent)) { typed = null; raw = noContent; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(VoidPaymentError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        if (error.TryGetNoContent(out var noContent)) { typed = null; raw = noContent; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(RefundCapturedPaymentError error, out PayPalError? typed, out RawError? raw)
    {
        if (error.TryGetError(out var value)) { typed = value; raw = null; return; }
        if (error.TryGetNoContent(out var noContent)) { typed = null; raw = noContent; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(CreatePaymentTokenError error, out ErrorPaymentMethodTokens? typed, out RawError? raw)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var value)) { typed = value; raw = null; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static void Extract(DeletePaymentTokenError error, out ErrorPaymentMethodTokens? typed, out RawError? raw)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var value)) { typed = value; raw = null; return; }
        typed = null;
        error.TryGetRawError(out raw);
    }

    private static PaymentOperationException TranslateError(
        int providerStatus,
        PayPalError? error,
        RawError? raw,
        string prefix,
        bool staleAuthorization = false)
    {
        var message = BuildErrorMessage(prefix, error, raw);
        var status = MapProviderStatus(providerStatus);
        return new PaymentOperationException(status, message, null, false, staleAuthorization);
    }

    private static PaymentOperationException TranslatePaymentTokenError(
        int providerStatus,
        ErrorPaymentMethodTokens? error,
        RawError? raw,
        string prefix)
    {
        string message;
        if (error is not null)
        {
            var details = error.Details is null
                ? string.Empty
                : " " + string.Join("; ", error.Details.Select(d => $"{d.Issue}: {d.Description}"));
            message = $"{prefix}: {error.Name}: {error.Message}{details} (debug_id={error.DebugId})";
        }
        else
        {
            message = $"{prefix}: {DescribeRaw(raw)}";
        }
        return new PaymentOperationException(MapProviderStatus(providerStatus), message);
    }

    private static PaymentOperationException TranslateDeserialization(ResponseDeserializationException ex)
    {
        if (IsSuccess(ex.StatusCode))
        {
            return new PaymentOperationException(502, "Payment provider returned a response that could not be processed.", ex, outcomeUnknown: true);
        }

        return new PaymentOperationException(
            MapProviderStatus((int)ex.StatusCode),
            $"Payment provider rejected the request (HTTP {(int)ex.StatusCode}) but its error response could not be processed.",
            ex);
    }

    private static PaymentOperationException TranslateAuth(AuthSchemeException ex)
        => new(502, "Payment provider authentication failed. Check the configured PayPal credentials.", ex);

    private static int MapProviderStatus(int providerStatus)
    {
        if (providerStatus is 401 or 403) return 502;
        if (providerStatus == 429) return 503;
        if (providerStatus >= 400 && providerStatus < 500) return providerStatus;
        return 502;
    }

    private static string BuildErrorMessage(string prefix, PayPalError? error, RawError? raw)
    {
        if (error is not null)
        {
            var details = error.Details is null
                ? string.Empty
                : " " + string.Join("; ", error.Details.Select(d => $"{d.Issue}: {d.Description}"));
            return $"{prefix}: {error.Name}: {error.Message}{details} (debug_id={error.DebugId})";
        }

        return $"{prefix}: {DescribeRaw(raw)}";
    }

    private static string DescribeRaw(RawError? raw)
    {
        if (raw is null)
        {
            return "Payment provider returned an error.";
        }

        try
        {
            var parsed = raw.ReadAsJson<PayPalError>();
            if (parsed is not null)
            {
                return $"{parsed.Name}: {parsed.Message} (debug_id={parsed.DebugId})";
            }
        }
        catch
        {
        }

        return Truncate(raw.ReadAsString(), 300);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        return value.Length <= max ? value : value[..max];
    }
}
