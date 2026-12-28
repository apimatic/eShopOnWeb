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

// ---- provider-neutral DTOs used by the payment service -------------------------------------------

public sealed record CardInput(string Name, string Number, string Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);
public sealed record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string CountryCode);

public sealed record AuthorizationInfo(string PayPalOrderId, string AuthorizationId, string Status,
    DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Brand, string? LastDigits);
public sealed record CaptureInfo(string CaptureId, string Status, decimal Gross, decimal? Fee, decimal? Net, DateTimeOffset? At);
public sealed record RefundInfo(string RefundId, string Status, decimal Amount, string? CustomId);
public sealed record VaultedCard(string TokenId, string? Brand, string? LastDigits, string? Expiry, string? Name);
public sealed record TransactionRow(string TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt);
public sealed record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages, int TotalItems);

public interface IPayPalGateway
{
    Task<string> CreateOrderAsync(string requestId, decimal amount, string currency, string reference, CancellationToken ct);
    Task<AuthorizationInfo> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct);
    Task<AuthorizationInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct);
    Task<(string Status, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt)?> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct);
    Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, CancellationToken ct);
    Task<(string AuthorizationId, DateTimeOffset? ExpiresAt, string Status)> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct);
    Task VoidAsync(string requestId, string authorizationId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string requestId, string captureId, string customId, decimal amount, string currency, CancellationToken ct);
    Task<RefundInfo?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct);
    Task<VaultedCard> VaultCardAsync(string requestId, CardInput card, CancellationToken ct);
    Task<bool> VaultTokenExistsAsync(string tokenId, CancellationToken ct);
    Task DeleteVaultTokenAsync(string tokenId, CancellationToken ct);
    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct);
}

