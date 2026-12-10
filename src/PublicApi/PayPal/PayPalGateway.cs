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
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

// ---- Domain-facing shapes (no SDK types leak out of the gateway) ----

/// <summary>Raw card details. Held only in memory for the duration of one request, never persisted or logged.</summary>
public sealed class CardInput
{
    public string? Name { get; init; }
    public string Number { get; init; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string Expiry { get; init; } = string.Empty;
    public string? SecurityCode { get; init; }
    public BillingAddressInput? BillingAddress { get; init; }

    public override string ToString() => "[card redacted]";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string CountryCode { get; init; } = "US";
}

public sealed record AuthorizationResult(
    string PayPalOrderId,
    string AuthorizationId,
    string Status,
    decimal? Amount,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? CardBrand,
    string? CardLast4);

public sealed record CaptureResult(string CaptureId, string Status, decimal? Gross, decimal? Fee, decimal? Net);

public sealed record RefundResult(string RefundId, string Status, decimal? Amount);

public sealed record SavedCardResult(string TokenId, string Brand, string Last4, string Expiry);

public sealed record TransactionRow(
    string? TransactionId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? InvoiceId,
    string? CustomField,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    DateTimeOffset? Date);

public sealed record SearchPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages);

/// <summary>Why a PayPal call did not produce a usable answer.</summary>
public enum PayPalFailure
{
    /// <summary>PayPal answered and refused the request.</summary>
    Rejected,
    /// <summary>No usable answer: the write may or may not have taken effect.</summary>
    UnknownOutcome,
    /// <summary>PayPal wants the shopper to approve in a browser (3-D Secure etc). Not supported here.</summary>
    ApprovalRequired,
    /// <summary>Our credentials or configuration are wrong.</summary>
    Configuration
}

public sealed class PayPalGatewayException : Exception
{
    public PayPalFailure Failure { get; }
    public int? ProviderStatus { get; }
    public string? Code { get; }
    public string? DebugId { get; }

    public PayPalGatewayException(PayPalFailure failure, string message, int? providerStatus = null,
        string? code = null, string? debugId = null, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
        Code = code;
        DebugId = debugId;
    }

    public bool IsUnknownOutcome => Failure == PayPalFailure.UnknownOutcome;
}

public interface IPayPalGateway
{
    string Currency { get; }
    string FormatMoney(decimal amount);

    Task<string> CreateOrderAsync(int localOrderId, decimal total, string invoiceId, string requestId, CancellationToken ct);
    Task<AuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct);
    Task<AuthorizationResult?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct);
    Task<CaptureResult?> FindCaptureAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct);
    Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct);
    Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<string> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<RefundResult> RefundAsync(string captureId, decimal? amount, string requestId, string customId, CancellationToken ct);

    Task<SavedCardResult> SaveCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct);
    Task DeleteSavedCardAsync(string tokenId, CancellationToken ct);

    Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct);
}

