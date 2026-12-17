using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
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
using PayPalAddress = PayPalServerSdk.Models.Address;
using PayPalError = PayPalServerSdk.Models.Error;
using PayPalOrder = PayPalServerSdk.Models.Order;
using PayPalCreateOrderRequest = PayPalServerSdk.Requests.Orders.CreateOrderRequest;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalPaymentGateway
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(30);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(
        PayPalServerSdkClient client,
        PayPalSettings settings,
        ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    public async Task<PayPalOrderInfo> CreateOrderAsync(
        int orderId,
        string orderReference,
        decimal amount,
        string currency,
        PayPalCardSource source,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new PurchaseUnitRequest
                {
                    ReferenceId = orderId.ToString(CultureInfo.InvariantCulture),
                    CustomId = orderReference,
                    InvoiceId = orderReference,
                    Description = $"eShopOnWeb order {orderId}",
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = currency,
                        Value = FormatAmount(amount)
                    }
                }
            ],
            PaymentSource = new PaymentSource
            {
                Card = BuildCardRequest(source)
            }
        };

        return await Execute("CreateOrder", async ct =>
        {
            try
            {
                var response = await _client.Orders.CreateOrder(
                    new PayPalCreateOrderRequest
                    {
                        Body = body,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    WriteOptions,
                    ct);

                if (string.IsNullOrWhiteSpace(response.Id))
                {
                    throw new PayPalOperationException("PayPal did not return an order id.", isUnknownOutcome: true);
                }

                return MapOrder(response.Id!, response);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("CreateOrder", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("CreateOrder", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("CreateOrder", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalOrderInfo> AuthorizeOrderAsync(
        string payPalOrderId,
        string requestId,
        PayPalCardSource? source,
        CancellationToken cancellationToken)
    {
        return await Execute("AuthorizeOrder", async ct =>
        {
            try
            {
                var request = new AuthorizeOrderRequest
                {
                    Id = payPalOrderId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                };

                if (source is not null)
                {
                    request = request with
                    {
                        Body = new OrderAuthorizeRequest
                        {
                            PaymentSource = new OrderAuthorizeRequestPaymentSource
                            {
                                Card = BuildCardRequest(source)
                            }
                        }
                    };
                }

                var response = await _client.Orders.AuthorizeOrder(request, WriteOptions, ct);
                return MapAuthorizeResponse(payPalOrderId, response);
            }
            catch (ApiException<AuthorizeOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("AuthorizeOrder", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("AuthorizeOrder", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("AuthorizeOrder", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalOrderInfo> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        return await Execute("GetOrder", async ct =>
        {
            try
            {
                var response = await _client.Orders.GetOrder(
                    new GetOrderRequest { Id = payPalOrderId },
                    cancellationToken: ct);
                return MapOrder(payPalOrderId, response);
            }
            catch (ApiException<GetOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("GetOrder", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("GetOrder", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("GetOrder", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalAuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        return await Execute("GetAuthorizedPayment", async ct =>
        {
            try
            {
                var response = await _client.Payments.GetAuthorizedPayment(
                    new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                    cancellationToken: ct);
                return new PayPalAuthorizationInfo(
                    response.Id,
                    response.Status?.Value,
                    ParseDate(response.ExpirationTime),
                    ParseMoney(response.Amount),
                    response.Amount?.CurrencyCode);
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("GetAuthorizedPayment", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("GetAuthorizedPayment", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("GetAuthorizedPayment", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("GetAuthorizedPayment", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalAuthorizationInfo> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await Execute("ReauthorizePayment", async ct =>
        {
            try
            {
                var response = await _client.Payments.ReauthorizePayment(
                    new ReauthorizePaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation",
                        Body = new ReauthorizeRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            }
                        }
                    },
                    WriteOptions,
                    ct);

                return new PayPalAuthorizationInfo(
                    response.Id ?? authorizationId,
                    response.Status?.Value,
                    ParseDate(response.ExpirationTime),
                    ParseMoney(response.Amount),
                    response.Amount?.CurrencyCode);
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("ReauthorizePayment", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("ReauthorizePayment", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("ReauthorizePayment", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("ReauthorizePayment", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalCaptureResult> CaptureAsync(
        string authorizationId,
        int orderId,
        string orderReference,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await Execute("CaptureAuthorizedPayment", async ct =>
        {
            try
            {
                var response = await _client.Payments.CaptureAuthorizedPayment(
                    new CaptureAuthorizedPaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation",
                        Body = new CaptureRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            },
                            InvoiceId = orderReference,
                            FinalCapture = true
                        }
                    },
                    WriteOptions,
                    ct);

                if (string.IsNullOrWhiteSpace(response.Id))
                {
                    throw new PayPalOperationException("PayPal did not return a capture id.", isUnknownOutcome: true);
                }

                var breakdown = response.SellerReceivableBreakdown;
                var capturedAmount = ParseMoney(response.Amount)
                    ?? ParseMoney(breakdown?.GrossAmount)
                    ?? amount;
                var fee = ParseMoney(breakdown?.PaypalFee) ?? 0m;
                var net = ParseMoney(breakdown?.NetAmount) ?? (capturedAmount - fee);
                var resultCurrency = response.Amount?.CurrencyCode
                    ?? breakdown?.GrossAmount?.CurrencyCode
                    ?? currency;

                return new PayPalCaptureResult(
                    response.Id!,
                    response.Status?.Value,
                    capturedAmount,
                    fee,
                    net,
                    resultCurrency);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("CaptureAuthorizedPayment", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("CaptureAuthorizedPayment", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("CaptureAuthorizedPayment", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("CaptureAuthorizedPayment", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<string?> VoidAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await Execute("VoidPayment", async ct =>
        {
            try
            {
                var response = await _client.Payments.VoidPayment(
                    new VoidPaymentRequest
                    {
                        AuthorizationId = authorizationId,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation"
                    },
                    WriteOptions,
                    ct);
                return response.Status?.Value;
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("VoidPayment", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("VoidPayment", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("VoidPayment", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("VoidPayment", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundAsync(
        string captureId,
        int orderId,
        string orderReference,
        decimal amount,
        string currency,
        string idempotencyKey,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await Execute("RefundCapturedPayment", async ct =>
        {
            try
            {
                var response = await _client.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = captureId,
                        PayPalRequestId = requestId,
                        Prefer = "return=representation",
                        Body = new RefundRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = currency,
                                Value = FormatAmount(amount)
                            },
                            InvoiceId = $"{orderReference}-R-{StableHash(idempotencyKey, 12)}",
                            CustomId = Truncate(orderReference, 255)
                        }
                    },
                    WriteOptions,
                    ct);

                if (string.IsNullOrWhiteSpace(response.Id))
                {
                    throw new PayPalOperationException("PayPal did not return a refund id.", isUnknownOutcome: true);
                }

                return new PayPalRefundResult(
                    response.Id!,
                    response.Status?.Value,
                    ParseMoney(response.Amount) ?? amount,
                    response.Amount?.CurrencyCode ?? currency);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("RefundCapturedPayment", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("RefundCapturedPayment", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("RefundCapturedPayment", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("RefundCapturedPayment", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalRefundResult> GetRefundAsync(string refundId, CancellationToken cancellationToken)
    {
        return await Execute("GetRefund", async ct =>
        {
            try
            {
                var response = await _client.Payments.GetRefund(
                    new GetRefundRequest { RefundId = refundId },
                    cancellationToken: ct);
                return new PayPalRefundResult(
                    response.Id ?? refundId,
                    response.Status?.Value,
                    ParseMoney(response.Amount) ?? 0m,
                    response.Amount?.CurrencyCode ?? _settings.Currency);
            }
            catch (ApiException<GetRefundError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw MapError("GetRefund", error, ex.StatusCode);
                }
                if (ex.Error.TryGetNoContent(out var raw))
                {
                    throw MapRawError("GetRefund", raw, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var rawFallback))
                {
                    throw MapRawError("GetRefund", rawFallback, ex.StatusCode);
                }
                throw MapUnknownApiError("GetRefund", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalSavedCardResult> SaveCardAsync(
        string ownerId,
        PayPalCardDetails card,
        string setupRequestId,
        string paymentTokenRequestId,
        CancellationToken cancellationToken)
    {
        var paymentToken = await Execute("CreatePaymentToken", async ct =>
        {
            try
            {
                return await _client.Vault.CreatePaymentToken(
                    new CreatePaymentTokenRequest
                    {
                        PayPalRequestId = paymentTokenRequestId,
                        Body = new PaymentTokenRequest
                        {
                            PaymentSource = new PaymentTokenRequestPaymentSource
                            {
                                Card = new PaymentTokenRequestCard
                                {
                                    Name = string.IsNullOrWhiteSpace(card.CardholderName) ? "eShop Shopper" : card.CardholderName,
                                    Number = NormalizeCardNumber(card.Number),
                                    Expiry = NormalizeExpiry(card.Expiry),
                                    SecurityCode = card.SecurityCode,
                                    BillingAddress = BuildAddress(card.BillingAddress)
                                }
                            }
                        }
                    },
                    WriteOptions,
                    ct);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                {
                    throw MapVaultError("CreatePaymentToken", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("CreatePaymentToken", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("CreatePaymentToken", ex.StatusCode);
            }
        }, cancellationToken);

        if (string.IsNullOrWhiteSpace(paymentToken.Id))
        {
            throw new PayPalOperationException("PayPal did not return a saved payment token id.");
        }

        var cardInfo = paymentToken.PaymentSource?.Card;
        return new PayPalSavedCardResult(
            paymentToken.Id!,
            cardInfo?.Brand?.Value,
            cardInfo?.LastDigits,
            cardInfo?.Expiry,
            cardInfo?.Name,
            "VAULTED");
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        await Execute("DeletePaymentToken", async ct =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(
                    new DeletePaymentTokenRequest { Id = tokenId },
                    WriteOptions,
                    ct);
                return true;
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                {
                    throw MapVaultError("DeletePaymentToken", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("DeletePaymentToken", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("DeletePaymentToken", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<bool> PaymentTokenExistsAsync(string tokenId, CancellationToken cancellationToken)
    {
        return await Execute("GetPaymentToken", async ct =>
        {
            try
            {
                var response = await _client.Vault.GetPaymentToken(
                    new GetPaymentTokenRequest { Id = tokenId },
                    cancellationToken: ct);
                return !string.IsNullOrWhiteSpace(response.Id);
            }
            catch (ApiException<GetPaymentTokenError> ex)
            {
                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return false;
                }
                if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                {
                    throw MapVaultError("GetPaymentToken", error, ex.StatusCode);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw MapRawError("GetPaymentToken", raw, ex.StatusCode);
                }
                throw MapUnknownApiError("GetPaymentToken", ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalSearchPage> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var startDate = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var endDate = to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        return await Execute("SearchTransactions", async ct =>
        {
            try
            {
                var response = await _client.TransactionSearch.SearchTransactions(
                    new SearchTransactionsRequest
                    {
                        StartDate = startDate,
                        EndDate = endDate,
                        Page = page,
                        PageSize = pageSize
                    },
                    cancellationToken: ct);

                var transactions = new List<PayPalTransactionRecord>();
                foreach (var detail in response.TransactionDetails ?? [])
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    transactions.Add(new PayPalTransactionRecord(
                        info.TransactionId,
                        info.PaypalReferenceId,
                        info.PaypalReferenceIdType?.Value,
                        info.TransactionEventCode,
                        info.TransactionStatus,
                        ParseDate(info.TransactionInitiationDate),
                        ParseMoney(info.TransactionAmount),
                        info.TransactionAmount?.CurrencyCode,
                        ParseMoney(info.FeeAmount),
                        info.InvoiceId,
                        info.CustomField,
                        info.InstrumentType,
                        info.InstrumentSubType));
                }

                return new PayPalSearchPage(
                    transactions,
                    response.Page,
                    response.TotalItems,
                    response.TotalPages,
                    response.StartDate,
                    response.EndDate);
            }
            catch (ApiException<RawError> ex)
            {
                throw MapRawError("SearchTransactions", ex.Error, ex.StatusCode);
            }
        }, cancellationToken);
    }

    private async Task<T> Execute<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalCallBudget);

        try
        {
            return await call(budget.Token);
        }
        catch (PayPalOperationException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable response (HTTP {StatusCode}).", operation, (int)ex.StatusCode);
            var unknown = (int)ex.StatusCode is >= 200 and < 300;
            throw new PayPalOperationException(
                "PayPal returned a response that could not be processed.",
                ex.StatusCode,
                isUnknownOutcome: unknown,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out after {Timeout}.", operation, ex.Timeout);
            throw new PayPalOperationException(
                $"PayPal did not respond in time ({ex.Timeout}). The outcome is unknown; retry or reconcile before acting again.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failure.", operation);
            throw new PayPalOperationException(
                "PayPal could not be reached. The outcome is unknown; retry or reconcile before acting again.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} authentication failed.", operation);
            throw new PayPalOperationException(
                "PayPal authentication failed. Check the configured PayPal credentials.",
                innerException: ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the total call budget of {Budget}.", operation, TotalCallBudget);
            throw new PayPalOperationException(
                "PayPal did not complete within the request time budget. The outcome is unknown; retry or reconcile before acting again.",
                isUnknownOutcome: true);
        }
    }

    private static PayPalOperationException MapError(string operation, PayPalError error, HttpStatusCode status)
    {
        var issue = error.Details?.FirstOrDefault()?.Issue;
        var message = string.IsNullOrWhiteSpace(error.Message)
            ? $"PayPal {operation} failed with HTTP {(int)status}."
            : $"PayPal {operation} failed: {error.Message}";
        if (!string.IsNullOrWhiteSpace(issue))
        {
            message += $" ({issue})";
        }
        return new PayPalOperationException(message, status, error.Name, issue, error.DebugId);
    }

    private static PayPalOperationException MapVaultError(string operation, ErrorPaymentMethodTokens error, HttpStatusCode status)
    {
        var issue = error.Details?.FirstOrDefault()?.Issue;
        var message = string.IsNullOrWhiteSpace(error.Message)
            ? $"PayPal {operation} failed with HTTP {(int)status}."
            : $"PayPal {operation} failed: {error.Message}";
        if (!string.IsNullOrWhiteSpace(issue))
        {
            message += $" ({issue})";
        }
        return new PayPalOperationException(message, status, error.Name, issue, error.DebugId);
    }

    private static PayPalOperationException MapRawError(string operation, RawError error, HttpStatusCode status)
    {
        return new PayPalOperationException(
            $"PayPal {operation} failed with HTTP {(int)status}.",
            status);
    }

    private static PayPalOperationException MapUnknownApiError(string operation, HttpStatusCode status)
    {
        return new PayPalOperationException(
            $"PayPal {operation} failed with HTTP {(int)status}.",
            status);
    }

    private static PayPalOrderInfo MapAuthorizeResponse(string payPalOrderId, OrderAuthorizeResponse response)
    {
        var purchaseUnit = response.PurchaseUnits?.FirstOrDefault();
        var authorization = purchaseUnit?.Payments?.Authorizations?.FirstOrDefault();
        var orderStatus = response.Status?.Value;

        if (string.Equals(orderStatus, OrderStatus.PayerActionRequired.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalOperationException(
                "PayPal requires shopper browser approval before this payment can be authorized. This integration does not perform a browser approval round-trip.",
                requiresBrowserApproval: true);
        }

        return new PayPalOrderInfo(
            response.Id ?? payPalOrderId,
            orderStatus,
            authorization?.Id,
            authorization?.Status?.Value,
            ParseDate(authorization?.ExpirationTime),
            null,
            null,
            null,
            null,
            null,
            authorization?.Amount?.CurrencyCode);
    }

    private static PayPalOrderInfo MapOrder(string payPalOrderId, PayPalOrder response)
    {
        if (string.Equals(response.Status?.Value, OrderStatus.PayerActionRequired.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalOperationException(
                "PayPal requires shopper browser approval before this payment can be authorized. This integration does not perform a browser approval round-trip.",
                requiresBrowserApproval: true);
        }

        var purchaseUnit = response.PurchaseUnits?.FirstOrDefault();
        var authorization = purchaseUnit?.Payments?.Authorizations?.FirstOrDefault();
        var capture = purchaseUnit?.Payments?.Captures?.FirstOrDefault();
        var breakdown = capture?.SellerReceivableBreakdown;

        return new PayPalOrderInfo(
            response.Id ?? payPalOrderId,
            response.Status?.Value,
            authorization?.Id,
            authorization?.Status?.Value,
            ParseDate(authorization?.ExpirationTime),
            capture?.Id,
            capture?.Status?.Value,
            ParseMoney(capture?.Amount) ?? ParseMoney(breakdown?.GrossAmount),
            ParseMoney(breakdown?.PaypalFee),
            ParseMoney(breakdown?.NetAmount),
            capture?.Amount?.CurrencyCode ?? breakdown?.GrossAmount?.CurrencyCode ?? authorization?.Amount?.CurrencyCode);
    }

    private CardRequest BuildCardRequest(PayPalCardSource source)
    {
        if (!string.IsNullOrWhiteSpace(source.VaultId))
        {
            return new CardRequest
            {
                VaultId = source.VaultId
            };
        }

        if (source.Details is null)
        {
            throw new PayPalOperationException("Card details or a saved payment method are required.");
        }

        return new CardRequest
        {
            Name = string.IsNullOrWhiteSpace(source.Details.CardholderName) ? "eShop Shopper" : source.Details.CardholderName,
            Number = NormalizeCardNumber(source.Details.Number),
            Expiry = NormalizeExpiry(source.Details.Expiry),
            SecurityCode = source.Details.SecurityCode,
            BillingAddress = BuildAddress(source.Details.BillingAddress)
        };
    }

    private static PayPalAddress BuildAddress(PayPalBillingAddress? address)
    {
        if (address is null)
        {
            return new PayPalAddress
            {
                AddressLine1 = "1 Main St",
                AdminArea2 = "San Jose",
                AdminArea1 = "CA",
                PostalCode = "95131",
                CountryCode = "US"
            };
        }

        return new PayPalAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? "1 Main St" : address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea2 = string.IsNullOrWhiteSpace(address.City) ? "San Jose" : address.City,
            AdminArea1 = string.IsNullOrWhiteSpace(address.State) ? "CA" : address.State,
            PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? "95131" : address.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode.ToUpperInvariant()
        };
    }

    private static string NormalizeCardNumber(string number)
    {
        return Regex.Replace(number ?? string.Empty, @"\D", string.Empty);
    }

    private static string NormalizeExpiry(string expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (Regex.IsMatch(value, @"^\d{4}-\d{2}$"))
        {
            return value;
        }

        var match = Regex.Match(value, @"^(?<month>\d{1,2})\s*/\s*(?<year>\d{2}|\d{4})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups["month"].Value, CultureInfo.InvariantCulture);
            var yearText = match.Groups["year"].Value;
            var year = yearText.Length == 2
                ? 2000 + int.Parse(yearText, CultureInfo.InvariantCulture)
                : int.Parse(yearText, CultureInfo.InvariantCulture);
            return $"{year:D4}-{month:D2}";
        }

        match = Regex.Match(value, @"^(?<year>\d{4})(?<month>\d{2})$");
        if (match.Success)
        {
            return $"{match.Groups["year"].Value}-{match.Groups["month"].Value}";
        }

        return value;
    }

    private static string FormatAmount(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(Money? money)
    {
        return ParseMoneyValue(money?.Value);
    }

    private static decimal? ParseMoney(MoneyTransactionSearch? money)
    {
        return ParseMoneyValue(money?.Value);
    }

    private static decimal? ParseMoneyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }
        return value[..maxLength];
    }

    private static string StableHash(string value, int length)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex[..Math.Min(length, hex.Length)];
    }
}
