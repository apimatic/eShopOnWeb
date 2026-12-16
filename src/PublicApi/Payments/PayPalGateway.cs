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
using SdkCreateOrderRequest = PayPalServerSdk.Requests.Orders.CreateOrderRequest;
using SdkError = PayPalServerSdk.Models.Error;
using VaultError = PayPalServerSdk.Models.ErrorPaymentMethodTokens;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalAddressInput(
    string? AddressLine1,
    string? AddressLine2,
    string? AdminArea1,
    string? AdminArea2,
    string? PostalCode,
    string? CountryCode);

public sealed record PayPalCardSource(
    string? VaultId,
    string? Number,
    string? Expiry,
    string? SecurityCode,
    string? Name,
    PayPalAddressInput? BillingAddress);

public sealed record PayPalOrderSnapshot(
    string? Id,
    string? Status,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationCreatedAt,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    string? Currency,
    IReadOnlyList<PayPalRefundSnapshot> Refunds,
    bool RequiresPayerAction);

public sealed record PayPalAuthorizationSnapshot(
    string? Id,
    string? Status,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? Currency,
    decimal? Amount);

public sealed record PayPalCaptureResult(
    string? Id,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? PayPalFee,
    decimal? NetAmount);

public sealed record PayPalRefundResult(
    string? Id,
    string? Status,
    decimal? Amount,
    string? Currency,
    string? CustomId);

public sealed record PayPalRefundSnapshot(
    string? Id,
    string? Status,
    decimal? Amount,
    string? Currency,
    string? CustomId);

public sealed record PayPalVaultResult(
    string Id,
    string? Last4,
    string? Brand,
    string? Expiry,
    string? CardholderName,
    string? CustomerId);

public sealed record PayPalTransaction(
    string? TransactionId,
    string? Status,
    string? EventCode,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? Date,
    string? InvoiceId,
    string? CustomId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? InstrumentType);

public sealed record PayPalTransactionSearchResult(
    IReadOnlyList<PayPalTransaction> Transactions,
    bool Complete,
    bool Truncated,
    int PagesFetched);

public sealed class PayPalGateway
{
    private const int MaxSearchPages = 1000;
    private const int SearchPageSize = 500;
    private const int MaxRangeDays = 30;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(
        PayPalServerSdkClient client,
        IOptions<PayPalSettings> settings,
        ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    public static string InvoiceId(int orderId) => $"ESHOP-{orderId}";

    public static string CustomId(int orderId) => $"ESHOP-ORDER-{orderId}";

    public static string FormatAmount(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    public async Task<PayPalOrderSnapshot> CreateOrderAsync(
        int eshopOrderId,
        decimal amount,
        string requestId,
        string invoiceId,
        PayPalCardSource? cardSource,
        CancellationToken cancellationToken)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits = new[]
            {
                new PurchaseUnitRequest
                {
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = _settings.Currency,
                        Value = FormatAmount(amount)
                    },
                    CustomId = invoiceId,
                    InvoiceId = invoiceId,
                    Description = $"eShop order {eshopOrderId}"
                }
            },
            PaymentSource = cardSource is null
                ? null
                : new PaymentSource { Card = BuildCardRequest(cardSource) }
        };

        var request = new SdkCreateOrderRequest
        {
            Body = body,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        var order = await CallTypedAsync<Order, CreateOrderError>(
            "CreateOrder",
            ct => _client.Orders.CreateOrder(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractCreateOrder,
            cancellationToken);

        return BuildOrderSnapshot(order);
    }

    public async Task<PayPalOrderSnapshot> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardSource cardSource,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource
                {
                    Card = BuildCardRequest(cardSource)
                }
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        var response = await CallTypedAsync<OrderAuthorizeResponse, AuthorizeOrderError>(
            "AuthorizeOrder",
            ct => _client.Orders.AuthorizeOrder(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractAuthorizeOrder,
            cancellationToken);

        return BuildOrderSnapshot(response);
    }

    public async Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        var request = new GetOrderRequest { Id = payPalOrderId };
        var order = await CallTypedAsync<Order, GetOrderError>(
            "GetOrder",
            ct => _client.Orders.GetOrder(request, cancellationToken: ct),
            ExtractGetOrder,
            cancellationToken);

        return BuildOrderSnapshot(order);
    }

