using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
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

public record CardInput(string Name, string Number, string Expiry, string SecurityCode, BillingAddressInput? BillingAddress);

public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

public record AuthorizationInfo(string Id, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt);

public record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);

public record RefundInfo(string Id, string? Status, decimal? Amount);

public record PayPalOrderSnapshot(string Id, string? Status, bool PayerActionRequired,
    AuthorizationInfo? Authorization, CaptureInfo? Capture, string? CardBrand, string? CardLastDigits);

public record SetupTokenInfo(string Id, string? Status, bool PayerActionRequired);

public record PaymentTokenInfo(string Id, string? CustomerId, string? Brand, string? LastDigits, string? Expiry);

public record TransactionRecord(string? TransactionId, string? ReferenceId, string? InvoiceId, string? CustomField,
    string? EventCode, string? Status, decimal? Amount, string? Currency, string? InitiatedAt);

public record TransactionPage(IReadOnlyList<TransactionRecord> Transactions, int Page, int TotalPages);

internal record ErrInfo(string? Name, string? Message, string? DebugId, string? Issues);

/// <summary>
/// The only place that talks to PayPal, and always through the PayPal Server SDK.
/// Translates every SDK failure into a <see cref="PaymentException"/> with a caller-safe message.
/// </summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    // ---------------------------------------------------------------- orders

    /// <summary>Creates a PayPal order (intent AUTHORIZE) paid by card. Exactly one of <paramref name="card"/> / <paramref name="vaultId"/>.</summary>
    public Task<PayPalOrderSnapshot> CreateCardOrderAsync(string requestId, decimal amount, string invoiceId, string customId,
        CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = card is not null
            ? new CardRequest
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress)
            }
            : new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };

        var request = new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown { CurrencyCode = _settings.Currency, Value = Money2(amount) },
                        InvoiceId = invoiceId,
                        CustomId = customId
                    }
                },
                PaymentSource = new PaymentSource { Card = cardRequest }
            }
        };

        return Run("CreateOrder", async () =>
        {
            var order = await _client.Orders.CreateOrder(request, cancellationToken: ct);
            return Snapshot(order.Id, order.Status, order.PurchaseUnits, order.PaymentSource?.Card, order.Links);
        }, (CreateOrderError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<PayPalOrderSnapshot> AuthorizeOrderAsync(string paypalOrderId, string requestId, CancellationToken ct)
    {
        return Run("AuthorizeOrder", async () =>
        {
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation
            }, cancellationToken: ct);
            return Snapshot(r.Id, r.Status, r.PurchaseUnits, r.PaymentSource?.Card, r.Links);
        }, (AuthorizeOrderError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<PayPalOrderSnapshot> GetOrderAsync(string paypalOrderId, CancellationToken ct)
    {
        return Run("GetOrder", async () =>
        {
            var r = await _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct);
            return Snapshot(r.Id, r.Status, r.PurchaseUnits, r.PaymentSource?.Card, r.Links);
        }, (GetOrderError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    // -------------------------------------------------------------- payments

    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        return Run("GetAuthorizedPayment", async () =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.ToString(), ParseMoney(a.Amount),
                ParseTime(a.ExpirationTime), ParseTime(a.CreateTime));
        }, (GetAuthorizedPaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        return Run("ReauthorizePayment", async () =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = _settings.Currency, Value = Money2(amount) } }
            }, cancellationToken: ct);
            return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.ToString(), ParseMoney(a.Amount),
                ParseTime(a.ExpirationTime), ParseTime(a.CreateTime));
        }, (ReauthorizePaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        return Run("VoidPayment", async () =>
        {
            var a = await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation
            }, cancellationToken: ct);
            return new AuthorizationInfo(a?.Id ?? authorizationId, a?.Status?.ToString() ?? "VOIDED", ParseMoney(a?.Amount),
                ParseTime(a?.ExpirationTime), ParseTime(a?.CreateTime));
        }, (VoidPaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        return Run("CaptureAuthorizedPayment", async () =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = _settings.Currency, Value = Money2(amount) },
                    FinalCapture = true
                }
            }, cancellationToken: ct);
            return ToCapture(c.Id, c.Status?.ToString(), c.Amount, c.SellerReceivableBreakdown);
        }, (CaptureAuthorizedPaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        return Run("GetCapturedPayment", async () =>
        {
            var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
            return ToCapture(c.Id ?? captureId, c.Status?.ToString(), c.Amount, c.SellerReceivableBreakdown);
        }, (GetCapturedPaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestId, CancellationToken ct)
    {
        return Run("RefundCapturedPayment", async () =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = new Money { CurrencyCode = _settings.Currency, Value = Money2(amount) } }
            }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered the refund without an id.", unknownOutcome: true),
                r.Status?.ToString(), ParseMoney(r.Amount));
        }, (RefundCapturedPaymentError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    public Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        return Run("GetRefund", async () =>
        {
            var r = await _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? refundId, r.Status?.ToString(), ParseMoney(r.Amount));
        }, (GetRefundError e) => Info(e.TryGetError(out var x) ? x : null, e));
    }

    // ----------------------------------------------------------------- vault

    public Task<SetupTokenInfo> CreateSetupTokenAsync(string requestId, CardInput card, string? payPalCustomerId,
        string merchantCustomerId, CancellationToken ct)
    {
        return Run("CreateSetupToken", async () =>
        {
            var r = await _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new SetupTokenRequest
                {
                    Customer = payPalCustomerId is not null
                        ? new Customer { Id = payPalCustomerId }
                        : new Customer { MerchantCustomerId = merchantCustomerId },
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
            }, cancellationToken: ct);
            var status = r.Status?.ToString();
            var challenge = r.Status is not null && r.Status == PaymentTokenStatus.PayerActionRequired
                            || r.Links?.Any(l => string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase)
                                                 || string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
            return new SetupTokenInfo(r.Id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered the card save without an id.", unknownOutcome: true),
                status, challenge);
        }, (CreateSetupTokenError e) => InfoV(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null, e));
    }

    public Task<PaymentTokenInfo> CreatePaymentTokenFromSetupAsync(string requestId, string setupTokenId, string? payPalCustomerId,
        string merchantCustomerId, CancellationToken ct)
    {
        return Run("CreatePaymentToken", async () =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = payPalCustomerId is not null
                        ? new Customer { Id = payPalCustomerId }
                        : new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setupTokenId, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, cancellationToken: ct);
            var card = r.PaymentSource?.Card;
            return new PaymentTokenInfo(
                r.Id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered the card save without an id.", unknownOutcome: true),
                r.Customer?.Id, card?.Brand?.ToString(), card?.LastDigits, card?.Expiry);
        }, (CreatePaymentTokenError e) => InfoV(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null, e));
    }

    public Task<bool> DeletePaymentTokenAsync(string vaultId, CancellationToken ct)
    {
        return Run("DeletePaymentToken", async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: ct);
            return true;
        }, (DeletePaymentTokenError e) => InfoV(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null, e));
    }

    // ---------------------------------------------------- transaction search

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = Rfc3339(start),
                EndDate = Rfc3339(end),
                Page = page,
                PageSize = 500,
                Fields = "transaction_info"
            }, cancellationToken: ct);

            var list = new List<TransactionRecord>();
            foreach (var d in r.TransactionDetails ?? Array.Empty<TransactionDetails>())
            {
                var t = d.TransactionInfo;
                if (t is null) continue;
                list.Add(new TransactionRecord(t.TransactionId, t.PaypalReferenceId, t.InvoiceId, t.CustomField,
                    t.TransactionEventCode, t.TransactionStatus,
                    decimal.TryParse(t.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null,
                    t.TransactionAmount?.CurrencyCode, t.TransactionInitiationDate));
            }
            return new TransactionPage(list, r.Page ?? page, r.TotalPages ?? 1);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal SearchTransactions failed with HTTP {Status}: {Body}", (int)ex.StatusCode, Truncate(ex.Error.ReadAsString()));
            throw Translate("SearchTransactions", ex.StatusCode, new ErrInfo(null, "PayPal rejected the transaction search.", null, null), ex);
        }
        catch (Exception ex) when (ex is not PaymentException && ex is not OperationCanceledException)
        {
            throw TranslateTransport("SearchTransactions", ex);
        }
    }

    // ------------------------------------------------------------- plumbing

    private async Task<T> Run<T, TErr>(string operation, Func<Task<T>> call, Func<TErr, ErrInfo> info) where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (PaymentException)
        {
            throw;
        }
        catch (ApiException<TErr> ex)
        {
            var i = info(ex.Error);
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} {Issues} debug_id={DebugId}",
                operation, (int)ex.StatusCode, i.Name, i.Issues, i.DebugId);
            throw Translate(operation, ex.StatusCode, i, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw TranslateTransport(operation, ex);
        }
    }

    private PaymentException TranslateTransport(string operation, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogWarning("PayPal {Operation} returned an unreadable body (HTTP {Status}).", operation, (int)rde.StatusCode);
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                return ok
                    ? new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered but the response could not be read; the outcome is unknown. Repeat the request.", unknownOutcome: true, inner: ex)
                    : Translate(operation, rde.StatusCode, new ErrInfo(null, "PayPal rejected the request.", null, null), ex);
            case SdkTimeoutException:
                _logger.LogWarning("PayPal {Operation} timed out.", operation);
                return new PaymentException(504, "PAYPAL_TIMEOUT", "PayPal did not answer in time; the outcome is unknown. Repeat the request.", unknownOutcome: true, inner: ex);
            case SdkConnectionException:
                _logger.LogWarning("PayPal {Operation} connection failure: {Type}", operation, ex.InnerException?.GetType().Name);
                return new PaymentException(502, "PAYPAL_UNREACHABLE", "PayPal could not be reached; the outcome is unknown. Repeat the request.", unknownOutcome: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError("PayPal credentials were not accepted ({Operation}).", operation);
                return new PaymentException(502, "PAYPAL_AUTH", "The payment provider rejected this application's credentials.", inner: ex);
            case ApiException api:
                return Translate(operation, api.StatusCode, new ErrInfo(null, "PayPal rejected the request.", null, null), ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling PayPal {Operation}.", operation);
                return new PaymentException(502, "PAYPAL_FAILURE", "Unexpected failure talking to the payment provider.", unknownOutcome: true, inner: ex);
        }
    }

    private static PaymentException Translate(string operation, HttpStatusCode status, ErrInfo i, Exception inner)
    {
        var code = i.Issues?.Split(',')[0] ?? i.Name ?? $"PAYPAL_{(int)status}";
        var text = i.Message ?? "PayPal rejected the request.";
        var detail = string.IsNullOrEmpty(i.Issues) ? text : $"{text} ({i.Issues})";
        var message = i.DebugId is null ? detail : $"{detail} [paypal debug_id {i.DebugId}]";
        var s = (int)status;
        // 401/403: OUR credentials; 429: OUR quota; 5xx / unknown: provider side. None of these is the caller's fault.
        if (s is 401 or 403) return new PaymentException(502, "PAYPAL_AUTH", "The payment provider rejected this application's credentials.", i.DebugId, i.Issues, inner: inner);
        if (s == 429) return new PaymentException(503, "PAYPAL_THROTTLED", "The payment provider is throttling requests; try again shortly.", i.DebugId, i.Issues, inner: inner);
        if (s == 409) return new PaymentException(409, code, message, i.DebugId, i.Issues, inner: inner);
        if (s == 404) return new PaymentException(404, code, message, i.DebugId, i.Issues, inner: inner);
        if (s is >= 400 and < 500) return new PaymentException(422, code, message, i.DebugId, i.Issues, inner: inner);
        return new PaymentException(502, code, $"The payment provider failed ({operation}). {message}", i.DebugId, i.Issues, unknownOutcome: true, inner: inner);
    }

    private static ErrInfo Info(Error? e, ApiError wrapper)
    {
        if (e is not null)
            return new ErrInfo(e.Name, e.Message, e.DebugId,
                e.Details is { Count: > 0 } ? string.Join(",", e.Details.Select(d => d.Issue)) : null);
        return Raw(wrapper);
    }

    private static ErrInfo InfoV(ErrorPaymentMethodTokens? e, ApiError wrapper)
    {
        if (e is not null)
            return new ErrInfo(e.Name, e.Message, e.DebugId,
                e.Details is { Count: > 0 } ? string.Join(",", e.Details.Select(d => d.Issue)) : null);
        return Raw(wrapper);
    }

    private static ErrInfo Raw(ApiError wrapper)
    {
        // Body did not match the typed shape (or was empty): only the status is meaningful.
        return new ErrInfo(null, null, null, null);
    }

    private PayPalOrderSnapshot Snapshot(string? id, OrderStatus? status, IReadOnlyList<PurchaseUnit>? units, CardResponse? card,
        IReadOnlyList<LinkDescription>? links)
    {
        var payments = units?.Select(u => u.Payments).FirstOrDefault(p => p is not null);
        var auth = payments?.Authorizations?.FirstOrDefault();
        var cap = payments?.Captures?.FirstOrDefault();
        var challenge = status is not null && status == OrderStatus.PayerActionRequired
                        || links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
        return new PayPalOrderSnapshot(
            id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered the order without an id.", unknownOutcome: true),
            status?.ToString(), challenge,
            auth?.Id is null ? null : new AuthorizationInfo(auth.Id, auth.Status?.ToString(), ParseMoney(auth.Amount), ParseTime(auth.ExpirationTime), ParseTime(auth.CreateTime)),
            cap?.Id is null ? null : ToCapture(cap.Id, cap.Status?.ToString(), cap.Amount, cap.SellerReceivableBreakdown),
            card?.Brand?.ToString(), card?.LastDigits);
    }

    private static CaptureInfo ToCapture(string? id, string? status, Money? amount, SellerReceivableBreakdown? b)
        => new(id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE", "PayPal answered the capture without an id.", unknownOutcome: true),
            status, ParseMoney(amount), ParseMoney(b?.PaypalFee), ParseMoney(b?.NetAmount));

    private static Address ToAddress(BillingAddressInput? a) => new()
    {
        AddressLine1 = a?.AddressLine1,
        AddressLine2 = a?.AddressLine2,
        AdminArea2 = a?.City,
        AdminArea1 = a?.State,
        PostalCode = a?.PostalCode,
        CountryCode = string.IsNullOrWhiteSpace(a?.CountryCode) ? "US" : a!.CountryCode!.Trim().ToUpperInvariant()
    };

    public static string Money2(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);

    public static string Rfc3339(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(Money? m)
        => m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static DateTimeOffset? ParseTime(string? s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
}
