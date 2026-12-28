using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ProviderError(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

/// <summary>
/// The only class that talks to the PayPal Server SDK. Bounds every call, and translates every SDK failure into a
/// <see cref="PaymentException"/> with a caller-safe message (never an SDK type name, URL, or request body).
/// </summary>
public sealed class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _settings = settings.Value;
        _log = log;
    }

    public string Currency => _settings.Currency;

    // ---- Orders ---------------------------------------------------------------------------------------------

    public Task<Order> CreateOrder(string requestId, string amountWire, string invoiceId, string customId, string description) =>
        Run("CreateOrder", true, ct => _client.Orders.CreateOrder(new CreateOrderRequest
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
                        Amount = new AmountWithBreakdown { CurrencyCode = _settings.Currency, Value = amountWire },
                        InvoiceId = invoiceId,
                        CustomId = customId,
                        Description = description
                    }
                ]
            }
        }, cancellationToken: ct), (CreateOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string paypalOrderId, string requestId, CardRequest card) =>
        Run("AuthorizeOrder", true, ct => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = paypalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
            }
        }, cancellationToken: ct), (AuthorizeOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<Order> GetOrder(string paypalOrderId) =>
        Run("GetOrder", false, ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            (GetOrderError e) => e.TryGetError(out var x) ? From(x) : null);

    // ---- Payments -------------------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId) =>
        Run("GetAuthorizedPayment", false, ct => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PaymentAuthorization> Reauthorize(string authorizationId, string requestId, string amountWire) =>
        Run("ReauthorizePayment", true, ct => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = new PayPalServerSdk.Models.Money { CurrencyCode = _settings.Currency, Value = amountWire } }
        }, cancellationToken: ct), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<CapturedPayment> Capture(string authorizationId, string requestId, string invoiceId) =>
        Run("CaptureAuthorizedPayment", true, ct => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest { FinalCapture = true, InvoiceId = invoiceId }
        }, cancellationToken: ct), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<CapturedPayment> GetCapture(string captureId) =>
        Run("GetCapturedPayment", false, ct => _client.Payments.GetCapturedPayment(
                new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<PaymentAuthorization> Void(string authorizationId, string requestId) =>
        Run("VoidPayment", true, ct => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, cancellationToken: ct), (VoidPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<Refund> RefundCapture(string captureId, string requestId, string amountWire, string customId) =>
        Run("RefundCapturedPayment", true, ct => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = new PayPalServerSdk.Models.Money { CurrencyCode = _settings.Currency, Value = amountWire },
                CustomId = customId
            }
        }, cancellationToken: ct), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? From(x) : null);

    public Task<Refund> GetRefund(string refundId) =>
        Run("GetRefund", false, ct => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            (GetRefundError e) => e.TryGetError(out var x) ? From(x) : null);

    // ---- Vault ----------------------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, string vaultCustomerId, PaymentTokenRequestCard card) =>
        Run("CreatePaymentToken", true, ct => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                Customer = new Customer { MerchantCustomerId = vaultCustomerId }
            }
        }, cancellationToken: ct), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);

    /// <summary>Every token of a vault customer (all pages). PayPal caps a customer at 50 tokens (10 pages of 5).</summary>
    public async Task<IReadOnlyList<PaymentTokenResponse>> ListPaymentTokens(string vaultCustomerId)
    {
        var all = new List<PaymentTokenResponse>();
        for (var page = 1; page <= 10; page++)
        {
            var p = page;
            var res = await Run("ListCustomerPaymentTokens", false, ct => _client.Vault.ListCustomerPaymentTokens(
                    new ListCustomerPaymentTokensRequest { CustomerId = vaultCustomerId, Page = p, PageSize = 5, TotalRequired = true },
                    cancellationToken: ct),
                (ListCustomerPaymentTokensError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);
            if (res.PaymentTokens is { Count: > 0 } items) all.AddRange(items);
            if (res.TotalPages is not int totalPages || p >= totalPages || res.PaymentTokens is null or { Count: 0 }) break;
        }
        return all;
    }

    public Task DeletePaymentToken(string paymentTokenId) =>
        Run<object?, DeletePaymentTokenError>("DeletePaymentToken", true, async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = paymentTokenId }, cancellationToken: ct);
            return null;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null);

    // ---- Transaction search ---------------------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize, CancellationToken budget) =>
        Run("SearchTransactions", false, ct => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = start,
            EndDate = end,
            Page = page,
            PageSize = pageSize,
            BalanceAffectingRecordsOnly = "N",
            Fields = "transaction_info"
        }, cancellationToken: ct), (RawError e) => new ProviderError(null, Truncate(e.ReadAsString()), null, Array.Empty<string>()), budget);

    // ---- plumbing -------------------------------------------------------------------------------------------

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static ProviderError From(PayPalServerSdk.Models.Error e) =>
        new(e.Name, e.Message, e.DebugId,
            e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).ToArray() ?? Array.Empty<string>());

    private static ProviderError From(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.DebugId,
            e.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).ToArray() ?? Array.Empty<string>());

    /// <summary>
    /// One bounded call. Reads link the caller's token; writes run on the budget alone so a hang-up cannot cut a write
    /// PayPal is already carrying out (its retry then finds the record).
    /// </summary>
    private async Task<T> Run<T, TErr>(string op, bool write, Func<CancellationToken, Task<T>> call, Func<TErr, ProviderError?> read,
        CancellationToken caller = default)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var pe = read(ex.Error);
            _log.LogWarning("PayPal {Operation} refused: status {Status} name {Name} debug_id {DebugId} issues {Issues}",
                op, (int)ex.StatusCode, pe?.Name, pe?.DebugId, pe is null ? "" : string.Join(',', pe.Issues));
            throw Translate(op, (int)ex.StatusCode, pe, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogWarning("PayPal {Operation} returned an unreadable body (status {Status})", op, status);
            if (status is >= 200 and < 300)
                throw new PaymentException(502, $"PayPal's answer to {op} could not be read; the outcome is unknown.", FailureKind.Unknown, "PROVIDER_UNREADABLE", providerStatus: status, inner: ex);
            throw Translate(op, status, null, ex);
        }
        catch (ApiException ex)
        {
            _log.LogWarning("PayPal {Operation} failed: status {Status}", op, (int)ex.StatusCode);
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogWarning("PayPal {Operation} timed out", op);
            throw new PaymentException(504, $"PayPal did not answer {op} in time; the outcome is unknown.", FailureKind.Unknown, "PROVIDER_TIMEOUT", inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning("PayPal {Operation} connection failure", op);
            throw new PaymentException(502, $"PayPal could not be reached for {op}; the outcome is unknown.", FailureKind.Unknown, "PROVIDER_UNREACHABLE", inner: ex);
        }
        catch (AuthSchemeException ex) when (ex.InnerException is SdkConnectionException)
        {
            _log.LogWarning("PayPal token endpoint unreachable for {Operation}", op);
            throw new PaymentException(502, "The payment provider could not be reached to authenticate.", FailureKind.Provider, "PROVIDER_UNREACHABLE", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal credentials were not accepted for {Operation}", op);
            throw new PaymentException(502, "The payment provider is not available (merchant credentials).", FailureKind.Provider, "PROVIDER_AUTH", inner: ex);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            _log.LogWarning("PayPal {Operation} exceeded the call budget", op);
            throw new PaymentException(504, $"PayPal did not finish {op} within the call budget; the outcome is unknown.", FailureKind.Unknown, "PROVIDER_TIMEOUT");
        }
    }

    private static PaymentException Translate(string op, int status, ProviderError? pe, Exception inner)
    {
        var issues = pe?.Issues ?? Array.Empty<string>();
        var detail = pe?.Message is { Length: > 0 } m ? $" ({m})" : "";
        var code = issues.Count > 0 ? issues[0] : pe?.Name;
        if (status is 401 or 403)
            return new PaymentException(502, "The payment provider rejected the merchant credentials.", FailureKind.Provider, "PROVIDER_AUTH", pe?.DebugId, status, issues, inner);
        if (status == 429)
            return new PaymentException(503, "The payment provider is temporarily throttling requests.", FailureKind.Provider, "PROVIDER_THROTTLED", pe?.DebugId, status, issues, inner);
        if (status >= 500)
            return new PaymentException(502, $"The payment provider failed {op}; the outcome is unknown.", FailureKind.Unknown, "PROVIDER_ERROR", pe?.DebugId, status, issues, inner);
        var http = status == 409 ? 409 : 422;
        return new PaymentException(http, $"PayPal refused {op}{detail}.", FailureKind.Rejected, code, pe?.DebugId, status, issues, inner);
    }
}
