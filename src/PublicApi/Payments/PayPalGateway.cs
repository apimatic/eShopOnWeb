using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core;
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

/// <summary>
/// The only place the PayPal Server SDK is called. Translates every SDK failure into a <see cref="PaymentException"/>
/// with a caller-safe message and PayPal's debug id. Card details pass through here and are never logged.
/// </summary>
public class PayPalGateway
{
    /// <summary>Every write is sent exactly once: the SDK never resends it. Reads keep the client's retries.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    /// <summary>Upper bound for one gateway call (all attempts); writes ignore the caller's abort token.</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(75);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    // ---------------------------------------------------------------- orders / authorization

    public async Task<string> CreateOrderAsync(int orderId, int attempt, decimal amount, string currency, CancellationToken ct)
    {
        var order = await Write("CreateOrder", ct, t => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = $"eshop-{orderId}-create-{attempt}",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                        Amount = new AmountWithBreakdown
                        {
                            CurrencyCode = currency,
                            Value = PayPalSettings.FormatAmount(amount),
                        },
                    },
                ],
            },
        }, SendOnce, t), e => e is ApiException<CreateOrderError> ex ? Info(ex.Error) : null);
        if (string.IsNullOrEmpty(order.Id))
            throw new PaymentException(502, "provider_bad_response", "PayPal did not return an order id.");
        return order.Id;
    }

    public async Task<AuthorizeResult> AuthorizeAsync(int orderId, int attempt, string payPalOrderId, CardInput? card,
        string? vaultId, CancellationToken ct)
    {
        var source = new CardRequest();
        if (vaultId is not null)
        {
            source = new CardRequest { VaultId = vaultId };
        }
        else if (card is not null)
        {
            source = new CardRequest
            {
                Name = card.Name,
                Number = card.NormalizedNumber,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress),
            };
        }

        var resp = await Write("AuthorizeOrder", ct, t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = $"eshop-{orderId}-auth-{attempt}",
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = source },
            },
        }, SendOnce, t), e => e is ApiException<AuthorizeOrderError> ex ? Info(ex.Error) : null);

        if (resp.Status == OrderStatus.PayerActionRequired
            || (resp.Links?.Any(l => l.Rel == "payer-action") ?? false))
            return new AuthorizeResult(true, resp.Status?.Value, null, null, null);

        var auth = resp.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var card2 = resp.PaymentSource?.Card;
        return new AuthorizeResult(false, resp.Status?.Value, card2?.Brand?.Value, card2?.LastDigits,
            auth is null ? null : ToInfo(auth.Id, auth.Status, auth.Amount, auth.ExpirationTime, auth.CreateTime));
    }

    /// <summary>Reads back an order's authorization (used to settle an unknown authorize outcome).</summary>
    public async Task<(string? Status, AuthorizationInfo? Authorization)> FindAuthorizationAsync(string payPalOrderId,
        CancellationToken ct)
    {
        var order = await Read("GetOrder", ct, t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, null, t),
            e => e is ApiException<GetOrderError> ex ? Info(ex.Error) : null);
        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return (order.Status?.Value,
            auth is null ? null : ToInfo(auth.Id, auth.Status, auth.Amount, auth.ExpirationTime, auth.CreateTime));
    }

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Read("GetAuthorizedPayment", ct,
            t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, null, t),
            e => e is ApiException<GetAuthorizedPaymentError> ex ? Info(ex.Error) : null);
        return ToInfo(a.Id ?? authorizationId, a.Status, a.Amount, a.ExpirationTime, a.CreateTime)!;
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, int sequence, decimal amount,
        string currency, CancellationToken ct)
    {
        await Write("ReauthorizePayment", ct, t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = $"reauth-{authorizationId}-{sequence}",
            Body = new ReauthorizeRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = PayPalSettings.FormatAmount(amount) },
            },
        }, SendOnce, t), e => e is ApiException<ReauthorizePaymentError> ex ? Info(ex.Error) : null);
        // the reply may carry only id/status: read the live authorization (new id possible)
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    public async Task<AuthorizationInfo> VoidAsync(string authorizationId, CancellationToken ct)
    {
        await Write("VoidPayment", ct, t => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = $"void-{authorizationId}",
        }, SendOnce, t), e => e is ApiException<VoidPaymentError> ex ? Info(ex.Error) : null);
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    // ---------------------------------------------------------------- capture / refund

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string currency, CancellationToken ct)
    {
        var cap = await Write("CaptureAuthorizedPayment", ct, t => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = $"capture-{authorizationId}",
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalSettings.FormatAmount(amount) },
                    FinalCapture = true,
                },
            }, SendOnce, t), e => e is ApiException<CaptureAuthorizedPaymentError> ex ? Info(ex.Error) : null);
        var info = ToCapture(cap);
        if (info.Fee is null || info.Net is null)
        {
            // The breakdown can be absent from the capture reply: read what PayPal reports for the capture.
            try { info = await GetCaptureAsync(info.Id, ct); }
            catch (PaymentException ex) { _logger.LogWarning(ex, "Capture {CaptureId} fee/net read-back failed", info.Id); }
        }
        return info;
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var cap = await Read("GetCapturedPayment", ct,
            t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, null, t),
            e => e is ApiException<GetCapturedPaymentError> ex ? Info(ex.Error) : null);
        return ToCapture(cap);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, string requestId, decimal amount, string currency,
        string customId, CancellationToken ct)
    {
        var r = await Write("RefundCapturedPayment", ct, t => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalSettings.FormatAmount(amount) },
                    CustomId = customId,
                },
            }, SendOnce, t), e => e is ApiException<RefundCapturedPaymentError> ex ? Info(ex.Error) : null);
        if (string.IsNullOrEmpty(r.Id))
            throw new PaymentException(502, "provider_bad_response", "PayPal did not return a refund id.");
        return new RefundInfo(r.Id, r.Status?.Value ?? "PENDING", Parse(r.Amount?.Value) ?? amount, r.Amount?.CurrencyCode ?? currency);
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Read("GetRefund", ct, t => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, null, t),
            e => e is ApiException<GetRefundError> ex ? Info(ex.Error) : null);
        return new RefundInfo(r.Id ?? refundId, r.Status?.Value ?? "UNKNOWN", Parse(r.Amount?.Value), r.Amount?.CurrencyCode);
    }

    // ---------------------------------------------------------------- vault

    public async Task<VaultedCard> SaveCardAsync(string attemptId, string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var setup = await Write("CreateSetupToken", ct, t => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
        {
            PayPalRequestId = $"pm-setup-{attemptId}",
            Body = new SetupTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new SetupTokenRequestPaymentSource
                {
                    Card = new SetupTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.NormalizedNumber,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = ToAddress(card.BillingAddress),
                    },
                },
            },
        }, SendOnce, t), e => e is ApiException<CreateSetupTokenError> ex ? Info(ex.Error) : null);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired
            || (setup.Links?.Any(l => l.Rel == "approve" || l.Rel == "payer-action") ?? false))
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve this card in a browser, which this API does not support.");
        if (string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(502, "provider_bad_response", "PayPal did not return a setup token.");

        var token = await Write("CreatePaymentToken", ct, t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = $"pm-token-{attemptId}",
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken },
                },
            },
        }, SendOnce, t), e => e is ApiException<CreatePaymentTokenError> ex ? Info(ex.Error) : null);
        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "provider_bad_response", "PayPal did not return a payment token.");

        var c = token.PaymentSource?.Card;
        var sc = setup.PaymentSource?.Card;
        return new VaultedCard(token.Id, (c?.Brand ?? sc?.Brand)?.Value, c?.LastDigits ?? sc?.LastDigits,
            c?.Expiry ?? sc?.Expiry ?? card.Expiry, c?.Name ?? sc?.Name ?? card.Name);
    }

    /// <summary>Deletes the vaulted token. A token PayPal no longer knows counts as deleted.</summary>
    public async Task DeleteCardAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Write<object?>("DeletePaymentToken", ct, async t =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, SendOnce, t);
                return null;
            }, e => e is ApiException<DeletePaymentTokenError> ex ? Info(ex.Error) : null);
        }
        catch (PaymentException ex) when (ex.StatusCode == 404)
        {
            _logger.LogInformation("Vault token already absent at PayPal; treating delete as done");
        }
    }

    // ---------------------------------------------------------------- reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var r = await Read("SearchTransactions", ct, t => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = Rfc3339(start),
            EndDate = Rfc3339(end),
            PageSize = 500,
            Page = page,
            BalanceAffectingRecordsOnly = "N",
        }, null, t), e => e is ApiException<RawError> ex ? RawInfo(ex.Error) : null);

        var rows = new List<PayPalTransaction>();
        foreach (var d in r.TransactionDetails ?? [])
        {
            var i = d.TransactionInfo;
            if (i?.TransactionId is null) continue;
            DateTimeOffset? initiated = DateTimeOffset.TryParse(i.TransactionInitiationDate, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
            rows.Add(new PayPalTransaction(i.TransactionId, i.PaypalReferenceId, i.TransactionEventCode,
                i.TransactionStatus, Parse(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode,
                Parse(i.FeeAmount?.Value), initiated, i.CustomField, i.InvoiceId));
        }
        DateTimeOffset? refreshed = DateTimeOffset.TryParse(r.LastRefreshedDatetime, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var lr) ? lr : null;
        return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1, refreshed);
    }

    public static string Rfc3339(DateTimeOffset d) =>
        d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- helpers

    private static decimal? Parse(string? v) =>
        v is not null && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static Address? ToAddress(BillingAddressInput? a) => a is null || string.IsNullOrWhiteSpace(a.CountryCode)
        ? null
        : new Address
        {
            AddressLine1 = a.AddressLine1,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode.Trim().ToUpperInvariant(),
        };

    private static AuthorizationInfo? ToInfo(string? id, AuthorizationStatus? status, Money? amount, string? expires, string? created)
    {
        if (id is null) return null;
        return new AuthorizationInfo(id, status?.Value ?? "UNKNOWN", Parse(amount?.Value) ?? 0m, amount?.CurrencyCode ?? string.Empty,
            DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e : null,
            DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c) ? c : null);
    }

    private static CaptureInfo ToCapture(CapturedPayment c) => new(
        c.Id ?? throw new PaymentException(502, "provider_bad_response", "PayPal did not return a capture id."),
        c.Status?.Value ?? "UNKNOWN",
        Parse(c.Amount?.Value),
        Parse(c.SellerReceivableBreakdown?.GrossAmount?.Value),
        Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value),
        Parse(c.SellerReceivableBreakdown?.NetAmount?.Value),
        c.Amount?.CurrencyCode);

    /// <summary>Case B operations (no typed error): read PayPal's JSON error body defensively.</summary>
    private static ErrInfo? RawInfo(RawError raw)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw.ReadAsString());
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            string? S(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var issues = new List<string>();
            if (root.TryGetProperty("details", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in d.EnumerateArray())
                    if (item.TryGetProperty("issue", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.String)
                        issues.Add(i.GetString()!);
            return new ErrInfo(S("name"), S("message"), S("debug_id"), issues);
        }
        catch (Exception) { return null; }
    }

    private static ErrInfo? Info(ApiError error)
    {
        switch (error)
        {
            case CreateSetupTokenError or CreatePaymentTokenError or DeletePaymentTokenError or GetPaymentTokenError
                or ListCustomerPaymentTokensError:
                return TokenInfo(error);
            default:
                return StdInfo(error);
        }
    }

    private static ErrInfo? StdInfo(ApiError error)
    {
        // Typed bodies (name/message/debug_id) are exposed by TryGetError on every orders/payments error type.
        Error? body = error switch
        {
            CreateOrderError x when x.TryGetError(out var b) => b,
            AuthorizeOrderError x when x.TryGetError(out var b) => b,
            GetOrderError x when x.TryGetError(out var b) => b,
            GetAuthorizedPaymentError x when x.TryGetError(out var b) => b,
            ReauthorizePaymentError x when x.TryGetError(out var b) => b,
            VoidPaymentError x when x.TryGetError(out var b) => b,
            CaptureAuthorizedPaymentError x when x.TryGetError(out var b) => b,
            GetCapturedPaymentError x when x.TryGetError(out var b) => b,
            RefundCapturedPaymentError x when x.TryGetError(out var b) => b,
            GetRefundError x when x.TryGetError(out var b) => b,
            _ => null,
        };
        return body is null ? null : new ErrInfo(body.Name, body.Message, body.DebugId,
            (body.Details ?? []).Select(d => d.Issue).ToList());
    }

    private static ErrInfo? TokenInfo(ApiError error)
    {
        ErrorPaymentMethodTokens? body = error switch
        {
            CreateSetupTokenError x when x.TryGetErrorPaymentMethodTokens(out var b) => b,
            CreatePaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var b) => b,
            DeletePaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var b) => b,
            GetPaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var b) => b,
            ListCustomerPaymentTokensError x when x.TryGetErrorPaymentMethodTokens(out var b) => b,
            _ => null,
        };
        return body is null ? null : new ErrInfo(body.Name, body.Message, body.DebugId,
            (body.Details ?? []).Select(d => d.Issue).ToList());
    }

    private Task<T> Write<T>(string op, CancellationToken requestAborted, Func<CancellationToken, Task<T>> call,
        Func<Exception, ErrInfo?> info) => Run(op, true, CancellationToken.None, call, info);

    private Task<T> Read<T>(string op, CancellationToken requestAborted, Func<CancellationToken, Task<T>> call,
        Func<Exception, ErrInfo?> info) => Run(op, false, requestAborted, call, info);

    /// <summary>One catch ladder for every call: same failure kind, same outcome, at every call site.</summary>
    private async Task<T> Run<T>(string op, bool write, CancellationToken abort, Func<CancellationToken, Task<T>> call,
        Func<Exception, ErrInfo?> info)
    {
        // Writes run on the call budget alone: a hung-up client must not cut a call after PayPal may have acted.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(CallBudget);
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded in {ElapsedMs} ms", op, sw.ElapsedMilliseconds);
            return result;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var e = info(ex);
            var status = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} debug_id={DebugId} in {ElapsedMs} ms",
                op, status, e?.Name, e?.DebugId, sw.ElapsedMilliseconds);
            throw Map(status, e, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, status);
            if (status is >= 200 and < 300)
                throw Unknown(op, write, ex);
            throw Map(status, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {Operation} timed out after {Timeout}", op, ex.Timeout);
            throw Unknown(op, write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} connection failure: {Reason}", op, ex.InnerException?.GetType().Name);
            throw Unknown(op, write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PaymentException(502, "provider_auth_failure", "The payment provider could not be reached with the configured credentials.", inner: ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !abort.IsCancellationRequested)
        {
            _logger.LogError("PayPal {Operation} exceeded the {Budget} call budget", op, CallBudget);
            throw Unknown(op, write, null);
        }
    }

    private static PaymentException Unknown(string op, bool write, Exception? inner) => write
        ? new PaymentException(502, "outcome_unknown",
            $"The payment provider did not answer {op} in time; whether it took effect is unknown. Repeat the request to settle it.", inner: inner)
        : new PaymentException(502, "provider_unavailable", "The payment provider is not answering; try again.", inner: inner);

    private static PaymentException Map(int status, ErrInfo? e, Exception inner)
    {
        var issues = e?.Issues ?? Array.Empty<string>();
        var detail = e?.Message ?? "The payment provider rejected the request.";
        switch (status)
        {
            case 401 or 403:
                // OUR credentials: the caller cannot fix it.
                return new PaymentException(502, "provider_auth_failure", "The payment provider is unavailable.", e?.DebugId, inner: inner);
            case 429:
                return new PaymentException(503, "provider_rate_limited", "The payment provider is busy; try again shortly.", e?.DebugId, inner: inner);
            case 404:
                return new PaymentException(404, "provider_not_found", detail, e?.DebugId, issues, inner);
            case 409:
                return new PaymentException(409, "provider_conflict", detail, e?.DebugId, issues, inner);
            case 400 or 422:
                var declined = issues.Any(i => i.Contains("DECLINED", StringComparison.OrdinalIgnoreCase)
                    || i.Contains("INSTRUMENT", StringComparison.OrdinalIgnoreCase));
                var challenge = issues.Any(i => i.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase)
                    || i.Contains("3D_SECURE", StringComparison.OrdinalIgnoreCase)
                    || i.Contains("THREE_D", StringComparison.OrdinalIgnoreCase));
                if (challenge)
                    return new PaymentException(409, "payer_action_required",
                        "PayPal requires the shopper to approve this payment in a browser, which this API does not support.",
                        e?.DebugId, issues, inner);
                return new PaymentException(declined ? 402 : 422, declined ? "payment_declined" : "provider_rejected", detail,
                    e?.DebugId, issues, inner);
            default:
                return new PaymentException(502, "provider_error", "The payment provider failed to process the request.", e?.DebugId, inner: inner);
        }
    }
}