/// <summary>
/// The only class that talks to PayPal. Every call goes through <see cref="Run{T,TError}"/>, which applies one
/// whole-call deadline and one catch ladder.
/// </summary>
public sealed class PayPalGateway : IPayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public string Currency { get; }

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        Currency = options.Value.Currency.Trim().ToUpperInvariant();
    }

    public string FormatMoney(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private Money Money(decimal amount) => new() { CurrencyCode = Currency, Value = FormatMoney(amount) };

    // ------------------------------------------------------------------ orders

    public async Task<string> CreateOrderAsync(int localOrderId, decimal total, string invoiceId, string requestId, CancellationToken ct)
    {
        var order = await Run<Order, CreateOrderError>("CreateOrder", token => _client.Orders.CreateOrder(
            new CreateOrderRequest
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
                            ReferenceId = $"order-{localOrderId}",
                            InvoiceId = invoiceId, // PayPal requires it unique per merchant account
                            CustomId = $"eshop-order-{localOrderId}",
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatMoney(total) }
                        }
                    ]
                }
            }, cancellationToken: token), ReadTypedError, ct);

        if (string.IsNullOrEmpty(order.Id))
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal returned an order without an id.");
        return order.Id;
    }

    public async Task<AuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, CardInput? card, string? vaultId,
        string requestId, CancellationToken ct)
    {
        CardRequest cardRequest;
        if (!string.IsNullOrEmpty(vaultId))
        {
            cardRequest = new CardRequest { VaultId = vaultId };
        }
        else if (card is not null)
        {
            cardRequest = new CardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress)
            };
        }
        else
        {
            throw new ArgumentException("Either card details or a vault id are required.");
        }

        var response = await Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", token => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                }
            }, cancellationToken: token), ReadTypedError, ct);

        // A shopper-approval round trip (3-D Secure etc.) is out of scope: stop rather than build one.
        if (response.Status == OrderStatus.PayerActionRequired ||
            (response.Links?.Any(l => l.Rel is "payer-action" or "approve") ?? false))
        {
            throw new PayPalGatewayException(PayPalFailure.ApprovalRequired,
                "PayPal requires the shopper to approve this payment in a browser (payer action required). " +
                "This integration does not support that round trip.");
        }

        var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null)
        {
            throw new PayPalGatewayException(PayPalFailure.Rejected,
                $"PayPal did not authorize the payment (order status {response.Status?.Value ?? "unknown"}).");
        }

        var cardInfo = response.PaymentSource?.Card;
        return new AuthorizationResult(
            response.Id ?? payPalOrderId,
            auth.Id,
            auth.Status?.Value ?? "UNKNOWN",
            ParseMoney(auth.Amount?.Value),
            ParseDate(auth.CreateTime),
            ParseDate(auth.ExpirationTime),
            cardInfo?.Brand?.Value,
            cardInfo?.LastDigits);
    }

    /// <summary>Settles an unknown AuthorizeOrder outcome by reading the PayPal order.</summary>
    public async Task<AuthorizationResult?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Run<Order, GetOrderError>("GetOrder", token => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, cancellationToken: token), ReadTypedError, ct);

        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null) return null;
        var card = order.PaymentSource?.Card;
        return new AuthorizationResult(payPalOrderId, auth.Id, auth.Status?.Value ?? "UNKNOWN",
            ParseMoney(auth.Amount?.Value), ParseDate(auth.CreateTime), ParseDate(auth.ExpirationTime),
            card?.Brand?.Value, card?.LastDigits);
    }

    /// <summary>Settles an unknown capture outcome: the capture id PayPal holds for this order, if any.</summary>
    public async Task<CaptureResult?> FindCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Run<Order, GetOrderError>("GetOrder", token => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, cancellationToken: token), ReadTypedError, ct);
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        if (cap?.Id is null) return null;
        return new CaptureResult(cap.Id, cap.Status?.Value ?? "UNKNOWN",
            ParseMoney(cap.SellerReceivableBreakdown?.GrossAmount.Value) ?? ParseMoney(cap.Amount?.Value),
            ParseMoney(cap.SellerReceivableBreakdown?.PaypalFee?.Value),
            ParseMoney(cap.SellerReceivableBreakdown?.NetAmount?.Value));
    }

    // --------------------------------------------------------------- payments

    public async Task<AuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            token => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token),
            ReadTypedError, ct);
        return ToAuthorization(a, authorizationId);
    }

    public async Task<AuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
            token => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = Money(amount) }
            }, cancellationToken: token), ReadTypedError, ct);
        return ToAuthorization(a, authorizationId);
    }

    public async Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
            token => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true }
            }, cancellationToken: token), ReadTypedError, ct);
        return ToCapture(c);
    }

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
            token => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId },
                cancellationToken: token), ReadTypedError, ct);
        return ToCapture(c);
    }

    public async Task<string> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, VoidPaymentError>("VoidPayment",
            token => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, cancellationToken: token), ReadTypedError, ct);
        return a.Status?.Value ?? AuthorizationStatus.Voided.Value;
    }

    public async Task<RefundResult> RefundAsync(string captureId, decimal? amount, string requestId, string customId, CancellationToken ct)
    {
        var r = await Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment",
            token => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId, // the real idempotency key
                Prefer = "return=representation",
                Body = amount is null
                    ? new RefundRequest { CustomId = customId }
                    : new RefundRequest { Amount = Money(amount.Value), CustomId = customId }
            }, cancellationToken: token), ReadTypedError, ct);

        if (string.IsNullOrEmpty(r.Id))
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal returned a refund without an id.");
        return new RefundResult(r.Id, r.Status?.Value ?? "UNKNOWN", ParseMoney(r.Amount?.Value));
    }

    // ------------------------------------------------------------------ vault

    public async Task<SavedCardResult> SaveCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct)
    {
        var customer = new Customer { MerchantCustomerId = merchantCustomerId };

        var setup = await Run<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
            token => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId + "-s",
                Body = new SetupTokenRequest
                {
                    Customer = customer,
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: token), ReadVaultError, ct);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired ||
            (setup.Links?.Any(l => l.Rel is "approve" or "payer-action") ?? false))
        {
            throw new PayPalGatewayException(PayPalFailure.ApprovalRequired,
                "PayPal requires the shopper to approve saving this card in a browser (payer action required). " +
                "This integration does not support that round trip.");
        }
        if (string.IsNullOrEmpty(setup.Id))
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal returned a setup token without an id.");

        var pt = await Run<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
            token => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId + "-p",
                Body = new PaymentTokenRequest
                {
                    Customer = customer,
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: token), ReadVaultError, ct);

        if (string.IsNullOrEmpty(pt.Id))
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal returned a payment token without an id.");

        var c = pt.PaymentSource?.Card;
        var s = setup.PaymentSource?.Card;
        return new SavedCardResult(
            pt.Id,
            c?.Brand?.Value ?? s?.Brand?.Value ?? "UNKNOWN",
            c?.LastDigits ?? s?.LastDigits ?? LastDigits(card.Number),
            c?.Expiry ?? s?.Expiry ?? card.Expiry);
    }

    public async Task DeleteSavedCardAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async token =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: token);
                return true;
            }, ReadVaultError, ct);
        }
        catch (PayPalGatewayException ex) when (ex.ProviderStatus == 404)
        {
            // Already gone at PayPal: the goal state.
        }
    }

    // ---------------------------------------------------------------- reporting

    public async Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct)
    {
        var r = await RunRaw<SearchResponse>("SearchTransactions", token => _client.TransactionSearch.SearchTransactions(
            new SearchTransactionsRequest
            {
                StartDate = Rfc3339(start),
                EndDate = Rfc3339(end),
                Page = page,
                PageSize = pageSize,
                Fields = "transaction_info"
            }, cancellationToken: token), ct);

        var rows = (r.TransactionDetails ?? [])
            .Select(d => d.TransactionInfo)
            .Where(i => i is not null)
            .Select(i => new TransactionRow(
                i!.TransactionId,
                i.PaypalReferenceId,
                i.PaypalReferenceIdType?.Value,
                i.InvoiceId,
                i.CustomField,
                i.TransactionEventCode,
                i.TransactionStatus,
                ParseMoney(i.TransactionAmount?.Value),
                i.TransactionAmount?.CurrencyCode,
                ParseMoney(i.FeeAmount?.Value),
                ParseDate(i.TransactionInitiationDate)))
            .ToList();
        return new SearchPage(rows, r.Page ?? page, r.TotalPages ?? 1);
    }

    private static string Rfc3339(DateTimeOffset d) =>
        d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------- error ladder

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, string? Issue = null);

    // Issue + field only: the offending "value" is never copied, it could echo card data.
    private static string? Issue(IReadOnlyList<ErrorDetails>? d) =>
        d?.FirstOrDefault() is { } x ? $"{x.Issue}{(x.Field is null ? "" : " at " + x.Field)}" : null;

    private static ErrInfo? ReadTypedError(object error) => error switch
    {
        CreateOrderError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        AuthorizeOrderError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        GetOrderError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        GetAuthorizedPaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        ReauthorizePaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        CaptureAuthorizedPaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        GetCapturedPaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        VoidPaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        RefundCapturedPaymentError e => e.TryGetError(out var x) ? new(x.Name, x.Message, x.DebugId, Issue(x.Details)) : null,
        _ => null
    };

    private static ErrInfo? ReadVaultError(object error) => error switch
    {
        CreateSetupTokenError e => e.TryGetErrorPaymentMethodTokens(out var x) ? new(x.Name, x.Message, x.DebugId) : null,
        CreatePaymentTokenError e => e.TryGetErrorPaymentMethodTokens(out var x) ? new(x.Name, x.Message, x.DebugId) : null,
        DeletePaymentTokenError e => e.TryGetErrorPaymentMethodTokens(out var x) ? new(x.Name, x.Message, x.DebugId) : null,
        _ => null
    };

    private async Task<T> Run<T, TError>(string operation, Func<CancellationToken, Task<T>> call,
        Func<object, ErrInfo?> readError, CancellationToken ct) where TError : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        var started = Environment.TickCount64;
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded in {ElapsedMs} ms", operation, Environment.TickCount64 - started);
            return result;
        }
        catch (ApiException<TError> ex)
        {
            ErrInfo? info = null;
            try { info = readError(ex.Error!); } catch (Exception) { /* body shape is best effort */ }
            throw Rejected(operation, (int)ex.StatusCode, info, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                _logger.LogError("PayPal {Operation} returned an unreadable success body (HTTP {Status})", operation, (int)ex.StatusCode);
                throw new PayPalGatewayException(PayPalFailure.UnknownOutcome,
                    "PayPal answered, but the answer could not be read; the outcome is unknown.", (int)ex.StatusCode, inner: ex);
            }
            throw Rejected(operation, (int)ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Rejected(operation, (int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} had no usable response: {Kind}", operation, ex.GetType().Name);
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome,
                "PayPal did not answer in time or could not be reached; the outcome is unknown.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials missing or rejected", operation);
            throw new PayPalGatewayException(PayPalFailure.Configuration,
                "PayPal credentials are missing or were rejected; contact the operator.", inner: ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded the {Budget}s call budget", operation, CallBudget.TotalSeconds);
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome,
                "PayPal did not answer within the allowed time; the outcome is unknown.", inner: ex);
        }
    }

    /// <summary>Case B operations (<see cref="PayPalServerSdk.Core.ErrorResponse.RawError"/>).</summary>
    private async Task<T> RunRaw<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex)
        {
            throw Rejected(operation, (int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal did not answer; try again.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PayPalGatewayException(PayPalFailure.Configuration,
                "PayPal credentials are missing or were rejected; contact the operator.", inner: ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal did not answer in time.", inner: ex);
        }
    }

    private PayPalGatewayException Rejected(string operation, int status, ErrInfo? info, Exception inner)
    {
        // The PayPal debug id is the correlation id to quote to PayPal support.
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Code} debug_id={DebugId}",
            operation, status, info?.Name, info?.DebugId);

        if (status is 401 or 403)
        {
            return new PayPalGatewayException(PayPalFailure.Configuration,
                "PayPal rejected this application's credentials or permissions; contact the operator.",
                status, info?.Name, info?.DebugId, inner);
        }
        var message = info is null
            ? $"PayPal refused the request (HTTP {status})."
            : $"PayPal refused the request: {info.Name} - {info.Message}{(info.Issue is null ? "" : " [" + info.Issue + "]")} (debug id {info.DebugId}).";
        // Only a definite refusal (4xx other than 408/409/425/429) proves PayPal did not act. A 409
        // (e.g. PREVIOUS_REQUEST_IN_PROGRESS), 429 or 5xx may mean the first send took effect, so those are
        // reported as unknown outcomes and settled by re-reading / re-sending under the same request id.
        var definite = status is >= 400 and < 500 && status is not (408 or 409 or 425 or 429);
        return new PayPalGatewayException(definite ? PayPalFailure.Rejected : PayPalFailure.UnknownOutcome,
            message, status, info?.Name, info?.DebugId, inner);
    }

    // ---------------------------------------------------------------- mapping

    private static AuthorizationResult ToAuthorization(PaymentAuthorization a, string fallbackId) => new(
        string.Empty,
        a.Id ?? fallbackId,
        a.Status?.Value ?? "UNKNOWN",
        ParseMoney(a.Amount?.Value),
        ParseDate(a.CreateTime),
        ParseDate(a.ExpirationTime),
        null,
        null);

    private static CaptureResult ToCapture(CapturedPayment c) => new(
        c.Id ?? throw new PayPalGatewayException(PayPalFailure.UnknownOutcome, "PayPal returned a capture without an id."),
        c.Status?.Value ?? "UNKNOWN",
        ParseMoney(c.SellerReceivableBreakdown?.GrossAmount.Value) ?? ParseMoney(c.Amount?.Value),
        ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value),
        ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value));

    private static PayPalServerSdk.Models.Address? ToAddress(BillingAddressInput? a) => a is null
        ? null
        : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = a.AddressLine1,
            AddressLine2 = a.AddressLine2,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode
        };

    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseDate(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string LastDigits(string number)
    {
        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : digits;
    }
}
