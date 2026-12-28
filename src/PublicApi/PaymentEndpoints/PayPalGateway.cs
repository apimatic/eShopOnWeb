using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record CardInput(string? Name, string Number, string Expiry, string SecurityCode, AddressInput? BillingAddress);
public record AddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

public record AuthInfo(string PayPalOrderId, string? OrderStatus, string? AuthorizationId, string? AuthorizationStatus,
    DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public record CaptureInfo(string Id, string? Status, decimal? Gross, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string? Status, decimal? Amount);
public record VaultInfo(string TokenId, string? CustomerId, string Brand, string Last4, string? Expiry);
public record TxnRow(string? TransactionId, string? ReferenceId, string? InvoiceId, string? CustomField, string? EventCode,
    string? Status, decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? Date);
public record TxnPage(IReadOnlyList<TxnRow> Rows, int Page, int TotalPages, string? LastRefreshed);

/// <summary>
/// The only place that talks to PayPal. Every call goes through the PayPal Server SDK; failures are turned into
/// <see cref="PayPalCallException"/> carrying PayPal's own error identity. Card data is copied straight into the SDK
/// request record and never logged or retained.
/// </summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency!.Trim().ToUpperInvariant();

    public static string Fmt(decimal v) => decimal.Round(v, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? Dec(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? Ts(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private Money Money(decimal v) => new() { CurrencyCode = Currency, Value = Fmt(v) };

    private static string? Issues(IEnumerable<string>? issues)
    {
        var list = issues?.Where(i => !string.IsNullOrEmpty(i)).Take(5).ToList();
        return list is { Count: > 0 } ? string.Join(",", list) : null;
    }

    private static Address? ToAddress(AddressInput? a) => a is null || string.IsNullOrWhiteSpace(a.CountryCode) ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode!.Trim().ToUpperInvariant(),
    };

    /// <summary>
    /// Runs one SDK call and converts every failure the SDK can raise into a PayPalCallException.
    /// <paramref name="read"/> pulls PayPal's error identity out of the operation's typed error.
    /// </summary>
    private async Task<T> Send<T, TErr>(string op, Func<Task<T>> call, Func<TErr, (string Name, string Message, string DebugId, string? Issues)?> read)

    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var info = read(ex.Error);
            var status = (int)ex.StatusCode;
            string msg = info?.Message ?? "PayPal rejected the request";
            RawError? raw = ex.Error as RawError;
            if (raw is null && ex.Error is ApiError ae) ae.TryGetRawError(out raw);
            if (info is null && raw is not null)
            {
                var body = raw.ReadAsString();
                msg = body.Length > 300 ? body[..300] : body;
            }
            _logger.LogWarning("PayPal {Operation} returned HTTP {Status} {ErrorName} debug_id={DebugId} issues={Issues}",
                op, status, info?.Name, info?.DebugId, info?.Issues);
            throw new PayPalCallException(op, status, msg, info?.Name, info?.DebugId, info?.Issues, outcomeUnknown: false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            var is2xx = status is >= 200 and < 300;
            _logger.LogWarning("PayPal {Operation} answered HTTP {Status} with an unreadable body", op, status);
            throw new PayPalCallException(op, status, "PayPal answered with a response that could not be processed",
                null, null, null, outcomeUnknown: is2xx, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning("PayPal {Operation} got no usable response ({Type})", op, ex.GetType().Name);
            throw new PayPalCallException(op, 0, "PayPal did not answer in time", null, null, null, outcomeUnknown: true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were refused or missing during {Operation}", op);
            throw new PayPalCallException(op, 401, "PayPal credentials are missing or were refused", null, null, null, outcomeUnknown: false, ex);
        }
    }

    private static (string, string, string, string?)? E(Error e) =>
        (e.Name, e.Message, e.DebugId, Issues(e.Details?.Select(d => d.Issue)));
    private static (string, string, string, string?)? E(ErrorPaymentMethodTokens e) =>
        (e.Name, e.Message, e.DebugId, Issues(e.Details?.Select(d => d.Issue)));

    // ---------------------------------------------------------------- vault

    public async Task<VaultInfo> VaultCardAsync(string merchantCustomerId, string? existingCustomerId, CardInput card, string requestKey, CancellationToken ct)
    {
        var customer = existingCustomerId is not null
            ? new Customer { Id = existingCustomerId }
            : new Customer { MerchantCustomerId = merchantCustomerId };

        var setup = await Send<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", () => _client.Vault.CreateSetupToken(
            new CreateSetupTokenRequest
            {
                PayPalRequestId = requestKey + "-s",
                Body = new SetupTokenRequest
                {
                    Customer = existingCustomerId is not null ? customer : null,
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress),
                        },
                    },
                },
            }, cancellationToken: ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? E(x) : null);

        if (setup.Id is null)
            throw new PayPalCallException("CreateSetupToken", 502, "PayPal returned no setup token", null, null, null, false);
        if (setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new PayPalCallException("CreateSetupToken", 409,
                "PayPal requires the shopper to approve this card in a browser (PAYER_ACTION_REQUIRED); this API supports direct card payments only",
                "PAYER_ACTION_REQUIRED", null, null, false);

        var token = await Send<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestKey + "-p",
                Body = new PaymentTokenRequest
                {
                    Customer = customer,
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken },
                    },
                },
            }, cancellationToken: ct), e => e.TryGetErrorPaymentMethodTokens(out var x) ? E(x) : null);

        if (token.Id is null)
            throw new PayPalCallException("CreatePaymentToken", 502, "PayPal returned no payment token", null, null, null, false);
        var c = token.PaymentSource?.Card;
        var brand = c?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value ?? "UNKNOWN";
        var last4 = c?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? card.Number[^4..];
        return new VaultInfo(token.Id, token.Customer?.Id ?? setup.Customer?.Id, brand, last4, c?.Expiry ?? setup.PaymentSource?.Card?.Expiry ?? card.Expiry);
    }

    public Task DeleteTokenAsync(string tokenId, CancellationToken ct) =>
        Send<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? E(x) : null);

    // ---------------------------------------------------------------- orders / authorization

    public async Task<(string Id, string? Status)> CreateOrderAsync(decimal total, string customId, string requestId, CancellationToken ct)
    {
        var order = await Send<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", () => _client.Orders.CreateOrder(
            new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = new[]
                    {
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Fmt(total) },
                        },
                    },
                },
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        if (order.Id is null)
            throw new PayPalCallException("CreateOrder", 502, "PayPal returned no order id", null, null, null, false);
        return (order.Id, order.Status?.Value);
    }

    public async Task<AuthInfo> AuthorizeAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct)
    {
        var source = new OrderAuthorizeRequestPaymentSource
        {
            Card = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Name = card!.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = ToAddress(card.BillingAddress),
                },
        };
        var r = await Send<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest { PaymentSource = source },
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        var a = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return new AuthInfo(payPalOrderId, r.Status?.Value, a?.Id, a?.Status?.Value, Ts(a?.CreateTime), Ts(a?.ExpirationTime));
    }

    /// <summary>The "find" step: what PayPal itself holds for this order.</summary>
    public async Task<AuthInfo> GetOrderAuthAsync(string payPalOrderId, CancellationToken ct)
    {
        var o = await Send<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", () => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        var a = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return new AuthInfo(payPalOrderId, o.Status?.Value, a?.Id, a?.Status?.Value, Ts(a?.CreateTime), Ts(a?.ExpirationTime));
    }

    public async Task<(string? Status, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt)> GetAuthorizationAsync(string authId, CancellationToken ct)
    {
        var a = await Send<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        return (a.Status?.Value, Ts(a.CreateTime), Ts(a.ExpirationTime));
    }

    public async Task<AuthInfo> ReauthorizeAsync(string authId, decimal amount, string requestId, CancellationToken ct)
    {
        var a = await Send<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(
            new ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = Money(amount) },
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        return new AuthInfo("", null, a.Id ?? authId, a.Status?.Value, Ts(a.CreateTime), Ts(a.ExpirationTime));
    }

    // ---------------------------------------------------------------- capture / void / refund

    public async Task<CaptureInfo> CaptureAsync(string authId, decimal amount, string requestId, CancellationToken ct)
    {
        var c = await Send<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true },
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        var info = new CaptureInfo(c.Id ?? "", c.Status?.Value, Dec(c.SellerReceivableBreakdown?.GrossAmount.Value),
            Dec(c.SellerReceivableBreakdown?.PaypalFee?.Value), Dec(c.SellerReceivableBreakdown?.NetAmount?.Value));
        if (string.IsNullOrEmpty(info.Id)) return info;
        // The capture response is the source of truth for fee/net; fall back to a read if the response was thin.
        return info.Fee is null || info.Net is null ? await GetCaptureAsync(info.Id, ct) : info;
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Send<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", () => _client.Payments.GetCapturedPayment(
            new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        return new CaptureInfo(c.Id ?? captureId, c.Status?.Value, Dec(c.SellerReceivableBreakdown?.GrossAmount.Value) ?? Dec(c.Amount?.Value),
            Dec(c.SellerReceivableBreakdown?.PaypalFee?.Value), Dec(c.SellerReceivableBreakdown?.NetAmount?.Value));
    }

    /// <summary>The "find" step for a capture whose answer was lost: the capture PayPal recorded on the order.</summary>
    public async Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var o = await Send<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", () => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        var cap = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => c.Id is not null);
        return cap?.Id is null ? null : await GetCaptureAsync(cap.Id, ct);
    }

    public Task VoidAsync(string authId, string requestId, CancellationToken ct) =>
        Send<bool, VoidPaymentError>("VoidPayment", async () =>
        {
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = requestId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetError(out var x) ? E(x) : null);

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string customId, string requestId, CancellationToken ct)
    {
        var r = await Send<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = Money(amount), CustomId = customId },
            }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        return new RefundInfo(r.Id ?? "", r.Status?.Value, Dec(r.Amount?.Value));
    }

    public async Task<RefundInfo?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct)
    {
        var o = await Send<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", () => _client.Orders.GetOrder(
            new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct), e => e.TryGetError(out var x) ? E(x) : null);
        var r = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(x => x.CustomId == customId && x.Id is not null);
        return r is null ? null : new RefundInfo(r.Id!, r.Status?.Value, Dec(r.Amount?.Value));
    }

    // ---------------------------------------------------------------- reporting

    public async Task<TxnPage> SearchAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var r = await Send<SearchResponse, RawError>("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(
            new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page,
                BalanceAffectingRecordsOnly = "N",
            }, cancellationToken: ct), _ => null);
        var rows = (r.TransactionDetails ?? Array.Empty<TransactionDetails>()).Select(d => d.TransactionInfo).Where(t => t is not null)
            .Select(t => new TxnRow(t!.TransactionId, t.PaypalReferenceId, t.InvoiceId, t.CustomField, t.TransactionEventCode,
                t.TransactionStatus, Dec(t.TransactionAmount?.Value), t.TransactionAmount?.CurrencyCode, Dec(t.FeeAmount?.Value),
                Ts(t.TransactionInitiationDate))).ToList();
        return new TxnPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
    }
}
