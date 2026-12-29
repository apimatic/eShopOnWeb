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

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>What PayPal answered with, boiled down. Never carries request data.</summary>
public sealed class ProviderFailure : Exception
{
    public string Operation { get; }
    public int? Status { get; }
    public string? Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>True when the connection failed or timed out: the write may still have landed.</summary>
    public bool UnknownOutcome { get; }

    public ProviderFailure(string operation, int? status, string? name, string? message, string? debugId,
        IReadOnlyList<string>? issues, bool unknownOutcome, Exception? inner = null)
        : base($"{operation} failed" + (status is null ? "" : $" (HTTP {status})") + (string.IsNullOrEmpty(message) ? "" : $": {message}"), inner)
    {
        Operation = operation; Status = status; Name = name; DebugId = debugId;
        Issues = issues ?? Array.Empty<string>(); UnknownOutcome = unknownOutcome;
    }

    public bool HasIssue(string fragment) =>
        Issues.Any(i => i.Contains(fragment, StringComparison.OrdinalIgnoreCase)) ||
        (Name?.Contains(fragment, StringComparison.OrdinalIgnoreCase) ?? false);

    public string Describe() =>
        (Issues.Count > 0 ? string.Join(", ", Issues) : Name ?? "unspecified") + (Status is null ? "" : $" (HTTP {Status})");
}

public sealed record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt);
public sealed record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public sealed record RefundInfo(string Id, string Status, decimal? Amount);
public sealed record CardAuthResult(string PayPalOrderId, string OrderStatus, AuthorizationInfo? Authorization,
    string? CardBrand, string? CardLastDigits, bool ActionRequired);
public sealed record VaultedCard(string VaultId, string? Brand, string LastDigits, string? Expiry);
public sealed record SearchPage(IReadOnlyList<TransactionInformation> Transactions, int TotalPages, string? LastRefreshed);

