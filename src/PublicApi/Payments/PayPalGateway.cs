using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

/// <summary>Card details held in memory only for the duration of one call. Never persisted, never logged.</summary>
public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, or MM/YY, or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "[card]";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed record VaultedCard(string VaultId, string? Brand, string? Last4, string? Expiry, bool PayerActionRequired);

public sealed record AuthorizationInfo(
    string? AuthorizationId,
    string? Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? ExpiresAt,
    bool PayerActionRequired = false,
    string? CardBrand = null,
    string? CardLast4 = null);

public sealed record CaptureInfo(string? CaptureId, string? Status, decimal? Amount, decimal? Fee, decimal? Net, string? Currency);

public sealed record RefundInfo(string? RefundId, string? Status, decimal? Amount);

public sealed record PayPalTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, string? InitiatedAt, decimal? Amount, string? Currency, string? InvoiceId, string? CustomField);

public sealed record TransactionPage(IReadOnlyList<PayPalTransaction> Items, int Page, int TotalPages);

public interface IPayPalGateway
{
    Task<VaultedCard> VaultCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct);
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct);

    /// <summary>Creates a PayPal order with intent AUTHORIZE. Returns the PayPal order id.</summary>
    Task<string> CreateOrderAsync(decimal amount, string currency, string customId, string requestId, CancellationToken ct);
    Task<AuthorizationInfo> AuthorizeOrderAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct);
    /// <summary>Re-reads a PayPal order (settles an unknown authorize outcome). Returns null info when no authorization exists.</summary>
    Task<AuthorizationInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct);

    Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct);
    Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken ct);

    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct);
}

