using System;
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
using PayPalOrder = PayPalServerSdk.Models.Order;
using PayPalAddress = PayPalServerSdk.Models.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalService
{
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalService> _logger;

    public PayPalService(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    public static string FormatAmount(decimal amount) => amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static PayPalAddress ToPayPalAddress(PaymentAddressDto address) => new()
    {
        AddressLine1 = address.AddressLine1,
        AddressLine2 = address.AddressLine2,
        AdminArea1 = address.AdminArea1,
        AdminArea2 = address.AdminArea2,
        PostalCode = address.PostalCode,
        CountryCode = address.CountryCode
    };

    public async Task<PayPalOrder> CreateOrderAsync(int orderId, decimal amount, string currency, string reference, PaymentSource paymentSource, CancellationToken cancellationToken)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits = new[]
            {
                new PurchaseUnitRequest
                {
                    ReferenceId = orderId.ToString(),
                    CustomId = reference,
                    InvoiceId = reference,
                    Description = $"eShopOnWeb order {orderId}",
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = currency,
                        Value = FormatAmount(amount)
                    }
                }
            },
            PaymentSource = paymentSource
        };

        var request = new CreateOrderRequest
        {
            Body = body,
            PayPalRequestId = $"eshop-pay-{reference}",
            Prefer = "return=representation"
        };

        return await RunAsync("CreateOrder", true, async token =>
        {
            try
            {
                return await _client.Orders.CreateOrder(request, WriteOptions, token);
            }
            catch (ApiException<CreateOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("CreateOrder", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("CreateOrder", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal CreateOrder failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<OrderAuthorizeResponse> AuthorizeOrderAsync(int orderId, string paypalOrderId, string reference, PaymentSource? paymentSource, CancellationToken cancellationToken)
    {
        OrderAuthorizeRequest? body = null;
        if (paymentSource is not null)
        {
            body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource
                {
                    Card = paymentSource.Card,
                    Token = paymentSource.Token,
                    Paypal = paymentSource.Paypal
                }
            };
        }

        var request = new AuthorizeOrderRequest
        {
            Id = paypalOrderId,
            PayPalRequestId = $"eshop-pay-{reference}",
            Prefer = "return=representation",
            Body = body
        };

        return await RunAsync("AuthorizeOrder", true, async token =>
        {
            try
            {
                return await _client.Orders.AuthorizeOrder(request, WriteOptions, token);
            }
            catch (ApiException<AuthorizeOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("AuthorizeOrder", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("AuthorizeOrder", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal AuthorizeOrder failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PayPalOrder> GetOrderAsync(string paypalOrderId, CancellationToken cancellationToken)
    {
        var request = new GetOrderRequest { Id = paypalOrderId };
        return await RunAsync("GetOrder", false, async token =>
        {
            try
            {
                return await _client.Orders.GetOrder(request, cancellationToken: token);
            }
            catch (ApiException<GetOrderError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("GetOrder", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("GetOrder", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal GetOrder failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<CapturedPayment> CaptureAuthorizedPaymentAsync(int orderId, string authorizationId, decimal amount, string currency, string reference, CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = $"eshop-capture-{reference}",
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) },
                InvoiceId = reference,
                FinalCapture = true
            }
        };

        return await RunAsync("CaptureAuthorizedPayment", true, async token =>
        {
            try
            {
                return await _client.Payments.CaptureAuthorizedPayment(request, WriteOptions, token);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("CaptureAuthorizedPayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("CaptureAuthorizedPayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("CaptureAuthorizedPayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal CaptureAuthorizedPayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PaymentAuthorization> ReauthorizePaymentAsync(int orderId, string authorizationId, decimal amount, string currency, string reference, CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = $"eshop-reauth-{reference}",
            Prefer = "return=representation",
            Body = new ReauthorizeRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) }
            }
        };

        return await RunAsync("ReauthorizePayment", true, async token =>
        {
            try
            {
                return await _client.Payments.ReauthorizePayment(request, WriteOptions, token);
            }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("ReauthorizePayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("ReauthorizePayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("ReauthorizePayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal ReauthorizePayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PaymentAuthorization> VoidPaymentAsync(int orderId, string authorizationId, string reference, CancellationToken cancellationToken)
    {
        var request = new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = $"eshop-void-{reference}",
            Prefer = "return=representation"
        };

        return await RunAsync("VoidPayment", true, async token =>
        {
            try
            {
                return await _client.Payments.VoidPayment(request, WriteOptions, token);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("VoidPayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("VoidPayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("VoidPayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal VoidPayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<Refund> RefundCapturedPaymentAsync(string captureId, decimal amount, string currency, string customId, string paypalRequestId, string invoiceId, CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = paypalRequestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatAmount(amount) },
                CustomId = customId,
                InvoiceId = invoiceId
            }
        };

        return await RunAsync("RefundCapturedPayment", true, async token =>
        {
            try
            {
                return await _client.Payments.RefundCapturedPayment(request, WriteOptions, token);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("RefundCapturedPayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("RefundCapturedPayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("RefundCapturedPayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal RefundCapturedPayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PaymentAuthorization> GetAuthorizedPaymentAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var request = new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId };
        return await RunAsync("GetAuthorizedPayment", false, async token =>
        {
            try
            {
                return await _client.Payments.GetAuthorizedPayment(request, cancellationToken: token);
            }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("GetAuthorizedPayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("GetAuthorizedPayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("GetAuthorizedPayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal GetAuthorizedPayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<CapturedPayment> GetCapturedPaymentAsync(string captureId, CancellationToken cancellationToken)
    {
        var request = new GetCapturedPaymentRequest { CaptureId = captureId };
        return await RunAsync("GetCapturedPayment", false, async token =>
        {
            try
            {
                return await _client.Payments.GetCapturedPayment(request, cancellationToken: token);
            }
            catch (ApiException<GetCapturedPaymentError> ex)
            {
                if (ex.Error.TryGetError(out var error))
                {
                    throw ProviderError("GetCapturedPayment", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                {
                    throw RawProviderError("GetCapturedPayment", ex.StatusCode, noContent);
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("GetCapturedPayment", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal GetCapturedPayment failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PaymentTokenResponse> CreatePaymentTokenAsync(string customerId, PaymentTokenRequestCard card, string paypalRequestId, CancellationToken cancellationToken)
    {
        var request = new CreatePaymentTokenRequest
        {
            PayPalRequestId = paypalRequestId,
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card }
            }
        };

        return await RunAsync("CreatePaymentToken", true, async token =>
        {
            try
            {
                return await _client.Vault.CreatePaymentToken(request, WriteOptions, token);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                {
                    throw ProviderError("CreatePaymentToken", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("CreatePaymentToken", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal CreatePaymentToken failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task DeletePaymentTokenAsync(string vaultId, CancellationToken cancellationToken)
    {
        var request = new DeletePaymentTokenRequest { Id = vaultId };
        await RunAsync("DeletePaymentToken", true, async token =>
        {
            try
            {
                await _client.Vault.DeletePaymentToken(request, WriteOptions, token);
                return true;
            }
            catch (ApiException<DeletePaymentTokenError> ex)
            {
                if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                {
                    throw ProviderError("DeletePaymentToken", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                }
                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw RawProviderError("DeletePaymentToken", ex.StatusCode, raw);
                }
                throw new PayPalException($"PayPal DeletePaymentToken failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
            }
        }, cancellationToken);
    }

    public async Task<PaymentTokenResponse?> GetPaymentTokenAsync(string vaultId, CancellationToken cancellationToken)
    {
        var request = new GetPaymentTokenRequest { Id = vaultId };
        try
        {
            return await RunAsync("GetPaymentToken", false, async token =>
            {
                try
                {
                    return await _client.Vault.GetPaymentToken(request, cancellationToken: token);
                }
                catch (ApiException<GetPaymentTokenError> ex)
                {
                    if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
                    {
                        throw ProviderError("GetPaymentToken", ex.StatusCode, error.Name, error.Message, error.DebugId, DescribeDetails(error.Details?.Select(d => (d.Field, d.Issue, d.Description))));
                    }
                    if (ex.Error.TryGetRawError(out var raw))
                    {
                        throw RawProviderError("GetPaymentToken", ex.StatusCode, raw);
                    }
                    throw new PayPalException($"PayPal GetPaymentToken failed (HTTP {(int)ex.StatusCode}).", (int)ex.StatusCode);
                }
            }, cancellationToken);
        }
        catch (PayPalException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<SearchResponse> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken cancellationToken)
    {
        var request = new SearchTransactionsRequest
        {
            StartDate = startDate,
            EndDate = endDate,
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
            Page = page,
            PageSize = pageSize
        };

        return await RunAsync("SearchTransactions", false, async token =>
        {
            try
            {
                return await _client.TransactionSearch.SearchTransactions(request, cancellationToken: token);
            }
            catch (ApiException<RawError> ex)
            {
                throw RawProviderError("SearchTransactions", ex.StatusCode, ex.Error);
            }
        }, cancellationToken);
    }

    private async Task<T> RunAsync<T>(string operation, bool isWrite, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);

        try
        {
            return await action(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the {BudgetSeconds}s call budget", operation, TotalBudget.TotalSeconds);
            throw new PayPalException($"PayPal {operation} did not complete within {TotalBudget.TotalSeconds:0} seconds.", 504, outcomeUnknown: isWrite);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out", operation);
            throw new PayPalException($"PayPal {operation} did not respond in time.", 504, outcomeUnknown: isWrite, innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failed", operation);
            throw new PayPalException($"PayPal {operation} could not be reached.", 502, outcomeUnknown: isWrite, innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} authentication failed", operation);
            throw new PayPalException("PayPal authentication failed. Check the configured PayPal credentials.", 502, innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            var unknown = status is >= 200 and < 300;
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable response (HTTP {Status})", operation, status);
            throw new PayPalException($"PayPal {operation} returned an unreadable response.", unknown ? 502 : status, outcomeUnknown: isWrite && unknown, innerException: ex);
        }
    }

    private PayPalException ProviderError(string operation, HttpStatusCode status, string? name, string? message, string? debugId, string? details = null)
    {
        if (!string.IsNullOrWhiteSpace(details))
        {
            message = $"{message} [{details}]";
        }
        _logger.LogError("PayPal {Operation} failed with HTTP {Status}: {Name} {Message} (debug_id {DebugId})", operation, (int)status, name, message, debugId);
        return PayPalException.FromProvider(operation, status, name, message, debugId);
    }

    private static string? DescribeDetails(System.Collections.Generic.IEnumerable<(string? Field, string Issue, string? Description)>? details)
    {
        if (details is null)
        {
            return null;
        }
        var parts = details
            .Select(d => string.Join(" ", new[] { d.Field, d.Issue, d.Description }.Where(x => !string.IsNullOrWhiteSpace(x))))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToList();
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private PayPalException RawProviderError(string operation, HttpStatusCode status, RawError raw)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        string? details = null;
        try
        {
            var parsed = raw.ReadAsJson<Error>();
            if (parsed is not null)
            {
                name = parsed.Name;
                message = parsed.Message;
                debugId = parsed.DebugId;
                details = DescribeDetails(parsed.Details?.Select(d => (d.Field, d.Issue, d.Description)));
            }
        }
        catch
        {
            // Unreadable raw error body: never log the raw body because it may echo sensitive fields.
        }

        if (!string.IsNullOrWhiteSpace(details))
        {
            message = $"{message} [{details}]";
        }
        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"PayPal returned HTTP {(int)status}.";
        }

        _logger.LogError("PayPal {Operation} failed with HTTP {Status}: {Name} {Message} (debug_id {DebugId})", operation, (int)status, name, message, debugId);
        return PayPalException.FromProvider(operation, status, name, message, debugId);
    }
}
