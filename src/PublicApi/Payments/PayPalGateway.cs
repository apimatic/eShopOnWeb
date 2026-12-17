using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using SdkCreateOrderRequest = PayPalServerSdk.Requests.Orders.CreateOrderRequest;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using PayPalError = PayPalServerSdk.Models.Error;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalProviderException : Exception
{
    public PayPalProviderException(
        string operation,
        int statusCode,
        string code,
        string message,
        bool isUnknownOutcome = false,
        bool isAuthorizationExpired = false,
        string? debugId = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Operation = operation;
        StatusCode = statusCode;
        Code = code;
        IsUnknownOutcome = isUnknownOutcome;
        IsAuthorizationExpired = isAuthorizationExpired;
        DebugId = debugId;
    }

    public string Operation { get; }
    public int StatusCode { get; }
    public string Code { get; }
    public bool IsUnknownOutcome { get; }
    public bool IsAuthorizationExpired { get; }
    public string? DebugId { get; }
}

public sealed class PayPalGateway
{
    private static readonly TimeSpan PerCallBudget = TimeSpan.FromSeconds(45);
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public Task<Order> CreateOrderAsync(OrderRequest body, string requestId, CancellationToken ct) =>
        ExecuteWriteAsync(
            "Orders.CreateOrder",
            token => _client.Orders.CreateOrder(
                new SdkCreateOrderRequest
                {
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string paypalOrderId, string requestId, CancellationToken ct) =>
        ExecuteWriteAsync(
            "Orders.AuthorizeOrder",
            token => _client.Orders.AuthorizeOrder(
                new AuthorizeOrderRequest
                {
                    Id = paypalOrderId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<Order> GetOrderAsync(string paypalOrderId, CancellationToken ct) =>
        ExecuteReadAsync(
            "Orders.GetOrder",
            token => _client.Orders.GetOrder(
                new GetOrderRequest { Id = paypalOrderId },
                null,
                token),
            ct);

    public Task<CapturedPayment> CaptureAuthorizedPaymentAsync(
        string authorizationId,
        CaptureRequest body,
        string requestId,
        CancellationToken ct) =>
        ExecuteWriteAsync(
            "Payments.CaptureAuthorizedPayment",
            token => _client.Payments.CaptureAuthorizedPayment(
                new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<PaymentAuthorization> ReauthorizePaymentAsync(
        string authorizationId,
        ReauthorizeRequest body,
        string requestId,
        CancellationToken ct) =>
        ExecuteWriteAsync(
            "Payments.ReauthorizePayment",
            token => _client.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<PaymentAuthorization> GetAuthorizedPaymentAsync(string authorizationId, CancellationToken ct) =>
        ExecuteReadAsync(
            "Payments.GetAuthorizedPayment",
            token => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                null,
                token),
            ct);

    public Task<PaymentAuthorization> VoidPaymentAsync(string authorizationId, string requestId, CancellationToken ct) =>
        ExecuteWriteAsync(
            "Payments.VoidPayment",
            token => _client.Payments.VoidPayment(
                new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<Refund> RefundCapturedPaymentAsync(
        string captureId,
        RefundRequest body,
        string requestId,
        CancellationToken ct) =>
        ExecuteWriteAsync(
            "Payments.RefundCapturedPayment",
            token => _client.Payments.RefundCapturedPayment(
                new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation"
                },
                WriteOptions(),
                token),
            ct);

    public Task<Refund> GetRefundAsync(string refundId, CancellationToken ct) =>
        ExecuteReadAsync(
            "Payments.GetRefund",
            token => _client.Payments.GetRefund(
                new GetRefundRequest { RefundId = refundId },
                null,
                token),
            ct);

    public Task<CapturedPayment> GetCapturedPaymentAsync(string captureId, CancellationToken ct) =>
        ExecuteReadAsync(
            "Payments.GetCapturedPayment",
            token => _client.Payments.GetCapturedPayment(
                new GetCapturedPaymentRequest { CaptureId = captureId },
                null,
                token),
            ct);

    public Task<PaymentTokenResponse> CreatePaymentTokenAsync(
        PaymentTokenRequest body,
        string requestId,
        CancellationToken ct) =>
        ExecuteWriteAsync(
            "Vault.CreatePaymentToken",
            token => _client.Vault.CreatePaymentToken(
                new CreatePaymentTokenRequest
                {
                    Body = body,
                    PayPalRequestId = requestId
                },
                WriteOptions(),
                token),
            ct);

    public Task DeletePaymentTokenAsync(string tokenId, CancellationToken ct) =>
        ExecuteWriteAsync(
            "Vault.DeletePaymentToken",
            token => _client.Vault.DeletePaymentToken(
                new DeletePaymentTokenRequest { Id = tokenId },
                WriteOptions(),
                token),
            ct);

    public Task<PaymentTokenResponse> GetPaymentTokenAsync(string tokenId, CancellationToken ct) =>
        ExecuteReadAsync(
            "Vault.GetPaymentToken",
            token => _client.Vault.GetPaymentToken(
                new GetPaymentTokenRequest { Id = tokenId },
                null,
                token),
            ct);

    public Task<CustomerVaultPaymentTokensResponse> ListCustomerPaymentTokensAsync(
        string customerId,
        int page,
        int pageSize,
        CancellationToken ct) =>
        ExecuteReadAsync(
            "Vault.ListCustomerPaymentTokens",
            token => _client.Vault.ListCustomerPaymentTokens(
                new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PageSize = pageSize,
                    TotalRequired = true
                },
                null,
                token),
            ct);

    public Task<SearchResponse> SearchTransactionsAsync(SearchTransactionsRequest request, CancellationToken ct) =>
        ExecuteReadAsync(
            "TransactionSearch.SearchTransactions",
            token => _client.TransactionSearch.SearchTransactions(request, null, token),
            ct);

    private static RequestOptions WriteOptions() => new() { MaxRetries = 0 };

    private async Task<T> ExecuteReadAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PerCallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the {BudgetSeconds}s call budget.", operation, PerCallBudget.TotalSeconds);
            throw new PayPalProviderException(operation, 504, "PAYPAL_TIMEOUT", "PayPal did not respond in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("PayPal {Operation} returned an unreadable response (HTTP {StatusCode}).", operation, (int)ex.StatusCode);
            throw new PayPalProviderException(
                operation,
                (int)ex.StatusCode,
                "PAYPAL_UNREADABLE_RESPONSE",
                "PayPal returned a response that could not be processed.",
                innerException: ex);
        }
        catch (ApiException<RawError> ex)
        {
            var raw = ex.Error;
            var message = SafeReadRaw(raw);
            _logger.LogWarning("PayPal {Operation} failed with HTTP {StatusCode}: {Message}", operation, (int)ex.StatusCode, message);
            throw new PayPalProviderException(operation, (int)ex.StatusCode, "PAYPAL_ERROR", message, innerException: ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {StatusCode}.", operation, (int)ex.StatusCode);
            throw new PayPalProviderException(operation, (int)ex.StatusCode, "PAYPAL_ERROR", "PayPal rejected the request.", innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out: {Message}", operation, ex.Message);
            throw new PayPalProviderException(operation, 504, "PAYPAL_TIMEOUT", "PayPal did not respond in time.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failed: {Message}", operation, ex.Message);
            throw new PayPalProviderException(operation, 502, "PAYPAL_CONNECTION", "PayPal could not be reached.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were rejected while calling {Operation}.", operation);
            throw new PayPalProviderException(operation, 502, "PAYPAL_AUTH", "PayPal credentials are not configured or were rejected.", innerException: ex);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} failed.", operation);
            throw new PayPalProviderException(operation, 502, "PAYPAL_ERROR", "PayPal request failed.", innerException: ex);
        }
    }

    private async Task ExecuteWriteAsync(
        string operation,
        Func<CancellationToken, Task> call,
        CancellationToken ct)
    {
        await ExecuteWriteAsync(
            operation,
            async token =>
            {
                await call(token);
                return true;
            },
            ct);
    }
    private async Task<T> ExecuteWriteAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PerCallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the {BudgetSeconds}s call budget; outcome is unknown.", operation, PerCallBudget.TotalSeconds);
            throw new PayPalProviderException(
                operation,
                504,
                "PAYPAL_TIMEOUT",
                "PayPal did not respond in time; the outcome is unknown.",
                isUnknownOutcome: true);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out; outcome is unknown: {Message}", operation, ex.Message);
            throw new PayPalProviderException(
                operation,
                504,
                "PAYPAL_TIMEOUT",
                "PayPal did not respond in time; the outcome is unknown.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failed; outcome is unknown: {Message}", operation, ex.Message);
            throw new PayPalProviderException(
                operation,
                502,
                "PAYPAL_CONNECTION",
                "PayPal connection failed; the outcome is unknown.",
                isUnknownOutcome: true,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("PayPal {Operation} returned an unreadable response (HTTP {StatusCode}).", operation, (int)ex.StatusCode);
            var unknown = (int)ex.StatusCode is >= 200 and < 300;
            throw new PayPalProviderException(
                operation,
                (int)ex.StatusCode,
                "PAYPAL_UNREADABLE_RESPONSE",
                "PayPal returned a response that could not be processed.",
                isUnknownOutcome: unknown,
                innerException: ex);
        }
        catch (ApiException<CreateOrderError> ex)
        {
            throw TranslateCreateOrderError(ex);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            throw TranslateAuthorizeOrderError(ex);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            throw TranslateCaptureAuthorizedPaymentError(ex);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            throw TranslateReauthorizePaymentError(ex);
        }
        catch (ApiException<VoidPaymentError> ex)
        {
            throw TranslateVoidPaymentError(ex);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            throw TranslateRefundCapturedPaymentError(ex);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw TranslateTokenError("Vault.CreatePaymentToken", ex.StatusCode, ex.Error, ex);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            throw TranslateTokenError("Vault.DeletePaymentToken", ex.StatusCode, ex.Error, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {StatusCode}.", operation, (int)ex.StatusCode);
            throw new PayPalProviderException(operation, (int)ex.StatusCode, "PAYPAL_ERROR", "PayPal rejected the request.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were rejected while calling {Operation}.", operation);
            throw new PayPalProviderException(operation, 502, "PAYPAL_AUTH", "PayPal credentials are not configured or were rejected.", innerException: ex);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} failed.", operation);
            throw new PayPalProviderException(operation, 502, "PAYPAL_ERROR", "PayPal request failed.", innerException: ex);
        }
    }

    private PayPalProviderException TranslateCreateOrderError(ApiException<CreateOrderError> ex) =>
        TranslateOrderError("Orders.CreateOrder", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);

    private PayPalProviderException TranslateAuthorizeOrderError(ApiException<AuthorizeOrderError> ex) =>
        TranslateOrderError("Orders.AuthorizeOrder", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);

    private PayPalProviderException TranslateCaptureAuthorizedPaymentError(ApiException<CaptureAuthorizedPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var e))
        {
            return TranslateOrderError("Payments.CaptureAuthorizedPayment", ex.StatusCode, e, ex);
        }
        return TranslateOrderError("Payments.CaptureAuthorizedPayment", ex.StatusCode, null, ex);
    }

    private PayPalProviderException TranslateReauthorizePaymentError(ApiException<ReauthorizePaymentError> ex) =>
        TranslateOrderError("Payments.ReauthorizePayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);

    private PayPalProviderException TranslateVoidPaymentError(ApiException<VoidPaymentError> ex) =>
        TranslateOrderError("Payments.VoidPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);

    private PayPalProviderException TranslateRefundCapturedPaymentError(ApiException<RefundCapturedPaymentError> ex) =>
        TranslateOrderError("Payments.RefundCapturedPayment", ex.StatusCode, ex.Error.TryGetError(out var e) ? e : null, ex);

    private PayPalProviderException TranslateOrderError(
        string operation,
        HttpStatusCode statusCode,
        PayPalError? error,
        Exception inner)
    {
        if (error is null)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {StatusCode}.", operation, (int)statusCode);
            return new PayPalProviderException(operation, (int)statusCode, "PAYPAL_ERROR", "PayPal rejected the request.", innerException: inner);
        }

        var issues = new List<string>();
        if (error.Details is not null)
        {
            foreach (var detail in error.Details)
            {
                if (!string.IsNullOrWhiteSpace(detail.Issue))
                {
                    issues.Add(detail.Issue);
                }
            }
        }

        var expired = ContainsExpired(error.Name, error.Message, issues);
        var issueSuffix = issues.Count == 0 ? string.Empty : $" Issues: {string.Join(", ", issues)}.";
        _logger.LogWarning(
            "PayPal {Operation} failed with HTTP {StatusCode} ({Name}, debug_id {DebugId}): {Message}{Issues}",
            operation,
            (int)statusCode,
            error.Name,
            error.DebugId,
            error.Message,
            issueSuffix);
        return new PayPalProviderException(
            operation,
            (int)statusCode,
            error.Name,
            error.Message + issueSuffix,
            isAuthorizationExpired: expired,
            debugId: error.DebugId,
            innerException: inner);
    }

    private PayPalProviderException TranslateTokenError(
        string operation,
        HttpStatusCode statusCode,
        ApiError error,
        Exception inner)
    {
        ErrorPaymentMethodTokens? tokenError = error switch
        {
            CreatePaymentTokenError create when create.TryGetErrorPaymentMethodTokens(out var e) => e,
            DeletePaymentTokenError delete when delete.TryGetErrorPaymentMethodTokens(out var e) => e,
            _ => null
        };

        if (tokenError is null)
        {
            _logger.LogWarning("PayPal {Operation} failed with HTTP {StatusCode}.", operation, (int)statusCode);
            return new PayPalProviderException(operation, (int)statusCode, "PAYPAL_ERROR", "PayPal rejected the request.", innerException: inner);
        }

        _logger.LogWarning(
            "PayPal {Operation} failed with HTTP {StatusCode} ({Name}, debug_id {DebugId}): {Message}",
            operation,
            (int)statusCode,
            tokenError.Name,
            tokenError.DebugId,
            tokenError.Message);
        return new PayPalProviderException(
            operation,
            (int)statusCode,
            tokenError.Name,
            tokenError.Message,
            debugId: tokenError.DebugId,
            innerException: inner);
    }

    private static bool ContainsExpired(string? name, string? message, IReadOnlyCollection<string> issues)
    {
        static bool HasExpired(string? value) =>
            !string.IsNullOrWhiteSpace(value) &&
            (value.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
             value.Contains("REAUTHORIZE", StringComparison.OrdinalIgnoreCase) ||
             value.Contains("RE-AUTHORIZE", StringComparison.OrdinalIgnoreCase));

        if (HasExpired(name) || HasExpired(message))
        {
            return true;
        }

        foreach (var issue in issues)
        {
            if (HasExpired(issue))
            {
                return true;
            }
        }
        return false;
    }

    private static string SafeReadRaw(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return $"PayPal returned HTTP {(int)raw.StatusCode}.";
            }
            return text.Length <= 500 ? text : text[..500];
        }
        catch
        {
            return $"PayPal returned HTTP {(int)raw.StatusCode}.";
        }
    }
}



