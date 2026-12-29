using System;
using System.Collections.Generic;
using System.Globalization;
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
using Sdk = PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record BillingAddressInput(string? CountryCode, string? AddressLine1, string? City, string? State, string? PostalCode);
public record CardInput(string Number, string Expiry, string SecurityCode, string? Name, BillingAddressInput? Billing);
public record AuthorizationInfo(string? Id, string? Status, DateTimeOffset? ExpiresAt, decimal? Amount);
public record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net, string? InvoiceId);
public record RefundInfo(string Id, string? Status, decimal? Amount, string? CustomId);
public record PayPalOrderInfo(string Id, string? Status, AuthorizationInfo? Authorization,
    IReadOnlyList<CaptureInfo> Captures, IReadOnlyList<RefundInfo> Refunds);
public record VaultedCard(string TokenId, string? CustomerId, string? Brand, string? Last4, string? Expiry);
public record TransactionRow(string? TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, string? InitiatedAt, string? InvoiceId);
public record SearchPage(IReadOnlyList<TransactionRow> Rows, int TotalPages, string? LastRefreshed);

/// <summary>A PayPal call that failed. Status 0 / Unknown = no usable answer (the write may have landed).</summary>
public class ProviderFailure : Exception
{
    public int Status { get; }
    public string? Name { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public bool Unknown { get; }
    public ProviderFailure(int status, string? name, string? issue, string message, string? debugId, bool unknown, Exception? inner = null)
        : base(message, inner)
    {
        Status = status; Name = name; Issue = issue; DebugId = debugId; Unknown = unknown;
    }
}

/// <summary>Single boundary to the PayPal Server SDK. Never logs request bodies or card data.</summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _log;
    public string Currency { get; }

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> log)
    {
        _client = client;
        _log = log;
        Currency = options.Value.Currency!.Trim().ToUpperInvariant();
    }

    public static string Fmt(decimal v) => v.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? Parse(Money? m) =>
        m is null ? null : decimal.Parse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture);
    private Sdk.Money Money(decimal v) => new() { CurrencyCode = Currency, Value = Fmt(v) };
    private static DateTimeOffset? Date(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ---------- error boundary (one ladder for every call) ----------

    private async Task<T> Send<T, TErr>(string op, Func<Task<T>> call, Func<TErr, (string? Name, string? Message, string? Issue, string? DebugId)> read)
        where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            var (n, m, i, d) = read(ex.Error);
            _log.LogWarning("PayPal {Op} refused: HTTP {Status} {Name} {Issue} debug_id={DebugId}", op, (int)ex.StatusCode, n, i, d);
            throw new ProviderFailure((int)ex.StatusCode, n, i, m ?? $"PayPal refused {op} (HTTP {(int)ex.StatusCode}).", d, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _log.LogWarning("PayPal {Op}: unreadable response HTTP {Status}", op, (int)ex.StatusCode);
            throw new ProviderFailure((int)ex.StatusCode, null, null, $"PayPal returned a response for {op} that could not be processed.", null, ok, ex);
        }
        catch (ApiException ex)
        {
            _log.LogWarning("PayPal {Op} refused: HTTP {Status}", op, (int)ex.StatusCode);
            throw new ProviderFailure((int)ex.StatusCode, null, null, $"PayPal refused {op} (HTTP {(int)ex.StatusCode}).", null, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogWarning("PayPal {Op}: no usable answer ({Type})", op, ex.GetType().Name);
            throw new ProviderFailure(0, null, null, $"PayPal did not answer {op}; the outcome is unknown.", null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal credentials missing or rejected");
            throw new ProviderFailure(0, null, null, "PayPal credentials are missing or were rejected.", null, false, ex);
        }
    }


    private static (string?, string?, string?, string?) FromError(Sdk.Error? e) =>
        e is null ? (null, null, null, null) : (e.Name, e.Message, e.Details?.FirstOrDefault()?.Issue, e.DebugId);
    private static (string?, string?, string?, string?) FromVault(ErrorPaymentMethodTokens? e) =>
        e is null ? (null, null, null, null) : (e.Name, e.Message, e.Details?.FirstOrDefault()?.Issue, e.DebugId);


    // ---------- Orders ----------
    public Task<string> CreateOrderAsync(string requestId, string invoiceId, decimal amount, CancellationToken ct) =>
        Send<string, CreateOrderError>("CreateOrder", async () =>
        {
            var o = await _client.Orders.CreateOrder(new PayPalServerSdk.Requests.Orders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = [new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Fmt(amount) },
                        InvoiceId = invoiceId,
                    }],
                },
            }, cancellationToken: ct);
            return o.Id ?? throw new ProviderFailure(200, null, null, "PayPal returned an order without an id.", null, true);
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    public async Task<PayPalOrderInfo?> GetOrderAsync(string paypalOrderId, CancellationToken ct)
    {
        try
        {
            return await Send<PayPalOrderInfo?, GetOrderError>("GetOrder", async () =>
            {
                var o = await _client.Orders.GetOrder(new PayPalServerSdk.Requests.Orders.GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct);
                return Map(o.Id ?? paypalOrderId, o.Status, o.PurchaseUnits);
            }, e => e.TryGetError(out var x) ? FromError(x) : default);
        }
        catch (ProviderFailure f) when (f.Status == 404) { return null; }
    }

    public Task<PayPalOrderInfo> AuthorizeOrderAsync(string requestId, string paypalOrderId, CardInput? card, string? vaultId, CancellationToken ct) =>
        Send<PayPalOrderInfo, AuthorizeOrderError>("AuthorizeOrder", async () =>
        {
            var cardReq = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Name = card!.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = ToAddress(card.Billing),
                };
            var o = await _client.Orders.AuthorizeOrder(new PayPalServerSdk.Requests.Orders.AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardReq } },
            }, cancellationToken: ct);
            return Map(o.Id ?? paypalOrderId, o.Status, o.PurchaseUnits);
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    private static Address? ToAddress(BillingAddressInput? b) => new Address
    {
        CountryCode = string.IsNullOrWhiteSpace(b?.CountryCode) ? "US" : b!.CountryCode!,
        AddressLine1 = b?.AddressLine1,
        AdminArea2 = b?.City,
        AdminArea1 = b?.State,
        PostalCode = b?.PostalCode,
    };

    private PayPalOrderInfo Map(string id, OrderStatus? status, IReadOnlyList<PurchaseUnit>? units)
    {
        var pay = units?.FirstOrDefault()?.Payments;
        var auth = pay?.Authorizations?.FirstOrDefault();
        var caps = (pay?.Captures ?? []).Where(c => c.Id is not null).Select(c => new CaptureInfo(c.Id!, c.Status?.Value,
            Parse(c.Amount), Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount), c.InvoiceId)).ToList();
        var refs = (pay?.Refunds ?? []).Where(r => r.Id is not null).Select(r => new RefundInfo(r.Id!, r.Status?.Value, Parse(r.Amount), r.CustomId)).ToList();
        return new PayPalOrderInfo(id, status?.Value,
            auth is null ? null : new AuthorizationInfo(auth.Id, auth.Status?.Value, Date(auth.ExpirationTime), Parse(auth.Amount)),
            caps, refs);
    }

    // ---------- Payments ----------
    public async Task<AuthorizationInfo?> GetAuthorizationAsync(string authId, CancellationToken ct)
    {
        try
        {
            return await Send<AuthorizationInfo?, GetAuthorizedPaymentError>("GetAuthorizedPayment", async () =>
            {
                var a = await _client.Payments.GetAuthorizedPayment(new PayPalServerSdk.Requests.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct);
                return new AuthorizationInfo(a.Id ?? authId, a.Status?.Value, Date(a.ExpirationTime), Parse(a.Amount));
            }, e => e.TryGetError(out var x) ? FromError(x) : default);
        }
        catch (ProviderFailure f) when (f.Status == 404) { return null; }
    }

    public Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authId, decimal amount, CancellationToken ct) =>
        Send<AuthorizationInfo, ReauthorizePaymentError>("ReauthorizePayment", async () =>
        {
            var a = await _client.Payments.ReauthorizePayment(new PayPalServerSdk.Requests.Payments.ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = Money(amount) },
            }, cancellationToken: ct);
            return new AuthorizationInfo(a.Id ?? authId, a.Status?.Value, Date(a.ExpirationTime), Parse(a.Amount));
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    public Task<CaptureInfo> CaptureAsync(string requestId, string authId, decimal amount, CancellationToken ct) =>
        Send<CaptureInfo, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", async () =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new PayPalServerSdk.Requests.Payments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true },
            }, cancellationToken: ct);
            return new CaptureInfo(c.Id ?? throw new ProviderFailure(200, null, null, "PayPal returned a capture without an id.", null, true),
                c.Status?.Value, Parse(c.Amount), Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount), c.InvoiceId);
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Send<CaptureInfo, GetCapturedPaymentError>("GetCapturedPayment", async () =>
        {
            var c = await _client.Payments.GetCapturedPayment(new PayPalServerSdk.Requests.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
            return new CaptureInfo(c.Id ?? captureId, c.Status?.Value, Parse(c.Amount),
                Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount), c.InvoiceId);
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    public Task<string?> VoidAsync(string requestId, string authId, CancellationToken ct) =>
        Send<string?, VoidPaymentError>("VoidPayment", async () =>
        {
            var a = await _client.Payments.VoidPayment(new PayPalServerSdk.Requests.Payments.VoidPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: ct);
            return a?.Status?.Value ?? "VOIDED";
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    public Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal amount, string customId, CancellationToken ct) =>
        Send<RefundInfo, RefundCapturedPaymentError>("RefundCapturedPayment", async () =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new PayPalServerSdk.Requests.Payments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = Money(amount), CustomId = customId },
            }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? throw new ProviderFailure(200, null, null, "PayPal returned a refund without an id.", null, true),
                r.Status?.Value, Parse(r.Amount), r.CustomId);
        }, e => e.TryGetError(out var x) ? FromError(x) : default);

    // ---------- Vault ----------
    public async Task<VaultedCard> SaveCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        Func<ErrorPaymentMethodTokens, (string?, string?, string?, string?)> read = e => (e.Name, e.Message, e.Details?.FirstOrDefault()?.Issue, e.DebugId);
        try
        {
            return await Send<VaultedCard, CreatePaymentTokenError>("CreatePaymentToken", async () =>
            {
                var t = await _client.Vault.CreatePaymentToken(new PayPalServerSdk.Requests.Vault.CreatePaymentTokenRequest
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
                                Expiry = card.Expiry,
                                SecurityCode = card.SecurityCode,
                                BillingAddress = ToAddress(card.Billing),
                            },
                        },
                    },
                }, cancellationToken: ct);
                return MapToken(t);
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? FromVault(x) : default);
        }
        catch (ProviderFailure f) when (!f.Unknown && f.Status is >= 400 and < 500 && f.Status != 401 && f.Status != 403 && f.Status != 429)
        {
            _log.LogInformation("Direct vaulting refused ({Issue}); trying the setup-token route.", f.Issue);
            return await SaveViaSetupTokenAsync(requestId, merchantCustomerId, card, ct);
        }
    }

    private async Task<VaultedCard> SaveViaSetupTokenAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var setup = await Send<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", () =>
            _client.Vault.CreateSetupToken(new PayPalServerSdk.Requests.Vault.CreateSetupTokenRequest
            {
                PayPalRequestId = requestId + "-s",
                Body = new SetupTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.Billing),
                        },
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? FromVault(x) : default);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired || setup.Id is null)
            throw new PaymentException(422, "customer_authentication_required",
                "This card requires customer authentication in a browser, which is not supported; it cannot be saved.");

        return await Send<VaultedCard, CreatePaymentTokenError>("CreatePaymentToken", async () =>
        {
            var t = await _client.Vault.CreatePaymentToken(new PayPalServerSdk.Requests.Vault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId + "-t",
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken },
                    },
                },
            }, cancellationToken: ct);
            return MapToken(t);
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? FromVault(x) : default);
    }

    private static VaultedCard MapToken(PaymentTokenResponse t)
    {
        var c = t.PaymentSource?.Card;
        return new VaultedCard(
            t.Id ?? throw new ProviderFailure(200, null, null, "PayPal returned a payment token without an id.", null, true),
            t.Customer?.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry);
    }

    public async Task<bool> PaymentTokenExistsAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Send<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", () =>
                _client.Vault.GetPaymentToken(new PayPalServerSdk.Requests.Vault.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? FromVault(x) : default);
            return true;
        }
        catch (ProviderFailure f) when (f.Status == 404) { return false; }
    }

    public Task<bool> DeletePaymentTokenAsync(string tokenId, CancellationToken ct) =>
        Send<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
        {
            await _client.Vault.DeletePaymentToken(new PayPalServerSdk.Requests.Vault.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? FromVault(x) : default);

    // ---------- Reporting ----------
    public async Task<SearchPage> SearchAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new PayPalServerSdk.Requests.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Page = page,
                PageSize = 100,
            }, cancellationToken: ct);
            var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRow(
                i!.TransactionId, i.TransactionEventCode, i.TransactionStatus,
                i.TransactionAmount is null ? null : decimal.Parse(i.TransactionAmount.Value, CultureInfo.InvariantCulture), i.TransactionAmount?.CurrencyCode,
                i.FeeAmount is null ? null : decimal.Parse(i.FeeAmount.Value, CultureInfo.InvariantCulture),
                i.TransactionInitiationDate, i.InvoiceId)).ToList();
            return new SearchPage(rows, r.TotalPages ?? 1, r.LastRefreshedDatetime);
        }
        catch (ApiException<RawError> ex)
        {
            _log.LogWarning("PayPal SearchTransactions refused: HTTP {Status}", (int)ex.StatusCode);
            throw new ProviderFailure((int)ex.StatusCode, null, null, $"PayPal refused the transaction search (HTTP {(int)ex.StatusCode}).", null, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new ProviderFailure((int)ex.StatusCode, null, null, "PayPal returned a transaction search response that could not be processed.", null, true, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new ProviderFailure(0, null, null, "PayPal did not answer the transaction search.", null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new ProviderFailure(0, null, null, "PayPal credentials are missing or were rejected.", null, false, ex);
        }
    }
}