/// <summary>The only place that talks to the PayPal Server SDK.</summary>
public sealed class PayPalGateway : IPayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    private const string Representation = "return=representation";

    // ---- Vault -------------------------------------------------------------------------------------------

    public async Task<VaultedCard> VaultCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct)
    {
        var response = await Run("Vault.CreatePaymentToken", (CreatePaymentTokenError e) => ReadVault(e), async () =>
            await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = NormalizeExpiry(card.Expiry),
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.BillingAddress),
                        },
                    },
                },
            }, cancellationToken: ct));

        if (string.IsNullOrEmpty(response.Id))
        {
            throw new PayPalException(502, "PayPal did not return a vault id for the card.", null, null);
        }

        var c = response.PaymentSource?.Card;
        var challenge = HasChallenge(response.Links);
        return new VaultedCard(response.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry, challenge);
    }

    public Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct) =>
        Run("Vault.DeletePaymentToken", (DeletePaymentTokenError e) => ReadVault(e), async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: ct);
            return true;
        });

    // ---- Orders ------------------------------------------------------------------------------------------

    public async Task<string> CreateOrderAsync(decimal amount, string currency, string customId, string requestId, CancellationToken ct)
    {
        var order = await Run("Orders.CreateOrder", (CreateOrderError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) },
                        },
                    ],
                },
            }, cancellationToken: ct));

        if (string.IsNullOrEmpty(order.Id))
        {
            throw new PayPalException(502, "PayPal did not return an order id.", null, null);
        }

        return order.Id;
    }

    public async Task<AuthorizationInfo> AuthorizeOrderAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = NormalizeExpiry(card.Expiry),
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress),
            };

        var response = await Run("Orders.AuthorizeOrder", (AuthorizeOrderError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest },
                },
            }, cancellationToken: ct));

        var challenge = response.Status?.Value == "PAYER_ACTION_REQUIRED" || HasChallenge(response.Links);
        var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        _logger.LogInformation("PayPal authorize result: order status {OrderStatus}, intent {Intent}, authorization {Status}, captures {Captures}",
            response.Status?.Value, response.Intent?.Value, auth?.Status?.Value, response.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.Count ?? 0);
        return new AuthorizationInfo(
            auth?.Id,
            auth?.Status?.Value,
            ParseMoney(auth?.Amount?.Value),
            auth?.Amount?.CurrencyCode,
            ParseTime(auth?.ExpirationTime),
            challenge,
            response.PaymentSource?.Card?.Brand?.Value,
            response.PaymentSource?.Card?.LastDigits);
    }

    public async Task<AuthorizationInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Run("Orders.GetOrder", (GetOrderError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct));

        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var challenge = order.Status?.Value == "PAYER_ACTION_REQUIRED" || HasChallenge(order.Links);
        if (auth?.Id is null)
        {
            return challenge ? new AuthorizationInfo(null, null, null, null, null, true) : null;
        }

        return new AuthorizationInfo(auth.Id, auth.Status?.Value, ParseMoney(auth.Amount?.Value), auth.Amount?.CurrencyCode, ParseTime(auth.ExpirationTime), challenge);
    }

    // ---- Payments ----------------------------------------------------------------------------------------

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run("Payments.GetAuthorizedPayment", (GetAuthorizedPaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct));
        return ToInfo(a);
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct)
    {
        var a = await Run("Payments.ReauthorizePayment", (ReauthorizePaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) } },
            }, cancellationToken: ct));
        return ToInfo(a);
    }

    public async Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Run("Payments.VoidPayment", (VoidPaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
            }, cancellationToken: ct));
        return ToInfo(a);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct)
    {
        var c = await Run("Payments.CaptureAuthorizedPayment", (CaptureAuthorizedPaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) },
                    FinalCapture = true,
                },
            }, cancellationToken: ct));
        return ToInfo(c);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run("Payments.GetCapturedPayment", (GetCapturedPaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct));
        return ToInfo(c);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken ct)
    {
        var r = await Run("Payments.RefundCapturedPayment", (RefundCapturedPaymentError e) => ReadError(e.TryGetError(out var x) ? x : null), async () =>
            await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) },
                    CustomId = customId,
                },
            }, cancellationToken: ct));
        return new RefundInfo(r.Id, r.Status?.Value, ParseMoney(r.Amount?.Value));
    }

    // ---- Reporting ---------------------------------------------------------------------------------------

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct)
    {
        var response = await RunRaw("TransactionSearch.SearchTransactions", async () =>
            await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = Rfc3339(from),
                EndDate = Rfc3339(to),
                Page = page,
                PageSize = pageSize,
                // authorization holds are not balance-affecting; ask for every record
                BalanceAffectingRecordsOnly = "N",
            }, cancellationToken: ct));

        var items = (response.TransactionDetails ?? [])
            .Select(d => d.TransactionInfo)
            .Where(t => t is not null)
            .Select(t => new PayPalTransaction(
                t!.TransactionId,
                t.PaypalReferenceId,
                t.TransactionEventCode,
                t.TransactionStatus,
                t.TransactionInitiationDate,
                ParseMoney(t.TransactionAmount?.Value),
                t.TransactionAmount?.CurrencyCode,
                t.InvoiceId,
                t.CustomField))
            .ToList();
        return new TransactionPage(items, response.Page ?? page, response.TotalPages ?? 1);
    }

    // ---- mapping helpers ---------------------------------------------------------------------------------

    private static AuthorizationInfo ToInfo(PaymentAuthorization a) =>
        new(a.Id, a.Status?.Value, ParseMoney(a.Amount?.Value), a.Amount?.CurrencyCode, ParseTime(a.ExpirationTime));

    private static CaptureInfo ToInfo(CapturedPayment c) =>
        new(c.Id, c.Status?.Value, ParseMoney(c.Amount?.Value),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value),
            ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value),
            c.Amount?.CurrencyCode);

    private static Address? ToAddress(BillingAddressInput? a) =>
        a is null || string.IsNullOrWhiteSpace(a.CountryCode)
            ? null
            : new Address
            {
                AddressLine1 = a.AddressLine1,
                AddressLine2 = a.AddressLine2,
                AdminArea2 = a.City,
                AdminArea1 = a.State,
                PostalCode = a.PostalCode,
                CountryCode = a.CountryCode!,
            };

    internal static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return null;
        }

        var e = expiry.Trim();
        if (e.Length == 7 && e[4] == '-')
        {
            return e; // YYYY-MM
        }

        var parts = e.Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var month) && int.TryParse(parts[1], out var year))
        {
            if (year < 100)
            {
                year += 2000;
            }

            if (month is >= 1 and <= 12)
            {
                return $"{year:0000}-{month:00}";
            }
        }

        return e;
    }

    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static bool HasChallenge(IReadOnlyList<LinkDescription>? links) =>
        links?.Any(l => l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)
                        || l.Rel.Contains("approve", StringComparison.OrdinalIgnoreCase)) == true;

    private static PayPalDetail? ReadError(Error? e) =>
        e is null ? null : new PayPalDetail(e.Name, e.Message, e.DebugId, e.Details?.Select(d => d.Issue).ToList() ?? []);

    private static PayPalDetail? ReadVault(ApiError error)
    {
        // Typed vault bodies live behind per-operation accessors; the shared shape is read here.
        return error switch
        {
            CreatePaymentTokenError c when c.TryGetErrorPaymentMethodTokens(out var x) => FromVault(x),
            DeletePaymentTokenError d when d.TryGetErrorPaymentMethodTokens(out var x) => FromVault(x),
            _ => null,
        };

        static PayPalDetail FromVault(ErrorPaymentMethodTokens x) =>
            new(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue).ToList() ?? []);
    }

    // ---- error translation (one ladder for every call) ---------------------------------------------------

    private async Task<T> Run<T, TErr>(string operation, Func<TErr, PayPalDetail?> read, Func<Task<T>> call)
        where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var detail = read(ex.Error);
            throw Refused(operation, (int)ex.StatusCode, detail);
        }
        catch (Exception ex) when (ex is not PayPalException && ex is not OperationCanceledException)
        {
            throw Translate(operation, ex);
        }
    }

    private async Task<T> RunRaw<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Refused(operation, (int)ex.StatusCode, null);
        }
        catch (Exception ex) when (ex is not PayPalException && ex is not OperationCanceledException)
        {
            throw Translate(operation, ex);
        }
    }

    private PayPalException Refused(string operation, int status, PayPalDetail? d)
    {
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
            operation, status, d?.Name, d?.DebugId, d is null ? "" : string.Join(',', d.Issues));
        var message = d is null ? $"PayPal refused the request (HTTP {status})." : $"{d.Message}" + (d.Issues.Count > 0 ? $" ({string.Join(", ", d.Issues)})" : "");
        return new PayPalException(status, message, d?.Name, d?.DebugId, d?.Issues ?? []);
    }

    private Exception Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status})", operation, (int)rde.StatusCode);
                return new PayPalException((int)rde.StatusCode >= 200 && (int)rde.StatusCode < 300 ? 502 : (int)rde.StatusCode,
                    "PayPal returned a response that could not be processed.", null, null);
            case ApiException api: // another typed error body than expected
                _logger.LogWarning("PayPal {Operation} refused: HTTP {Status}", operation, (int)api.StatusCode);
                return new PayPalException((int)api.StatusCode, $"PayPal refused the request (HTTP {(int)api.StatusCode}).", null, null);
            case SdkConnectionException conn: // includes SdkTimeoutException
                _logger.LogError("PayPal {Operation} unreachable or timed out: {Type}", operation, conn.GetType().Name);
                return new PayPalConnectionException($"PayPal did not answer ({operation}).", ex);
            case AuthSchemeException:
                _logger.LogError("PayPal {Operation}: credentials missing or rejected", operation);
                return new PayPalException(502, "PayPal credentials are missing or were rejected.", null, null);
            default:
                return ex;
        }
    }
}

