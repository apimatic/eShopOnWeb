using System;
using System.Collections.Generic;
using System.Linq;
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
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ErrorInfo(string? Name, string? Message, string? DebugId);

/// <summary>
/// The only place that talks to PayPal. Every call goes through <see cref="Run{T,TError}"/>, which bounds the
/// whole call with one deadline and turns every SDK failure into a <see cref="PaymentException"/>.
/// Card data only ever travels inside the request objects built here; nothing is logged from them.
/// </summary>
public sealed class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public string Currency => _options.Currency;
    public TimeSpan? ReauthorizeAfter => _options.ReauthorizeAfterMinutes is { } m ? TimeSpan.FromMinutes(m) : null;

    // ---- Orders ---------------------------------------------------------------------------------

    public Task<PayPalServerSdk.Models.Order> CreateOrder(string requestId, string amount, string customId) =>
        Run<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", true,
            ct => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            Amount = new AmountWithBreakdown { CurrencyCode = _options.Currency, Value = amount },
                            CustomId = customId,
                        }
                    ]
                }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string paypalOrderId, string requestId, CardRequest card) =>
        Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", true,
            ct => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
                }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalServerSdk.Models.Order> GetOrder(string paypalOrderId) =>
        Run<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", false,
            ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    // ---- Payments -------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId) =>
        Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", false,
            ct => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task<CapturedPayment> Capture(string authorizationId, string requestId, string amount) =>
        Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", true,
            ct => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = _options.Currency, Value = amount },
                    FinalCapture = true,
                }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, Describe(x), x.DebugId) : null);

    public Task<CapturedPayment> GetCapture(string captureId) =>
        Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", false,
            ct => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task<PaymentAuthorization> Reauthorize(string authorizationId, string requestId, string amount) =>
        Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", true,
            ct => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = _options.Currency, Value = amount } }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, Describe(x), x.DebugId) : null);

    public Task<PaymentAuthorization> Void(string authorizationId, string requestId) =>
        Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", true,
            ct => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, Describe(x), x.DebugId) : null);

    public Task<Refund> RefundCapture(string captureId, string requestId, string customId, string amount) =>
        Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", true,
            ct => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = _options.Currency, Value = amount },
                    CustomId = customId,
                }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? new ErrorInfo(x.Name, Describe(x), x.DebugId) : null);

    // ---- Vault ----------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, PaymentTokenRequestCard card, Customer customer) =>
        Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", true,
            ct => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                    Customer = customer,
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task<CustomerVaultPaymentTokensResponse> ListPaymentTokens(string customerId, int page) =>
        Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens", false,
            ct => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
            {
                CustomerId = customerId,
                Page = page,
                PageSize = 5,
                TotalRequired = true,
            }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task<PaymentTokenResponse> GetPaymentToken(string tokenId) =>
        Run<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", false,
            ct => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    public Task DeletePaymentToken(string tokenId) =>
        Run<bool, DeletePaymentTokenError>("DeletePaymentToken", true,
            async ct => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct); return true; },
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId) : null);

    // ---- Reporting ------------------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize) =>
        Run<SearchResponse, RawError>("SearchTransactions", false,
            ct => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = pageSize,
                BalanceAffectingRecordsOnly = "N",
            }, cancellationToken: ct),
            e => new ErrorInfo(null, null, null));

    // ---- plumbing -------------------------------------------------------------------------------

    private async Task<T> Run<T, TError>(string operation, bool write, Func<CancellationToken, Task<T>> call, Func<TError, ErrorInfo?> read)
        where TError : class
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_options.CallBudgetSeconds));
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} ({Kind}) succeeded", operation, write ? "write" : "read");
            return result;
        }
        catch (ApiException<TError> ex)
        {
            var info = read(ex.Error);
            throw Translate(operation, (int)ex.StatusCode, info, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", operation, status);
            if (status is >= 200 and < 300)
                throw new PaymentException(502, "PayPal returned a response that could not be processed; the outcome is unknown.", true, null, ex);
            throw Translate(operation, status, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out", operation);
            throw new PaymentException(504, "PayPal did not answer in time; the outcome is unknown.", true, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failure", operation);
            throw new PaymentException(502, "PayPal could not be reached; the outcome is unknown.", true, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: our credentials were rejected or are not configured", operation);
            throw new PaymentException(502, "The payment provider is unavailable.", false, null, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "PayPal {Operation} exceeded its time budget", operation);
            throw new PaymentException(504, "PayPal did not answer in time; the outcome is unknown.", true, null, ex);
        }
    }

    private PaymentException Translate(string operation, int status, ErrorInfo? info, Exception inner)
    {
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId}", operation, status, info?.Name, info?.DebugId);
        var detail = string.IsNullOrWhiteSpace(info?.Message) ? "" : $" ({info!.Name}: {info.Message})";
        return status switch
        {
            401 or 403 => new PaymentException(502, "The payment provider is unavailable.", false, info?.DebugId, inner),
            429 => new PaymentException(503, "The payment provider is busy; try again shortly.", false, info?.DebugId, inner),
            404 => new PaymentException(404, $"PayPal could not find the referenced resource{detail}.", false, info?.DebugId, inner),
            >= 400 and < 500 => new PaymentException(status, $"PayPal rejected the request{detail}.", false, info?.DebugId, inner),
            _ => new PaymentException(502, $"PayPal failed to process the request{detail}; the outcome may be unknown.", true, info?.DebugId, inner),
        };
    }

    private static string? Describe(Error e)
    {
        var issues = e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).ToList();
        return issues is { Count: > 0 } ? $"{e.Message} [{string.Join(",", issues)}]" : e.Message;
    }
}
