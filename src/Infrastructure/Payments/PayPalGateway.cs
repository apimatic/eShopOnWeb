using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record CardInput(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);
public record BillingAddressInput(string? CountryCode, string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode);

public record AuthResult(string PaypalOrderId, string? AuthorizationId, string? Status, decimal? Amount, string? Currency, string? ExpiresAt, bool PayerActionRequired);
public record AuthInfo(string Id, string? Status, string? ExpiresAt, decimal? Amount);
public record CaptureResult(string CaptureId, string? Status, decimal? Gross, decimal? Fee, decimal? Net, string? Currency);
public record RefundResult(string RefundId, string? Status);
public record VaultToken(string Id, string? PaypalCustomerId, string? MerchantCustomerId, string? Brand, string? LastDigits, string? Expiry, string? Name);
public record TransactionRecord(string TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency, string? InitiatedAt, string? InvoiceId, string? CustomField);
public record TransactionPage(IReadOnlyList<TransactionRecord> Items, int TotalPages, string? LastRefreshed);

/// <summary>A failed PayPal call. <see cref="Definite"/> is true when PayPal answered with a refusal (nothing was done);
/// false when the outcome is unknown (transport failure, timeout, unreadable 2xx).</summary>
public sealed class PayPalCallException : Exception
{
    public PayPalCallException(string operation, int? status, bool definite, string? name, string? providerMessage, string? debugId, string? issue, Exception? inner)
        : base($"PayPal {operation} failed" + (status is null ? "" : $" (HTTP {status})"), inner)
    {
        Operation = operation; Status = status; Definite = definite;
        ProviderName = name; ProviderMessage = providerMessage; DebugId = debugId; Issue = issue;
    }

    public string Operation { get; }
    public int? Status { get; }
    public bool Definite { get; }
    public string? ProviderName { get; }
    public string? ProviderMessage { get; }
    public string? DebugId { get; }
    public string? Issue { get; }
    public bool NotFound => Status == 404;

    public string Describe() =>
        $"{Operation}: {(Status is null ? "no answer" : "HTTP " + Status)}" +
        (ProviderName is null ? "" : $" {ProviderName}") +
        (Issue is null ? "" : $" [{Issue}]") +
        (ProviderMessage is null ? "" : $" - {ProviderMessage}") +
        (DebugId is null ? "" : $" (PayPal debug id {DebugId})");

    /// <summary>Maps to the status the eShop caller sees: provider refusals of the request are 422, our own credential/availability problems 502/503.</summary>
    public PaymentException ToPaymentException(string callerMessage)
    {
        int status = Status switch
        {
            null => 502,
            401 or 403 => 502,
            429 => 503,
            >= 500 => 502,
            404 => 502,
            _ => 422,
        };
        var msg = Definite || Status is null ? callerMessage : callerMessage;
        return new PaymentException(status, $"{msg} ({Describe()})", Issue ?? ProviderName, this);
    }
}