public sealed record PayPalDetail(string Name, string Message, string DebugId, IReadOnlyList<string> Issues);

/// <summary>PayPal answered and refused (or answered unreadably). Carries the provider's own error identity.</summary>
public sealed class PayPalException : Exception
{
    public int PayPalStatus { get; }
    public string? PayPalName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public PayPalException(int status, string message, string? name, string? debugId, IReadOnlyList<string>? issues = null) : base(message)
    {
        PayPalStatus = status;
        PayPalName = name;
        DebugId = debugId;
        Issues = issues ?? [];
    }
}

/// <summary>No usable answer: the write may or may not have landed.</summary>
public sealed class PayPalConnectionException : Exception
{
    public PayPalConnectionException(string message, Exception inner) : base(message, inner) { }
}

public static class PayPalMoney
{
    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    public static int Scale(string currency) => ZeroDecimal.Contains(currency) ? 0 : 2;

    /// <summary>Exact amount formatting; refuses amounts that are not representable to the cent.</summary>
    public static string Format(decimal amount, string currency)
    {
        var scale = Scale(currency);
        if (decimal.Round(amount, scale) != amount)
        {
            throw new ArgumentException($"Amount {amount.ToString(CultureInfo.InvariantCulture)} is not representable in {currency}.");
        }

        return amount.ToString("F" + scale, CultureInfo.InvariantCulture);
    }
}
