using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What the provider said about a failure; identity fields only, never request data.</summary>
internal readonly record struct ProviderError(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

/// <summary>
/// The one place that talks to PayPal, always through the PayPal Server SDK. Every call goes through <see cref="Call{T,TError}"/>,
/// which turns every SDK failure into a <see cref="PaymentException"/> with a caller-safe message.
/// Write operations take the real PayPalRequestId member so a resend (the SDK's or ours) is deduplicated by PayPal.
/// </summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    private const string Representation = "return=representation";

    // ---------------- Orders ----------------

    public Task<PayPalServerSdk.Models.Order> CreateOrderAsync(OrderRequest body, string requestId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder",
            () => _client.Orders.CreateOrder(new CreateOrderRequest { Body = body, PayPalRequestId = requestId, Prefer = Representation }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string paypalOrderId, string requestId, CancellationToken ct) =>
        Call<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder",
            () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest { Id = paypalOrderId, PayPalRequestId = requestId, Prefer = Representation }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PayPalServerSdk.Models.Order> GetOrderAsync(string paypalOrderId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder",
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    // ---------------- Payments ----------------

    public Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Call<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, Money amount, string requestId, CancellationToken ct) =>
        Call<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
            () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = amount }
            }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PaymentAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Call<PaymentAuthorization, VoidPaymentError>("VoidPayment",
            () => _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Representation }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<CapturedPayment> CaptureAsync(string authorizationId, Money amount, string requestId, CancellationToken ct) =>
        Call<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
            () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { Amount = amount, FinalCapture = true }
            }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<CapturedPayment> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Call<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PayPalServerSdk.Models.Refund> RefundAsync(string captureId, Money amount, string customId, string requestId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment",
            () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = amount, CustomId = customId }
            }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    public Task<PayPalServerSdk.Models.Refund> GetRefundAsync(string refundId, CancellationToken ct) =>
        Call<PayPalServerSdk.Models.Refund, GetRefundError>("GetRefund",
            () => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            e => ReadError(e.TryGetError(out var x) ? x : null), ct);

    // ---------------- Vault ----------------

    public Task<SetupTokenResponse> CreateSetupTokenAsync(SetupTokenRequest body, string requestId, CancellationToken ct) =>
        Call<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
            () => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest { Body = body, PayPalRequestId = requestId }, cancellationToken: ct),
            e => ReadError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    public Task<PaymentTokenResponse> CreatePaymentTokenAsync(PaymentTokenRequest body, string requestId, CancellationToken ct) =>
        Call<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
            () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId }, cancellationToken: ct),
            e => ReadError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    public Task<PaymentTokenResponse> GetPaymentTokenAsync(string tokenId, CancellationToken ct) =>
        Call<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken",
            () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
            e => ReadError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    public Task DeletePaymentTokenAsync(string tokenId, CancellationToken ct) =>
        Call<bool, DeletePaymentTokenError>("DeletePaymentToken",
            async () => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct); return true; },
            e => ReadError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);

    /// <summary>All vaulted tokens of a customer (every page the vault allows). <c>Complete</c> is false when the vault's page cap cut the list short.</summary>
    public async Task<(IReadOnlyList<PaymentTokenResponse> Tokens, bool Complete)> ListCustomerTokensAsync(string customerId, CancellationToken ct)
    {
        const int pageSize = 5, maxPages = 10;
        var all = new List<PaymentTokenResponse>();
        int? total = null;
        for (var page = 1; page <= maxPages; page++)
        {
            var response = await Call<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens",
                () => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PageSize = pageSize,
                    TotalRequired = true
                }, cancellationToken: ct),
                e => ReadError(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct);
            total ??= response.TotalItems;
            var items = response.PaymentTokens ?? Array.Empty<PaymentTokenResponse>();
            all.AddRange(items);
            if (items.Count < pageSize || (response.TotalPages is { } tp && page >= tp))
                return (all, true);
        }
        return (all, total is null || all.Count >= total);
    }

    // ---------------- Reporting ----------------

    public async Task<(SearchResponse Response, string? Note)> SearchTransactionsAsync(string start, string end, int page, int pageSize, CancellationToken ct)
    {
        try
        {
            var response = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = pageSize
            }, cancellationToken: ct);
            return (response, null);
        }
        catch (ApiException<RawError> ex)
        {
            // PayPal's reporting lags live activity: a range it has no data for yet is answered as a 404 whose body says so
            // (NO_DATA_FOUND, or "Data for the given start date is not available"). That is an empty window, not a failure.
            string body;
            try { body = ex.Error.ReadAsString(); } catch (Exception) { body = string.Empty; }
            if ((int)ex.StatusCode == 404 && (body.Contains("NO_DATA_FOUND", StringComparison.OrdinalIgnoreCase)
                                              || body.Contains("not available", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("PayPal SearchTransactions has no data yet for {Start}..{End}", start, end);
                return (new SearchResponse { TransactionDetails = Array.Empty<TransactionDetails>(), Page = page, TotalPages = 0, TotalItems = 0 },
                    $"PayPal reports no data available yet for {start}..{end} (its reporting lags live activity by up to a few hours); the window is treated as empty.");
            }
            throw Translate(ex.StatusCode, null, "SearchTransactions", ex);
        }
        catch (SdkException ex)
        {
            throw MapTransport(ex, "SearchTransactions");
        }
    }

    // ---------------- plumbing ----------------

    private static ProviderError? ReadError(Error? e) => e is null ? null :
        new ProviderError(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());

    private static ProviderError? ReadError(ErrorPaymentMethodTokens? e) => e is null ? null :
        new ProviderError(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? new List<string>());

    private async Task<T> Call<T, TError>(string op, Func<Task<T>> call, Func<TError, ProviderError?> read, CancellationToken ct)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw Translate(ex.StatusCode, read(ex.Error), op, ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw MapTransport(ex, op);
        }
    }

    private PaymentException MapTransport(Exception ex, string op)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                {
                    var status = (int)rde.StatusCode;
                    _logger.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status})", op, status);
                    return status is >= 200 and < 300
                        ? new PaymentException(502, "provider_unreadable_response", "PayPal answered but the response could not be processed; the outcome is unknown.", outcomeUnknown: true, inner: ex)
                        : Translate(rde.StatusCode, null, op, ex);
                }
            case SdkTimeoutException:
                _logger.LogError("PayPal {Operation} timed out", op);
                return new PaymentException(504, "provider_timeout", "PayPal did not answer in time; the outcome is unknown.", outcomeUnknown: true, inner: ex);
            case SdkConnectionException:
                _logger.LogError("PayPal {Operation} could not be reached or read", op);
                return new PaymentException(502, "provider_unreachable", "PayPal could not be reached; the outcome is unknown.", outcomeUnknown: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError("PayPal {Operation} failed to authenticate with the configured merchant credentials", op);
                return new PaymentException(502, "provider_auth_failed", "The payment provider is unavailable.", inner: ex);
            case ApiException api:
                return Translate(api.StatusCode, null, op, ex);
            default:
                _logger.LogError("PayPal {Operation} failed unexpectedly ({Type})", op, ex.GetType().Name);
                return new PaymentException(502, "provider_error", "The payment provider failed unexpectedly.", outcomeUnknown: true, inner: ex);
        }
    }

    /// <summary>
    /// One mapping from provider status to caller outcome: our credentials/quota/5xx are the provider being unavailable
    /// (502/503); a rejection of the caller's request keeps its 4xx so the caller can act on it.
    /// </summary>
    private PaymentException Translate(System.Net.HttpStatusCode statusCode, ProviderError? e, string op, Exception inner)
    {
        var status = (int)statusCode;
        var debugId = e?.DebugId;
        var issues = e?.Issues ?? Array.Empty<string>();
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} {Issues} debug_id={DebugId}", op, status, e?.Name, string.Join(",", issues), debugId);

        var detail = e?.Message ?? "the request was rejected";
        var issueText = issues.Count > 0 ? $" ({string.Join(", ", issues)})" : string.Empty;
        return status switch
        {
            401 or 403 => new PaymentException(502, "provider_auth_failed", "The payment provider is unavailable.", debugId, issues, inner: inner),
            429 => new PaymentException(503, "provider_rate_limited", "The payment provider is busy; try again shortly.", debugId, issues, inner: inner),
            404 => new PaymentException(404, "provider_not_found", $"PayPal could not find the referenced record: {detail}{issueText}", debugId, issues, inner: inner),
            409 => new PaymentException(409, "provider_conflict", $"PayPal refused the request in its current state: {detail}{issueText}", debugId, issues, inner: inner),
            >= 400 and < 500 => new PaymentException(status == 400 ? 400 : 422, "provider_rejected", $"PayPal rejected the request: {detail}{issueText}", debugId, issues, inner: inner),
            _ => new PaymentException(502, "provider_error", "The payment provider failed; the outcome may be unknown.", debugId, issues, outcomeUnknown: true, inner: inner)
        };
    }
}