/// <summary>The only class that talks to PayPal. Translates every SDK failure to <see cref="PayPalException"/>.</summary>
public sealed class PayPalGateway : IPayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------ orders

    public async Task<string> CreateOrderAsync(string requestId, decimal amount, string currency, string reference, CancellationToken ct)
    {
        var order = await Call("CreateOrder", () => _client.Orders.CreateOrder(new CreateOrderRequest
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
                        ReferenceId = reference,
                        CustomId = reference,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = FormatMoney(amount) }
                    }
                ]
            }
        }, cancellationToken: ct), ReadError<CreateOrderError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);
        return order.Id ?? throw new PayPalException(PayPalFailure.Unavailable, "PayPal returned an order without an id.");
    }

    public async Task<AuthorizationInfo> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        CardRequest cardRequest = vaultId is not null
            ? new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = card.BillingAddress is null ? null : ToAddress(card.BillingAddress)
            };

        var response = await Call("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
            }
        }, cancellationToken: ct), ReadError<AuthorizeOrderError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);

        if (response.Status == OrderStatus.PayerActionRequired || HasPayerAction(response.Links))
            throw new PayPalException(PayPalFailure.ShopperActionRequired,
                "PayPal requires the shopper to approve this payment in a browser (e.g. 3-D Secure); this API does not support an approval round-trip.");

        var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null)
            throw new PayPalException(PayPalFailure.Rejected,
                $"PayPal did not authorize the order (status {response.Status?.Value ?? "unknown"}).");
        var card2 = response.PaymentSource?.Card;
        return new AuthorizationInfo(payPalOrderId, auth.Id, auth.Status?.Value ?? "UNKNOWN", ParseTime(auth.CreateTime),
            ParseTime(auth.ExpirationTime), card2?.Brand?.Value, card2?.LastDigits);
    }

    public async Task<AuthorizationInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await GetOrderOrNull(payPalOrderId, ct);
        var auth = order?.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null) return null;
        return new AuthorizationInfo(payPalOrderId, auth.Id, auth.Status?.Value ?? "UNKNOWN", ParseTime(auth.CreateTime), ParseTime(auth.ExpirationTime), null, null);
    }

    public async Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await GetOrderOrNull(payPalOrderId, ct);
        var cap = order?.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => c.Id is not null);
        if (cap is null) return null;
        var gross = cap.SellerReceivableBreakdown?.GrossAmount ?? cap.Amount;
        return new CaptureInfo(cap.Id!, cap.Status?.Value ?? "UNKNOWN", gross is null ? 0m : ParseMoney(gross.Value),
            ParseMoneyOrNull(cap.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoneyOrNull(cap.SellerReceivableBreakdown?.NetAmount?.Value),
            ParseTime(cap.CreateTime));
    }

    public async Task<RefundInfo?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct)
    {
        var order = await GetOrderOrNull(payPalOrderId, ct);
        var refund = order?.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? [])
            .FirstOrDefault(r => string.Equals(r.CustomId, customId, StringComparison.Ordinal) && r.Id is not null);
        return refund is null ? null : new RefundInfo(refund.Id!, refund.Status?.Value ?? "UNKNOWN", ParseMoneyOrNull(refund.Amount?.Value) ?? 0m, refund.CustomId);
    }

    private async Task<Order?> GetOrderOrNull(string payPalOrderId, CancellationToken ct)
    {
        try
        {
            return await Call("GetOrder", () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
                ReadError<GetOrderError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: false);
        }
        catch (PayPalException ex) when (ex.Failure == PayPalFailure.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------------------ payments

    public async Task<(string Status, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt)?> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        try
        {
            var a = await Call("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(
                    new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
                ReadError<GetAuthorizedPaymentError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: false);
            return (a.Status?.Value ?? "UNKNOWN", ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
        }
        catch (PayPalException ex) when (ex.Failure == PayPalFailure.NotFound)
        {
            return null;
        }
    }

    public async Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct)
    {
        var c = await Call("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatMoney(amount) },
                FinalCapture = true
            }
        }, cancellationToken: ct), ReadError<CaptureAuthorizedPaymentError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);

        var gross = c.SellerReceivableBreakdown?.GrossAmount ?? c.Amount;
        return new CaptureInfo(c.Id ?? throw new PayPalException(PayPalFailure.Unavailable, "PayPal returned a capture without an id."),
            c.Status?.Value ?? "UNKNOWN", gross is null ? amount : ParseMoney(gross.Value),
            ParseMoneyOrNull(c.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoneyOrNull(c.SellerReceivableBreakdown?.NetAmount?.Value),
            ParseTime(c.CreateTime));
    }

    public async Task<(string AuthorizationId, DateTimeOffset? ExpiresAt, string Status)> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct)
    {
        var a = await Call("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = FormatMoney(amount) } }
        }, cancellationToken: ct), ReadError<ReauthorizePaymentError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);
        return (a.Id ?? authorizationId, ParseTime(a.ExpirationTime), a.Status?.Value ?? "UNKNOWN");
    }

    public async Task VoidAsync(string requestId, string authorizationId, CancellationToken ct)
    {
        try
        {
            await Call("VoidPayment", () => _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId
            }, cancellationToken: ct), ReadError<VoidPaymentError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);
        }
        catch (PayPalException ex) when (ex.InnerException is ResponseDeserializationException rde
                                         && (int)rde.StatusCode is >= 200 and < 300)
        {
            // A bodiless 2xx: confirm the void through the authorization's own state.
            var state = await GetAuthorizationAsync(authorizationId, ct);
            if (state?.Status != AuthorizationStatus.Voided.Value) throw;
        }
    }

    public async Task<RefundInfo> RefundAsync(string requestId, string captureId, string customId, decimal amount, string currency, CancellationToken ct)
    {
        var r = await Call("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatMoney(amount) },
                CustomId = customId
            }
        }, cancellationToken: ct), ReadError<RefundCapturedPaymentError>(e => e.TryGetError(out var v) ? FromError(v) : null), write: true);
        return new RefundInfo(r.Id ?? throw new PayPalException(PayPalFailure.Unavailable, "PayPal returned a refund without an id."),
            r.Status?.Value ?? "UNKNOWN", ParseMoneyOrNull(r.Amount?.Value) ?? amount, r.CustomId ?? customId);
    }

    // ------------------------------------------------------------------------------ vault

    public async Task<VaultedCard> VaultCardAsync(string requestId, CardInput card, CancellationToken ct)
    {
        var setup = await Call("CreateSetupToken", () => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
        {
            PayPalRequestId = requestId + "-setup",
            Body = new SetupTokenRequest
            {
                PaymentSource = new SetupTokenRequestPaymentSource
                {
                    Card = new SetupTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = card.BillingAddress is null ? null : ToAddress(card.BillingAddress)
                    }
                }
            }
        }, cancellationToken: ct), ReadError<CreateSetupTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromTokenError(v) : null), write: true);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired || HasPayerAction(setup.Links))
            throw new PayPalException(PayPalFailure.ShopperActionRequired,
                "PayPal requires the shopper to approve saving this card in a browser; this API does not support an approval round-trip.");
        if (setup.Id is null)
            throw new PayPalException(PayPalFailure.Unavailable, "PayPal returned a setup token without an id.");

        var token = await Call("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId + "-token",
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                }
            }
        }, cancellationToken: ct), ReadError<CreatePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromTokenError(v) : null), write: true);

        var c = token.PaymentSource?.Card;
        return new VaultedCard(token.Id ?? throw new PayPalException(PayPalFailure.Unavailable, "PayPal returned a payment token without an id."),
            c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name);
    }

    public async Task<bool> VaultTokenExistsAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Call("GetPaymentToken", () => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
                ReadError<GetPaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromTokenError(v) : null), write: false);
            return true;
        }
        catch (PayPalException ex) when (ex.Failure == PayPalFailure.NotFound)
        {
            return false;
        }
    }

    public async Task DeleteVaultTokenAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Call("DeletePaymentToken", async () =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
                return true;
            }, ReadError<DeletePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromTokenError(v) : null), write: true);
        }
        catch (PayPalException ex) when (ex.Failure == PayPalFailure.NotFound)
        {
            // already gone
        }
    }

    // ------------------------------------------------------------------------------ reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct)
    {
        var r = await CallRaw("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = Rfc3339(start),
            EndDate = Rfc3339(end),
            Page = page,
            PageSize = pageSize,
            BalanceAffectingRecordsOnly = "N"
        }, cancellationToken: ct));

        var rows = (r.TransactionDetails ?? [])
            .Where(d => d.TransactionInfo?.TransactionId is not null)
            .Select(d =>
            {
                var t = d.TransactionInfo!;
                return new TransactionRow(t.TransactionId!, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionStatus,
                    ParseMoneyOrNull(t.TransactionAmount?.Value), t.TransactionAmount?.CurrencyCode,
                    ParseMoneyOrNull(t.FeeAmount?.Value), ParseTime(t.TransactionInitiationDate));
            }).ToList();
        return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.TotalItems ?? rows.Count);
    }

    // ------------------------------------------------------------------------------ plumbing

    private sealed record ErrInfo(string Name, string Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo FromError(Error e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());

    private static ErrInfo FromTokenError(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => i is not null).Select(i => i!).ToList());

    private static Func<TErr, ErrInfo?> ReadError<TErr>(Func<TErr, ErrInfo?> read) => read;

    private async Task<T> Call<T, TErr>(string op, Func<Task<T>> call, Func<TErr, ErrInfo?> read, bool write)
        where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var info = read(ex.Error);
            throw Translate(op, (int)ex.StatusCode, info, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, status);
            if (status is >= 200 and < 300)
                throw new PayPalException(write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable,
                    "PayPal answered with a response that could not be read; the outcome is unknown.", status, null, null, ex);
            throw Translate(op, status, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failure", op);
            throw new PayPalException(write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable,
                "PayPal could not be reached or did not answer in time.", null, null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PayPalException(PayPalFailure.Unavailable, "The payment provider credentials are missing or were rejected.", null, null, null, ex);
        }
    }

    private async Task<T> CallRaw<T>(string op, Func<Task<T>> call) =>
        await Call<T, ApiError>(op, call, _ => null, write: false);

    private PayPalException Translate(string op, int status, ErrInfo? info, Exception ex)
    {
        var issues = info?.Issues ?? Array.Empty<string>();
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
            op, status, info?.Name, info?.DebugId, string.Join(",", issues));
        var msg = info is null ? $"PayPal rejected {op} (HTTP {status})." : $"PayPal rejected {op}: {info.Message}" +
            (issues.Count > 0 ? $" [{string.Join(", ", issues)}]" : "");
        if (status == (int)HttpStatusCode.NotFound)
            return new PayPalException(PayPalFailure.NotFound, msg, status, info?.DebugId, issues, ex);
        if (status is 401 or 403 or 429 or >= 500)
            return new PayPalException(PayPalFailure.Unavailable, $"The payment provider is unavailable ({op}, HTTP {status}).", status, info?.DebugId, issues, ex);
        return new PayPalException(PayPalFailure.Rejected, msg, status, info?.DebugId, issues, ex);
    }

    private static bool HasPayerAction(IReadOnlyList<LinkDescription>? links) =>
        links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;

    private static Address ToAddress(BillingAddressInput a) => new()
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode.ToUpperInvariant()
    };

    public static string FormatMoney(decimal v) =>
        decimal.Round(v, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal ParseMoney(string v) => decimal.Parse(v, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static decimal? ParseMoneyOrNull(string? v) =>
        v is not null && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        v is not null && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Rfc3339(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