/// <summary>The only place that talks to PayPal, through the PayPal Server SDK.</summary>
public sealed class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client; _settings = settings.Value; _log = log;
    }

    public string Currency => _settings.CurrencyCode;

    public static string Money(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal? Parse(PayPalServerSdk.Models.Money? m) =>
        m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? Time(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------------------------------------------------------------- error boundary

    private static ProviderFailure FromError(string op, int status, PayPalServerSdk.Models.Error? e) =>
        new(op, status, e?.Name, e?.Message, e?.DebugId,
            e?.Details?.Select(d => d.Issue).Where(i => i != null).Select(i => i!).ToList(), false);

    private static ProviderFailure FromTokenError(string op, int status, ErrorPaymentMethodTokens? e) =>
        new(op, status, e?.Name, e?.Message, e?.DebugId,
            e?.Details?.Select(d => d.Issue).Where(i => i != null).Select(i => i!).ToList(), false);

    /// <summary>Runs one SDK call and turns every SDK failure into a <see cref="ProviderFailure"/>.</summary>
    private async Task<T> Call<T, TErr>(string op, Func<CancellationToken, Task<T>> call,
        Func<TErr, int, ProviderFailure> map, CancellationToken ct) where TErr : class
    {
        try
        {
            return await call(ct);
        }
        catch (ApiException<TErr> ex)
        {
            var f = map(ex.Error, (int)ex.StatusCode);
            Log(f);
            throw f;
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown; otherwise the error detail was lost, the rejection stands.
            var ok = (int)ex.StatusCode is >= 200 and < 300 and not 204; // 204: empty by design, a definite success
            var f = new ProviderFailure(op, (int)ex.StatusCode, null, "unreadable PayPal response", null, null, ok, ex);
            Log(f);
            throw f;
        }
        catch (ApiException ex)
        {
            var f = new ProviderFailure(op, (int)ex.StatusCode, null, "unexpected PayPal response", null, null, false, ex);
            Log(f);
            throw f;
        }
        catch (SdkTimeoutException ex)
        {
            var f = new ProviderFailure(op, null, null, "PayPal did not answer in time", null, null, true, ex);
            Log(f);
            throw f;
        }
        catch (SdkConnectionException ex)
        {
            var f = new ProviderFailure(op, null, null, "PayPal unreachable", null, null, true, ex);
            Log(f);
            throw f;
        }
        catch (AuthSchemeException ex)
        {
            var f = new ProviderFailure(op, 401, null, "PayPal credentials missing or rejected", null, null, false, ex);
            Log(f);
            throw f;
        }
    }

    private void Log(ProviderFailure f) =>
        _log.LogError("PayPal {Operation} failed: status={Status} name={Name} issues={Issues} debug_id={DebugId} unknownOutcome={Unknown}",
            f.Operation, f.Status, f.Name, string.Join(",", f.Issues), f.DebugId, f.UnknownOutcome);

    /// <summary>A write whose connection dropped is replayed under the same PayPal request id: PayPal answers with the original result.</summary>
    private static async Task<T> Replayable<T>(Func<Task<T>> write)
    {
        const int attempts = 3;
        for (var i = 1; ; i++)
        {
            try { return await write(); }
            catch (ProviderFailure f) when (f.UnknownOutcome && i < attempts) { await Task.Delay(300 * i); }
        }
    }

    // ---------------------------------------------------------------- orders

    private static AuthorizationInfo? ToInfo(AuthorizationWithAdditionalData? a) =>
        a?.Id is null ? null : new(a.Id, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount), Time(a.ExpirationTime), Time(a.CreateTime));

    private static AuthorizationWithAdditionalData? CurrentAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .Where(a => a.Status == AuthorizationStatus.Created || a.Status == AuthorizationStatus.PartiallyCaptured || a.Status == AuthorizationStatus.Captured)
            .OrderByDescending(a => a.CreateTime).FirstOrDefault();

    /// <summary>Holds <paramref name="amount"/> on the card (authorize, not capture).</summary>
    public async Task<CardAuthResult> AuthorizeCardAsync(string requestKey, string invoiceId, decimal amount,
        CardRequest card, CancellationToken ct)
    {
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new PurchaseUnitRequest
                {
                    CustomId = invoiceId,
                    Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Money(amount) }
                }
            ],
            PaymentSource = new PaymentSource { Card = card }
        };

        var created = await Replayable(() => Call<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder",
            t => _client.Orders.CreateOrder(new CreateOrderRequest
            {
                Body = body,
                PayPalRequestId = requestKey + "-create",
                Prefer = "return=representation"
            }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("CreateOrder", s, x) : new("CreateOrder", s, null, null, null, null, false), ct));

        var brand = created.PaymentSource?.Card?.Brand?.Value;
        var last = created.PaymentSource?.Card?.LastDigits;
        if (created.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
            return new(created.Id!, created.Status.Value, null, brand, last, true);

        var auth = ToInfo(CurrentAuthorization(created.PurchaseUnits));
        var status = created.Status?.Value ?? "UNKNOWN";
        if (auth is null)
        {
            var authorized = await Replayable(() => Call<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder",
                t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = created.Id!,
                    PayPalRequestId = requestKey + "-authorize",
                    Prefer = "return=representation"
                }, cancellationToken: t),
                (e, s) => e.TryGetError(out var x) ? FromError("AuthorizeOrder", s, x) : new("AuthorizeOrder", s, null, null, null, null, false), ct));
            status = authorized.Status?.Value ?? status;
            if (authorized.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
                return new(created.Id!, status, null, brand, last, true);
            auth = ToInfo(CurrentAuthorization(authorized.PurchaseUnits));
            brand ??= authorized.PaymentSource?.Card?.Brand?.Value;
            last ??= authorized.PaymentSource?.Card?.LastDigits;
        }
        return new(created.Id!, status, auth, brand, last, false);
    }

    /// <summary>Finds the current authorization / capture ids of an order at PayPal (used to settle unknown outcomes).</summary>
    public async Task<(AuthorizationInfo? Authorization, string? CaptureId, string? CaptureStatus)> FindOrderPaymentsAsync(
        string payPalOrderId, CancellationToken ct)
    {
        var o = await Call<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder",
            t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("GetOrder", s, x) : new("GetOrder", s, null, null, null, null, false), ct);
        var cap = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>())
            .OrderByDescending(c => c.CreateTime).FirstOrDefault();
        return (ToInfo(CurrentAuthorization(o.PurchaseUnits)), cap?.Id, cap?.Status?.Value);
    }

    // ---------------------------------------------------------------- authorizations / captures

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Call<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("GetAuthorizedPayment", s, x) : new("GetAuthorizedPayment", s, null, null, null, null, false), ct);
        return new(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount), Time(a.ExpirationTime), Time(a.CreateTime));
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string requestKey, string authorizationId, decimal amount, CancellationToken ct)
    {
        var a = await Replayable(() => Call<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
            t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = Money(amount) } }
            }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("ReauthorizePayment", s, x) : new("ReauthorizePayment", s, null, null, null, null, false), ct));
        return new(a.Id ?? authorizationId, a.Status?.Value ?? "CREATED", Parse(a.Amount), Time(a.ExpirationTime), Time(a.CreateTime));
    }

    public async Task<CaptureInfo> CaptureAsync(string requestKey, string authorizationId, decimal amount, string invoiceId, CancellationToken ct)
    {
        var c = await Replayable(() => Call<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
            t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = Money(amount) },
                    FinalCapture = true
                }
            }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("CaptureAuthorizedPayment", s, x) : new("CaptureAuthorizedPayment", s, null, null, null, null, false), ct));
        return await ToCaptureInfoAsync(c, ct);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Call<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
            t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("GetCapturedPayment", s, x) : new("GetCapturedPayment", s, null, null, null, null, false), ct);
        return ToCaptureInfo(c, captureId);
    }

    private static CaptureInfo ToCaptureInfo(CapturedPayment c, string? fallbackId = null) =>
        new(c.Id ?? fallbackId ?? "", c.Status?.Value ?? "UNKNOWN", Parse(c.Amount),
            Parse(c.SellerReceivableBreakdown?.PaypalFee), Parse(c.SellerReceivableBreakdown?.NetAmount));

    private async Task<CaptureInfo> ToCaptureInfoAsync(CapturedPayment c, CancellationToken ct)
    {
        var info = ToCaptureInfo(c);
        // The reduced response may omit the fee breakdown: read the capture itself.
        if ((info.Fee is null || info.Net is null) && !string.IsNullOrEmpty(info.Id))
        {
            try { info = await GetCaptureAsync(info.Id, ct); }
            catch (ProviderFailure) { /* keep what we have; fee shows up on a later read */ }
        }
        return info;
    }

    public async Task<AuthorizationInfo> VoidAsync(string requestKey, string authorizationId, CancellationToken ct)
    {
        try
        {
        await Replayable(() => Call<PaymentAuthorization?, VoidPaymentError>("VoidPayment",
            async t => await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey
            }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("VoidPayment", s, x) : new("VoidPayment", s, null, null, null, null, false), ct));
        }
        catch (ProviderFailure f) when (f.Status == 204) { } // voided: PayPal answers with an empty body
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    public async Task<RefundInfo> RefundAsync(string requestKey, string captureId, decimal? amount, string customId, string? note, CancellationToken ct)
    {
        var r = await Replayable(() => Call<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("RefundCapturedPayment",
            t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestKey,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = amount is null ? null : new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = Money(amount.Value) },
                    CustomId = customId,
                    NoteToPayer = note
                }
            }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("RefundCapturedPayment", s, x) : new("RefundCapturedPayment", s, null, null, null, null, false), ct));
        return new(r.Id ?? "", r.Status?.Value ?? "PENDING", Parse(r.Amount));
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Call<PayPalServerSdk.Models.Refund, GetRefundError>("GetRefund",
            t => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: t),
            (e, s) => e.TryGetError(out var x) ? FromError("GetRefund", s, x) : new("GetRefund", s, null, null, null, null, false), ct);
        return new(r.Id ?? refundId, r.Status?.Value ?? "PENDING", Parse(r.Amount));
    }

    // ---------------------------------------------------------------- vault

    /// <summary>Vaults a card. The card number goes to PayPal and nowhere else.</summary>
    public async Task<VaultedCard> VaultCardAsync(string requestKey, string buyerId, SetupTokenRequestCard card, CancellationToken ct)
    {
        var setup = await Replayable(() => Call<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken",
            t => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
            {
                PayPalRequestId = requestKey + "-setup",
                Body = new SetupTokenRequest
                {
                    PaymentSource = new SetupTokenRequestPaymentSource { Card = card }
                }
            }, cancellationToken: t),
            (e, s) => e.TryGetErrorPaymentMethodTokens(out var x) ? FromTokenError("CreateSetupToken", s, x) : new("CreateSetupToken", s, null, null, null, null, false), ct));

        if (setup.Status == PaymentTokenStatus.PayerActionRequired)
            throw new ProviderFailure("CreateSetupToken", 422, "PAYER_ACTION_REQUIRED",
                "the card needs a browser approval step", null, new[] { "PAYER_ACTION_REQUIRED" }, false);

        var token = await Replayable(() => Call<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken",
            t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestKey + "-token",
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken }
                    },
                    Customer = new Customer { MerchantCustomerId = MerchantCustomerId(buyerId) }
                }
            }, cancellationToken: t),
            (e, s) => e.TryGetErrorPaymentMethodTokens(out var x) ? FromTokenError("CreatePaymentToken", s, x) : new("CreatePaymentToken", s, null, null, null, null, false), ct));

        var c = token.PaymentSource?.Card;
        return new(token.Id ?? throw new ProviderFailure("CreatePaymentToken", null, null, "no vault id returned", null, null, false),
            c?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
            c?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? "",
            c?.Expiry ?? setup.PaymentSource?.Card?.Expiry);
    }

    private static string MerchantCustomerId(string buyerId) =>
        buyerId.Length <= 22 ? buyerId : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(buyerId)))[..22];

    /// <summary>Removes a vaulted card. A card PayPal no longer knows counts as removed.</summary>
    public async Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Call<bool, DeletePaymentTokenError>("DeletePaymentToken",
                async t => { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t); return true; },
                (e, s) => e.TryGetErrorPaymentMethodTokens(out var x) ? FromTokenError("DeletePaymentToken", s, x) : new("DeletePaymentToken", s, null, null, null, null, false), ct);
        }
        catch (ProviderFailure f) when (f.Status == 404) { }
    }

    // ---------------------------------------------------------------- reporting

    public async Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var r = await Call<SearchResponse, RawError>("SearchTransactions",
            t => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page
            }, cancellationToken: t),
            (e, s) => new ProviderFailure("SearchTransactions", s, null, TrimBody(e), null, null, false), ct);
        var list = r.TransactionDetails?.Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => i!).ToList()
                   ?? new List<TransactionInformation>();
        return new(list, r.TotalPages ?? 1, r.LastRefreshedDatetime);
    }

    private static string TrimBody(RawError e)
    {
        try { var b = e.ReadAsString(); return b.Length > 300 ? b[..300] : b; } catch { return ""; }
    }
}
