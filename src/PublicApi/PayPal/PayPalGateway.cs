using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// The only place that talks to the PayPal Server SDK. Every method bounds the call with a total budget
/// and converts the SDK's exception family into a single <see cref="PayPalFailure"/>.
/// Logs operation, ids and PayPal's correlation id (debug_id) — never request bodies or card data.
/// </summary>
public class PayPalGateway
{
    /// <summary>Whole-call budget (the SDK's own Timeout is per attempt).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(40);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---- Orders ----------------------------------------------------------------------------------

    public Task<PayPalServerSdk.Models.Order> CreateAuthorizedOrderAsync(string requestId, string currency, string amount,
        string customId, CardRequest card)
        => Run("CreateOrder", ct => _client.Orders.CreateOrder(new CreateOrderRequest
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
                        ReferenceId = "default",
                        CustomId = customId,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amount }
                    }
                ],
                PaymentSource = new PaymentSource { Card = card }
            }
        }, cancellationToken: ct), (CreateOrderError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string paypalOrderId, string requestId, CardRequest card)
        => Run("AuthorizeOrder", ct => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = paypalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
            }
        }, cancellationToken: ct), (AuthorizeOrderError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<PayPalServerSdk.Models.Order> GetOrderAsync(string paypalOrderId)
        => Run("GetOrder", ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            (GetOrderError e) => e.TryGetError(out var x) ? Info(x) : null);

    // ---- Payments --------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId)
        => Run("GetAuthorizedPayment", ct => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, string requestId, string currency, string amount)
        => Run("ReauthorizePayment", ct => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = amount } }
        }, cancellationToken: ct), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<CapturedPayment> CaptureAsync(string authorizationId, string requestId, string currency, string amount, string invoiceNote)
        => Run("CaptureAuthorizedPayment", ct => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = amount },
                FinalCapture = true,
                NoteToPayer = invoiceNote
            }
        }, cancellationToken: ct), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<CapturedPayment> GetCaptureAsync(string captureId)
        => Run("GetCapturedPayment", ct => _client.Payments.GetCapturedPayment(
                new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<PaymentAuthorization> VoidAsync(string authorizationId, string requestId)
        => Run("VoidPayment", ct => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, cancellationToken: ct), (VoidPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<Refund> RefundAsync(string captureId, string requestId, string currency, string amount, string customId)
        => Run("RefundCapturedPayment", ct => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = amount },
                CustomId = customId
            }
        }, cancellationToken: ct), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<Refund> GetRefundAsync(string refundId)
        => Run("GetRefund", ct => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            (GetRefundError e) => e.TryGetError(out var x) ? Info(x) : null);

    // ---- Vault -----------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentTokenAsync(string requestId, string merchantCustomerId, PaymentTokenRequestCard card)
        => Run("CreatePaymentToken", ct => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card }
            }
        }, cancellationToken: ct), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public Task DeletePaymentTokenAsync(string tokenId)
        => Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    // ---- Reporting -------------------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactionsAsync(string start, string end, int page, int pageSize)
        => Run("SearchTransactions", ct => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = start,
            EndDate = end,
            Page = page,
            PageSize = pageSize,
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N"
        }, cancellationToken: ct), (RawError e) => RawInfo(e));

    // ---- plumbing --------------------------------------------------------------------------------

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo Info(PayPalServerSdk.Models.Error e)
        => new(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());

    private static ErrInfo Info(ErrorPaymentMethodTokens e)
        => new(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());

    private static ErrInfo? RawInfo(RawError e) => null;

    private Task<T> Run<T, TError>(string operation, Func<CancellationToken, Task<T>> call, Func<TError, ErrInfo?> read)
        => RunCore(operation, call, read);

    private async Task<T> RunCore<T, TError>(string operation, Func<CancellationToken, Task<T>> call, Func<TError, ErrInfo?> read)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded", operation);
            return result;
        }
        catch (ApiException<TError> ex)
        {
            var info = read(ex.Error);
            var failure = new PayPalFailure(operation, (int)ex.StatusCode, info?.Name,
                info?.Message ?? $"PayPal answered HTTP {(int)ex.StatusCode}", info?.DebugId,
                info?.Issues ?? Array.Empty<string>(), outcomeUnknown: (int)ex.StatusCode >= 500, ex);
            _logger.LogWarning("PayPal {Operation} failed: status={Status} name={Name} issues={Issues} debug_id={DebugId}",
                operation, failure.Status, failure.Name, string.Join(",", failure.Issues), failure.DebugId);
            throw failure;
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogWarning("PayPal {Operation} returned an unreadable body: status={Status}", operation, (int)ex.StatusCode);
            throw new PayPalFailure(operation, (int)ex.StatusCode, null, "PayPal returned a response that could not be processed.",
                null, Array.Empty<string>(), outcomeUnknown: ok || (int)ex.StatusCode >= 500, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed: status={Status}", operation, (int)ex.StatusCode);
            throw new PayPalFailure(operation, (int)ex.StatusCode, null, $"PayPal answered HTTP {(int)ex.StatusCode}", null,
                Array.Empty<string>(), (int)ex.StatusCode >= 500, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out", operation);
            throw new PayPalFailure(operation, null, null, "PayPal did not answer in time.", null, Array.Empty<string>(), true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failure", operation);
            throw new PayPalFailure(operation, null, null, "PayPal could not be reached.", null, Array.Empty<string>(), true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials missing or rejected", operation);
            throw new PayPalFailure(operation, 401, null, "The merchant's PayPal credentials are missing or were rejected.", null,
                Array.Empty<string>(), false, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the call budget", operation);
            throw new PayPalFailure(operation, null, null, "PayPal did not answer within the allowed time.", null,
                Array.Empty<string>(), true, ex);
        }
    }
}