    public async Task<PayPalAuthorizationSnapshot> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken)
    {
        var request = new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId };
        var auth = await CallTypedAsync<PaymentAuthorization, GetAuthorizedPaymentError>(
            "GetAuthorizedPayment",
            ct => _client.Payments.GetAuthorizedPayment(request, cancellationToken: ct),
            ExtractGetAuthorizedPayment,
            cancellationToken);

        return BuildAuthorizationSnapshot(auth);
    }

    public async Task<PayPalAuthorizationSnapshot> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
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
                    CurrencyCode = _settings.Currency,
                    Value = FormatAmount(amount)
                }
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        var auth = await CallTypedAsync<PaymentAuthorization, ReauthorizePaymentError>(
            "ReauthorizePayment",
            ct => _client.Payments.ReauthorizePayment(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractReauthorizePayment,
            cancellationToken);

        return BuildAuthorizationSnapshot(auth);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        int eshopOrderId,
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
                    CurrencyCode = _settings.Currency,
                    Value = FormatAmount(amount)
                },
                FinalCapture = true
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        };

        var capture = await CallTypedAsync<CapturedPayment, CaptureAuthorizedPaymentError>(
            "CaptureAuthorizedPayment",
            ct => _client.Payments.CaptureAuthorizedPayment(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractCaptureAuthorizedPayment,
            cancellationToken);

        return BuildCaptureResult(capture);
    }

    public async Task<PayPalCaptureResult?> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        var request = new GetCapturedPaymentRequest { CaptureId = captureId };
        try
        {
            var capture = await CallTypedAsync<CapturedPayment, GetCapturedPaymentError>(
                "GetCapturedPayment",
                ct => _client.Payments.GetCapturedPayment(request, cancellationToken: ct),
                ExtractGetCapturedPayment,
                cancellationToken);
            return BuildCaptureResult(capture);
        }
        catch (PaymentException ex) when (ex.ProviderStatusCode == 404)
        {
            return null;
        }
    }

    public async Task<PayPalAuthorizationSnapshot> VoidAuthorizationAsync(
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

        var auth = await CallTypedAsync<PaymentAuthorization, VoidPaymentError>(
            "VoidPayment",
            ct => _client.Payments.VoidPayment(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractVoidPayment,
            cancellationToken);

        return BuildAuthorizationSnapshot(auth);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string idempotencyKey,
        string payPalRequestId,
        string? noteToPayer,
        CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            Body = new RefundRequest
            {
                Amount = amount.HasValue
                    ? new Money
                    {
                        CurrencyCode = _settings.Currency,
                        Value = FormatAmount(amount.Value)
                    }
                    : null,
                CustomId = idempotencyKey,
                NoteToPayer = string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer
            },
            PayPalRequestId = payPalRequestId,
            Prefer = "return=representation"
        };

        var refund = await CallTypedAsync<Refund, RefundCapturedPaymentError>(
            "RefundCapturedPayment",
            ct => _client.Payments.RefundCapturedPayment(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractRefundCapturedPayment,
            cancellationToken);

        return BuildRefundResult(refund);
    }

    public async Task<PayPalRefundResult?> GetRefundAsync(string refundId, CancellationToken cancellationToken)
    {
        var request = new GetRefundRequest { RefundId = refundId };
        try
        {
            var refund = await CallTypedAsync<Refund, GetRefundError>(
                "GetRefund",
                ct => _client.Payments.GetRefund(request, cancellationToken: ct),
                ExtractGetRefund,
                cancellationToken);
            return BuildRefundResult(refund);
        }
        catch (PaymentException ex) when (ex.ProviderStatusCode == 404)
        {
            return null;
        }
    }

    public async Task<PayPalVaultResult> CreateVaultTokenAsync(
        PayPalCardSource cardSource,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PaymentTokenRequest
        {
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Name = cardSource.Name,
                    Number = cardSource.Number,
                    Expiry = cardSource.Expiry,
                    SecurityCode = cardSource.SecurityCode,
                    BillingAddress = BuildAddress(cardSource.BillingAddress)
                }
            }
        };

        var request = new CreatePaymentTokenRequest
        {
            Body = body,
            PayPalRequestId = requestId
        };

        var response = await CallTypedAsync<PaymentTokenResponse, CreatePaymentTokenError>(
            "CreatePaymentToken",
            ct => _client.Vault.CreatePaymentToken(request, new RequestOptions { MaxRetries = 0 }, ct),
            ExtractCreatePaymentToken,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentException(
                502,
                "ProviderInvalidResponse",
                "PayPal did not return a saved payment method identifier.");
        }

        var card = response.PaymentSource?.Card;
        var last4 = card?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4) && !string.IsNullOrWhiteSpace(cardSource.Number) && cardSource.Number.Length >= 4)
        {
            last4 = cardSource.Number[^4..];
        }

        return new PayPalVaultResult(
            response.Id,
            last4,
            card?.Brand?.ToString(),
            card?.Expiry ?? cardSource.Expiry,
            card?.Name ?? cardSource.Name,
            response.Customer?.Id);
    }

    public async Task DeleteVaultTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        var request = new DeletePaymentTokenRequest { Id = tokenId };
        await CallTypedAsync<bool, DeletePaymentTokenError>(
            "DeletePaymentToken",
            async ct =>
            {
                await _client.Vault.DeletePaymentToken(request, new RequestOptions { MaxRetries = 0 }, ct);
                return true;
            },
            ExtractDeletePaymentToken,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var start = TruncateToSeconds(from.ToUniversalTime());
        var end = TruncateToSeconds(to.ToUniversalTime());
        if (end < start)
        {
            throw new PaymentException(400, "InvalidRange", "'to' must be greater than or equal to 'from'.");
        }

        var transactions = new List<PayPalTransaction>();
        var pagesFetched = 0;
        var truncated = false;
        var complete = true;

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = budgetCts.Token;

        var cursor = start;
        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(MaxRangeDays);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            var windowPages = 0;
            var windowItemCount = 0;
            while (true)
            {
                var request = new SearchTransactionsRequest
                {
                    StartDate = FormatPayPalDate(cursor),
                    EndDate = FormatPayPalDate(windowEnd),
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "N",
                    PageSize = SearchPageSize,
                    Page = page
                };

                var response = await CallTypedAsync<SearchResponse, RawError>(
                    "SearchTransactions",
                    callCt => _client.TransactionSearch.SearchTransactions(request, cancellationToken: callCt),
                    ExtractRaw,
                    ct,
                    TimeSpan.FromSeconds(25));

                pagesFetched++;
                windowPages++;
                var items = response.TransactionDetails ?? Array.Empty<TransactionDetails>();
                windowItemCount += items.Count;
                foreach (var item in items)
                {
                    if (item.TransactionInfo is { } info)
                    {
                        transactions.Add(new PayPalTransaction(
                            info.TransactionId,
                            info.TransactionStatus,
                            info.TransactionEventCode,
                            ParseAmount(info.TransactionAmount?.Value),
                            info.TransactionAmount?.CurrencyCode,
                            ParseAmount(info.FeeAmount?.Value),
                            info.TransactionInitiationDate,
                            info.InvoiceId,
                            info.CustomField,
                            info.PaypalReferenceId,
                            info.PaypalReferenceIdType?.ToString(),
                            info.InstrumentType));
                    }
                }

                var reachedTotal = response.TotalPages.HasValue && page >= response.TotalPages.Value;
                var reachedTotalItems = response.TotalItems.HasValue && windowItemCount >= response.TotalItems.Value;
                if (items.Count == 0 || items.Count < SearchPageSize || reachedTotal || reachedTotalItems)
                {
                    break;
                }

                if (pagesFetched >= MaxSearchPages)
                {
                    truncated = true;
                    complete = false;
                    _logger.LogWarning(
                        "Transaction search hit the page cap of {MaxPages}; reconciliation result is partial.",
                        MaxSearchPages);
                    break;
                }

                page++;
                if (windowPages > 10000)
                {
                    truncated = true;
                    complete = false;
                    break;
                }
            }

            if (truncated)
            {
                break;
            }

            cursor = windowEnd.AddSeconds(1);
        }

        return new PayPalTransactionSearchResult(transactions, complete, truncated, pagesFetched);
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new DateTimeOffset(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static string FormatPayPalDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static CardRequest BuildCardRequest(PayPalCardSource source)
    {
        if (!string.IsNullOrWhiteSpace(source.VaultId))
        {
            return new CardRequest { VaultId = source.VaultId };
        }

        return new CardRequest
        {
            Name = source.Name,
            Number = source.Number,
            Expiry = source.Expiry,
            SecurityCode = source.SecurityCode,
            BillingAddress = BuildAddress(source.BillingAddress)
        };
    }

    private static Address? BuildAddress(PayPalAddressInput? input)
    {
        if (input is null)
        {
            return null;
        }

        var countryCode = string.IsNullOrWhiteSpace(input.CountryCode) ? "US" : input.CountryCode.Trim().ToUpperInvariant();
        if (countryCode.Length != 2)
        {
            countryCode = "US";
        }

        return new Address
        {
            AddressLine1 = input.AddressLine1,
            AddressLine2 = input.AddressLine2,
            AdminArea1 = input.AdminArea1,
            AdminArea2 = input.AdminArea2,
            PostalCode = input.PostalCode,
            CountryCode = countryCode
        };
    }

    private static PayPalOrderSnapshot BuildOrderSnapshot(Order order)
    {
        var unit = order.PurchaseUnits?.FirstOrDefault();
        var payments = unit?.Payments;
        var auth = payments?.Authorizations?.FirstOrDefault();
        var capture = payments?.Captures?.FirstOrDefault();
        var refunds = payments?.Refunds?.Select(BuildRefundSnapshot).ToArray() ?? Array.Empty<PayPalRefundSnapshot>();

        var requiresPayerAction =
            order.Status == OrderStatus.PayerActionRequired ||
            (order.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);

        return new PayPalOrderSnapshot(
            order.Id,
            order.Status?.ToString(),
            auth?.Id,
            auth?.Status?.ToString(),
            ParseDate(auth?.CreateTime),
            ParseDate(auth?.ExpirationTime),
            capture?.Id,
            capture?.Status?.ToString(),
            ParseAmount(capture?.Amount?.Value),
            ParseAmount(capture?.SellerReceivableBreakdown?.PaypalFee?.Value),
            ParseAmount(capture?.SellerReceivableBreakdown?.NetAmount?.Value),
            capture?.Amount?.CurrencyCode,
            refunds,
            requiresPayerAction);
    }

    private static PayPalOrderSnapshot BuildOrderSnapshot(OrderAuthorizeResponse order)
    {
        var unit = order.PurchaseUnits?.FirstOrDefault();
        var payments = unit?.Payments;
        var auth = payments?.Authorizations?.FirstOrDefault();
        var capture = payments?.Captures?.FirstOrDefault();
        var refunds = payments?.Refunds?.Select(BuildRefundSnapshot).ToArray() ?? Array.Empty<PayPalRefundSnapshot>();

        var requiresPayerAction =
            order.Status == OrderStatus.PayerActionRequired ||
            (order.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);

        return new PayPalOrderSnapshot(
            order.Id,
            order.Status?.ToString(),
            auth?.Id,
            auth?.Status?.ToString(),
            ParseDate(auth?.CreateTime),
            ParseDate(auth?.ExpirationTime),
            capture?.Id,
            capture?.Status?.ToString(),
            ParseAmount(capture?.Amount?.Value),
            ParseAmount(capture?.SellerReceivableBreakdown?.PaypalFee?.Value),
            ParseAmount(capture?.SellerReceivableBreakdown?.NetAmount?.Value),
            capture?.Amount?.CurrencyCode,
            refunds,
            requiresPayerAction);
    }

    private static PayPalAuthorizationSnapshot BuildAuthorizationSnapshot(PaymentAuthorization auth) =>
        new(
            auth.Id,
            auth.Status?.ToString(),
            ParseDate(auth.CreateTime),
            ParseDate(auth.ExpirationTime),
            auth.Amount?.CurrencyCode,
            ParseAmount(auth.Amount?.Value));

    private static PayPalCaptureResult BuildCaptureResult(CapturedPayment capture) =>
        new(
            capture.Id,
            capture.Status?.ToString(),
            ParseAmount(capture.Amount?.Value),
            capture.Amount?.CurrencyCode,
            ParseAmount(capture.SellerReceivableBreakdown?.PaypalFee?.Value),
            ParseAmount(capture.SellerReceivableBreakdown?.NetAmount?.Value));

    private static PayPalRefundResult BuildRefundResult(Refund refund) =>
        new(
            refund.Id,
            refund.Status?.ToString(),
            ParseAmount(refund.Amount?.Value),
            refund.Amount?.CurrencyCode,
            refund.CustomId);

    private static PayPalRefundSnapshot BuildRefundSnapshot(Refund refund) =>
        new(
            refund.Id,
            refund.Status?.ToString(),
            ParseAmount(refund.Amount?.Value),
            refund.Amount?.CurrencyCode,
            refund.CustomId);

    private static decimal? ParseAmount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }

    private async Task<T> CallTypedAsync<T, TError>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        Func<TError, PayPalErrorBody> extract,
        CancellationToken cancellationToken,
        TimeSpan? budget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(budget ?? TimeSpan.FromSeconds(30));
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var body = extract(ex.Error);
            throw ToPaymentException(operation, ex.StatusCode, body, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "PayPal {Operation} returned a response body that could not be processed (HTTP {StatusCode}).",
                operation,
                (int)ex.StatusCode);
            var status = (int)ex.StatusCode is >= 200 and < 300 ? 502 : (int)ex.StatusCode;
            throw new PaymentException(
                status,
                "ProviderUnreadableResponse",
                "PayPal returned a response that could not be processed.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out after {Timeout}.", operation, ex.Timeout);
            throw new PaymentException(
                503,
                "ProviderTimeout",
                "PayPal did not respond in time; the outcome is unknown and should be checked before retrying.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} could not be reached.", operation);
            throw new PaymentException(
                503,
                "ProviderUnavailable",
                "PayPal could not be reached; the outcome is unknown and should be checked before retrying.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal authentication failed for {Operation}.", operation);
            throw new PaymentException(
                502,
                "ProviderAuthFailed",
                "The payment provider credentials are missing or were rejected.",
                innerException: ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded its time budget.", operation);
            throw new PaymentException(
                504,
                "ProviderTimeout",
                "The payment provider call exceeded its time budget; the outcome is unknown.",
                isUnknownOutcome: true);
        }
    }

    private static PaymentException ToPaymentException(
        string operation,
        HttpStatusCode providerStatus,
        PayPalErrorBody body,
        Exception inner)
    {
        var statusCode = providerStatus switch
        {
            HttpStatusCode.BadRequest => 400,
            HttpStatusCode.Unauthorized => 502,
            HttpStatusCode.Forbidden => 502,
            HttpStatusCode.NotFound => 404,
            HttpStatusCode.Conflict => 409,
            HttpStatusCode.UnprocessableEntity => 422,
            HttpStatusCode.TooManyRequests => 503,
            _ => 502
        };

        var message = string.IsNullOrWhiteSpace(body.Message)
            ? "PayPal rejected the request."
            : body.Message!;
        if (!string.IsNullOrWhiteSpace(body.Name))
        {
            message = $"{body.Name}: {message}";
        }
        if (body.Issues.Count > 0)
        {
            message = $"{message} [{string.Join(", ", body.Issues)}]";
        }
        if (!string.IsNullOrWhiteSpace(body.DebugId))
        {
            message = $"{message} (PayPal debug id: {body.DebugId})";
        }

        return new PaymentException(
            statusCode,
            "ProviderRejected",
            message,
            (int)providerStatus,
            body.Name,
            body.DebugId,
            body.Issues,
            isUnknownOutcome: false,
            innerException: inner);
    }

    private sealed record PayPalErrorBody(
        string? Name,
        string? Message,
        string? DebugId,
        IReadOnlyList<string> Issues);

    private static PayPalErrorBody Extract(SdkError error) =>
        new(
            error.Name,
            error.Message,
            error.DebugId,
            error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToArray()
                ?? Array.Empty<string>());

    private static PayPalErrorBody Extract(VaultError error) =>
        new(
            error.Name,
            error.Message,
            error.DebugId,
            error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToArray()
                ?? Array.Empty<string>());

    private static PayPalErrorBody ExtractRaw(RawError raw)
    {
        var text = SafeRawText(raw);
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                var error = raw.ReadAsJson<SdkError>();
                if (error is not null)
                {
                    return Extract(error);
                }
            }
            catch
            {
                // Fall through to the raw text.
            }

            if (text.Length > 500)
            {
                text = text[..500];
            }

            return new PayPalErrorBody(null, text, null, Array.Empty<string>());
        }

        return new PayPalErrorBody(null, $"HTTP {(int)raw.StatusCode}", null, Array.Empty<string>());
    }

    private static string? SafeRawText(RawError raw)
    {
        try
        {
            return raw.ReadAsString();
        }
        catch
        {
            return null;
        }
    }

    private static PayPalErrorBody UnknownError() =>
        new(null, null, null, Array.Empty<string>());

    private static PayPalErrorBody ExtractCreateOrder(CreateOrderError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractAuthorizeOrder(AuthorizeOrderError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractGetOrder(GetOrderError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractCaptureAuthorizedPayment(CaptureAuthorizedPaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractGetAuthorizedPayment(GetAuthorizedPaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractReauthorizePayment(ReauthorizePaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractVoidPayment(VoidPaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractRefundCapturedPayment(RefundCapturedPaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractGetCapturedPayment(GetCapturedPaymentError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractGetRefund(GetRefundError error)
    {
        if (error.TryGetError(out var body)) return Extract(body);
        if (error.TryGetNoContent(out var noContent)) return ExtractRaw(noContent);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractCreatePaymentToken(CreatePaymentTokenError error)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var body)) return Extract(body);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }

    private static PayPalErrorBody ExtractDeletePaymentToken(DeletePaymentTokenError error)
    {
        if (error.TryGetErrorPaymentMethodTokens(out var body)) return Extract(body);
        if (error.TryGetRawError(out var raw)) return ExtractRaw(raw);
        return UnknownError();
    }
}