/// <summary>The only place that talks to PayPal, always through the PayPal Server SDK.</summary>
public sealed class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private const int MaxPages = 1000;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalOptions options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public string Currency => _options.CurrencyCode;

    public static string FormatAmount(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);

    private static decimal? ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    // ---------- error boundary ----------

    private static (string?, string?, string?, string?) Info(Error? e) =>
        (e?.Name, e?.Message, e?.DebugId, e?.Details?.FirstOrDefault()?.Issue);

    private static (string?, string?, string?, string?) Info(ErrorPaymentMethodTokens? e) =>
        (e?.Name, e?.Message, e?.DebugId, e?.Details?.FirstOrDefault()?.Issue);

    /// <summary>Runs one SDK call inside the per-call budget and translates every SDK failure into <see cref="PayPalCallException"/>.</summary>
    private async Task<T> Run<T, TError>(string op, Func<CancellationToken, Task<T>> call,
        Func<TError, (string?, string?, string?, string?)> read, CancellationToken ct, bool writeBudgetOnly = false)
        where TError : ApiError
    {
        // Writes run on the budget alone: a caller hanging up must not cut a write PayPal may already be carrying out.
        using var cts = writeBudgetOnly ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var (name, msg, debug, issue) = read(ex.Error);
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} {Issue} debug_id={DebugId}", op, (int)ex.StatusCode, name, issue, debug);
            throw new PayPalCallException(op, (int)ex.StatusCode, true, name, msg, debug, issue, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError("PayPal {Operation} returned an unreadable body: HTTP {Status}", op, (int)ex.StatusCode);
            throw new PayPalCallException(op, (int)ex.StatusCode, !success, null, "unreadable PayPal response", null, null, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status}", op, (int)ex.StatusCode);
            throw new PayPalCallException(op, (int)ex.StatusCode, true, null, null, null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} got no usable answer: {Kind}", op, ex.GetType().Name);
            throw new PayPalCallException(op, null, false, null, "PayPal did not answer", null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials could not be applied", op);
            throw new PayPalCallException(op, 401, true, null, "the merchant credentials were not accepted by PayPal", null, null, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new PayPalCallException(op, null, false, null, "PayPal call exceeded its time budget", null, null, ex);
        }
    }

    /// <summary>Repeats an identical write once (same PayPal-Request-Id) when its outcome is unknown, so PayPal answers with the original result.</summary>
    private static async Task<T> ConvergeWrite<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (PayPalCallException ex) when (!ex.Definite)
        {
            return await write();
        }
    }

    // ---------- orders: authorize ----------

    public Task<AuthResult> AuthorizeAsync(string requestId, string referenceId, decimal amount, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress),
            };
        var body = new OrderRequest
        {
            Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new PurchaseUnitRequest
                {
                    ReferenceId = referenceId,
                    CustomId = referenceId,
                    Amount = new AmountWithBreakdown { CurrencyCode = _options.CurrencyCode, Value = FormatAmount(amount) },
                },
            ],
            PaymentSource = new PaymentSource { Card = cardRequest },
        };

        return ConvergeWrite(async () =>
        {
            var order = await Run<PayPalServerSdk.Models.Order, CreateOrderError>("create order",
                t => _client.Orders.CreateOrder(new PayPalServerSdk.Requests.Orders.CreateOrderRequest
                {
                    Body = body,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);

            if (RequiresPayerAction(order))
                return new AuthResult(order.Id ?? "", null, order.Status?.Value, null, null, null, true);

            var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            if (auth is null)
            {
                // Not authorized in one step: ask PayPal to authorize the order we just created.
                var authorized = await Run<OrderAuthorizeResponse, AuthorizeOrderError>("authorize order",
                    t => _client.Orders.AuthorizeOrder(new PayPalServerSdk.Requests.Orders.AuthorizeOrderRequest
                    {
                        Id = order.Id!,
                        PayPalRequestId = requestId + "-a",
                        Prefer = "return=representation",
                    }, cancellationToken: t),
                    e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
                if (authorized.Status?.Is("PAYER_ACTION_REQUIRED") == true)
                    return new AuthResult(order.Id ?? "", null, authorized.Status?.Value, null, null, null, true);
                auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            }

            return new AuthResult(order.Id ?? "", auth?.Id, auth?.Status?.Value, ParseAmount(auth?.Amount?.Value), auth?.Amount?.CurrencyCode, auth?.ExpirationTime, false);
        });
    }

    private static bool RequiresPayerAction(PayPalServerSdk.Models.Order order) =>
        order.Status?.Is("PAYER_ACTION_REQUIRED") == true ||
        (order.Links?.Any(l => l.Rel is not null &&
            (l.Rel.Contains("approve", StringComparison.OrdinalIgnoreCase) || l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase))) ?? false);

    private static PayPalServerSdk.Models.Address? ToAddress(BillingAddressInput? a) =>
        new PayPalServerSdk.Models.Address
        {
            CountryCode = string.IsNullOrWhiteSpace(a?.CountryCode) ? "US" : a!.CountryCode!,
            AddressLine1 = a?.AddressLine1,
            AddressLine2 = a?.AddressLine2,
            AdminArea2 = a?.City,
            AdminArea1 = a?.State,
            PostalCode = a?.PostalCode,
        };

    // ---------- payments: authorization / capture / void / refund ----------

    public async Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Run<PaymentAuthorization, GetAuthorizedPaymentError>("get authorization",
            t => _client.Payments.GetAuthorizedPayment(new PayPalServerSdk.Requests.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Info(x) : default, ct);
        return new AuthInfo(a.Id ?? authorizationId, a.Status?.Value, a.ExpirationTime, ParseAmount(a.Amount?.Value));
    }

    /// <summary>Renews an authorization; returns the id to use from now on (PayPal may issue a new one).</summary>
    public Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, decimal amount, CancellationToken ct) =>
        ConvergeWrite(async () =>
        {
            var a = await Run<PaymentAuthorization, ReauthorizePaymentError>("reauthorize",
                t => _client.Payments.ReauthorizePayment(new PayPalServerSdk.Requests.Payments.ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = _options.CurrencyCode, Value = FormatAmount(amount) } },
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
            return new AuthInfo(a.Id ?? authorizationId, a.Status?.Value, a.ExpirationTime, ParseAmount(a.Amount?.Value));
        });

    public Task<CaptureResult> CaptureAsync(string authorizationId, string requestId, decimal amount, string invoiceId, CancellationToken ct) =>
        ConvergeWrite(async () =>
        {
            var c = await Run<CapturedPayment, CaptureAuthorizedPaymentError>("capture",
                t => _client.Payments.CaptureAuthorizedPayment(new PayPalServerSdk.Requests.Payments.CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Money { CurrencyCode = _options.CurrencyCode, Value = FormatAmount(amount) },
                        FinalCapture = true,
                        InvoiceId = invoiceId,
                    },
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
            return ToCapture(c);
        });

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run<CapturedPayment, GetCapturedPaymentError>("get capture",
            t => _client.Payments.GetCapturedPayment(new PayPalServerSdk.Requests.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Info(x) : default, ct);
        return ToCapture(c);
    }

    private static CaptureResult ToCapture(CapturedPayment c) =>
        new(c.Id ?? "", c.Status?.Value, ParseAmount(c.Amount?.Value) ?? ParseAmount(c.SellerReceivableBreakdown?.GrossAmount?.Value),
            ParseAmount(c.SellerReceivableBreakdown?.PaypalFee?.Value), ParseAmount(c.SellerReceivableBreakdown?.NetAmount?.Value),
            c.Amount?.CurrencyCode);

    public Task VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        ConvergeWrite(async () =>
        {
            await Run<PaymentAuthorization?, VoidPaymentError>("void authorization",
                t => _client.Payments.VoidPayment(new PayPalServerSdk.Requests.Payments.VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
            return 0;
        });

    public Task<RefundResult> RefundAsync(string captureId, string requestId, decimal amount, string customId, CancellationToken ct) =>
        ConvergeWrite(async () =>
        {
            var r = await Run<Refund, RefundCapturedPaymentError>("refund",
                t => _client.Payments.RefundCapturedPayment(new PayPalServerSdk.Requests.Payments.RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest
                    {
                        Amount = new Money { CurrencyCode = _options.CurrencyCode, Value = FormatAmount(amount) },
                        CustomId = customId,
                    },
                }, cancellationToken: t),
                e => e.TryGetError(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
            return new RefundResult(r.Id ?? "", r.Status?.Value);
        });

    // ---------- vault ----------

    public Task<VaultToken> CreateVaultTokenAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct) =>
        ConvergeWrite(async () =>
        {
            var tok = await Run<PaymentTokenResponse, CreatePaymentTokenError>("save card",
                t => _client.Vault.CreatePaymentToken(new PayPalServerSdk.Requests.Vault.CreatePaymentTokenRequest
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
                                BillingAddress = ToAddress(card.BillingAddress),
                            },
                        },
                    },
                }, cancellationToken: t),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
            return ToToken(tok);
        });

    private static VaultToken ToToken(PaymentTokenResponse t)
    {
        var c = t.PaymentSource?.Card;
        return new VaultToken(t.Id ?? "", t.Customer?.Id, t.Customer?.MerchantCustomerId, c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name);
    }

    /// <summary>All of a customer's vaulted tokens (every page). Throws if the walk cannot be completed - never a partial answer.</summary>
    public async Task<IReadOnlyList<VaultToken>> ListVaultTokensAsync(string customerId, CancellationToken ct)
    {
        var all = new List<VaultToken>();
        var page = 1;
        while (true)
        {
            var current = page;
            var resp = await Run<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("list saved cards",
                t => _client.Vault.ListCustomerPaymentTokens(new PayPalServerSdk.Requests.Vault.ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId,
                    Page = current,
                    PageSize = 10,
                    TotalRequired = true,
                }, cancellationToken: t),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, ct);
            if (resp.PaymentTokens is not null) all.AddRange(resp.PaymentTokens.Select(ToToken));
            var totalPages = resp.TotalPages ?? 1;
            if (page >= totalPages || resp.PaymentTokens is null || resp.PaymentTokens.Count == 0) break;
            if (++page > MaxPages)
                throw new PayPalCallException("list saved cards", null, false, null, "too many pages", null, null, null);
        }
        return all;
    }

    /// <summary>Deletes a vault token. A token PayPal no longer knows counts as deleted.</summary>
    public async Task DeleteVaultTokenAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("delete saved card",
                async t => { await _client.Vault.DeletePaymentToken(new PayPalServerSdk.Requests.Vault.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t); return true; },
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, ct, writeBudgetOnly: true);
        }
        catch (PayPalCallException ex) when (ex.NotFound)
        {
            // already gone
        }
    }

    // ---------- transaction search ----------

    public async Task<TransactionPage> SearchTransactionsPageAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        const string op = "transaction search";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        SearchResponse resp;
        try
        {
            resp = await _client.TransactionSearch.SearchTransactions(new PayPalServerSdk.Requests.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = Rfc3339(start),
                EndDate = Rfc3339(end),
                Page = page,
                PageSize = 100,
                Fields = "transaction_info",
            }, cancellationToken: cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status}", op, (int)ex.StatusCode);
            throw new PayPalCallException(op, (int)ex.StatusCode, true, null, "PayPal rejected the search", null, null, ex);
        }
        catch (ApiException ex)
        {
            throw new PayPalCallException(op, (int)ex.StatusCode, (int)ex.StatusCode >= 400, null, "unreadable PayPal response", null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new PayPalCallException(op, null, false, null, "PayPal did not answer", null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new PayPalCallException(op, 401, true, null, "the merchant credentials were not accepted by PayPal", null, null, ex);
        }
        var items = (resp.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i?.TransactionId is not null)
            .Select(i => new TransactionRecord(i!.TransactionId!, i.TransactionEventCode, i.TransactionStatus, ParseAmount(i.TransactionAmount?.Value),
                i.TransactionAmount?.CurrencyCode, i.TransactionInitiationDate, i.InvoiceId, i.CustomField)).ToList();
        return new TransactionPage(items, resp.TotalPages ?? 1, resp.LastRefreshedDatetime);
    }

    /// <summary>Finds the capture PayPal holds for an order (used to adopt a capture whose answer was lost).</summary>
    public async Task<string?> FindCaptureIdAsync(string paypalOrderId, CancellationToken ct)
    {
        var order = await Run<PayPalServerSdk.Models.Order, GetOrderError>("get order",
            t => _client.Orders.GetOrder(new PayPalServerSdk.Requests.Orders.GetOrderRequest { Id = paypalOrderId }, cancellationToken: t),
            e => e.TryGetError(out var x) ? Info(x) : default, ct);
        return order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault()?.Id;
    }

    /// <summary>The vault token as PayPal knows it, or null when PayPal no longer has it.</summary>
    public async Task<VaultToken?> GetVaultTokenAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            var tok = await Run<PaymentTokenResponse, GetPaymentTokenError>("get saved card",
                t => _client.Vault.GetPaymentToken(new PayPalServerSdk.Requests.Vault.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, ct);
            return ToToken(tok);
        }
        catch (PayPalCallException ex) when (ex.NotFound)
        {
            return null;
        }
    }

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
