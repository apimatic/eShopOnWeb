using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The only class that talks to the Maxio SDK. Applies the total time budget and translates every SDK failure into
/// a <see cref="SubscriptionException"/> (or an explicit "unknown outcome" signal for writes).
/// </summary>
public class MaxioBillingGateway
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>Thrown by a write whose outcome could not be determined (connection failure, unreadable 2xx).</summary>
    public sealed class UnknownOutcomeException : Exception
    {
        public UnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
    }

    public Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        return Guard(async token =>
        {
            var plans = new List<PlanDto>();
            var truncated = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: token);

                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p == null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                    plans.Add(new PlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name ?? p.Handle,
                        Description = p.Description,
                        PriceInCents = p.PriceInCents ?? 0,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit?.ToString(),
                    });
                }

                if (items.Count < PerPage) break;
                if (page == MaxPages) truncated = true;
            }
            return new PlanList { Plans = plans, Truncated = truncated };
        }, ct);
    }

    /// <summary>Finds the customer by reference, creating it when absent. Safe to repeat.</summary>
    public Task<int> EnsureCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct)
    {
        return Guard(async token =>
        {
            var existing = await TryReadCustomerAsync(reference, token);
            if (existing != null) return existing.Value;

            try
            {
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: token);
                return created.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");
            }
            catch (Exception ex) when (ex is ApiException<CreateCustomerError> or SdkConnectionException or ResponseDeserializationException)
            {
                // Ambiguous or refused write: settle by re-reading with the reference we sent.
                var again = await TryReadCustomerAsync(reference, token);
                if (again != null) return again.Value;
                throw;
            }
        }, ct);
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken token)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the subscription. On a connection failure/unreadable 2xx the outcome is settled by looking it up by the
    /// reference we sent; if still unknown, <see cref="UnknownOutcomeException"/> is thrown.
    /// </summary>
    public async Task<SubscriptionDto> CreateSubscriptionAsync(string planHandle, int customerId, string reference, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        // No card capture: the first balance is invoiced (remittance) instead of charged to a payment method.
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                    },
                },
            }, cancellationToken: cts.Token);
            return ToDto(response.Subscription, planHandle, reference)
                ?? throw new UnknownOutcomeException("Billing provider returned no subscription.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300))
        {
            _logger.LogWarning(ex, "CreateSubscription outcome unknown for {Reference}; reconciling", reference);
            SubscriptionDto? found = null;
            try
            {
                using var settle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                settle.CancelAfter(Budget);
                found = await FindByReferenceInternalAsync(reference, planHandle, settle.Token);
            }
            catch (Exception inner) when (inner is SdkException or OperationCanceledException)
            {
                _logger.LogWarning(inner, "Reconciliation lookup failed for {Reference}", reference);
            }
            if (found != null) return found;
            throw new UnknownOutcomeException("The outcome of the subscription request is unknown.", ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");
            _logger.LogWarning("Maxio refused CreateSubscription for {Reference}: HTTP {Status} {Detail}", reference, (int)ex.StatusCode, detail);
            throw Translate(ex.StatusCode, detail, ex);
        }
        catch (Exception ex) when (ex is not SubscriptionException and not UnknownOutcomeException)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw TranslateGeneric(ex);
        }
    }

    public Task<SubscriptionDto?> FindByReferenceAsync(string reference, string planHandle, CancellationToken ct)
        => Guard(token => FindByReferenceInternalAsync(reference, planHandle, token), ct);

    private async Task<SubscriptionDto?> FindByReferenceInternalAsync(string reference, string planHandle, CancellationToken token)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: token);
            return ToDto(r.Subscription, planHandle, reference);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<SubscriptionDto> ReadSubscriptionAsync(int subscriptionId, string planHandle, string reference, CancellationToken ct)
    {
        return Guard(async token =>
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token);
            return ToDto(r.Subscription, planHandle, reference)
                ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
        }, ct);
    }

    private static SubscriptionDto? ToDto(Subscription? s, string planHandle, string reference)
    {
        if (s == null) return null;
        return new SubscriptionDto
        {
            PlanHandle = s.Product?.Handle ?? planHandle,
            PlanName = s.Product?.Name,
            PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
            State = s.State?.ToString(),
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            MaxioSubscriptionId = s.Id,
            Reference = s.Reference ?? reference,
        };
    }

    /// <summary>Applies the total budget and the shared SDK-failure to caller-safe-failure ladder.</summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException and not UnknownOutcomeException)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw TranslateGeneric(ex);
        }
    }

    private SubscriptionException TranslateGeneric(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> api:
                return Translate(api.StatusCode, api.Error.Match(
                    onCustomerErrorResponse1: _ => "customer could not be created",
                    otherwise: raw => $"HTTP {(int)raw.StatusCode}"), ex);
            case ApiException api:
                // 2xx body drift, 401/403 (our credentials), 429 (our quota), 5xx, unmapped 4xx
                _logger.LogError("Maxio call failed: HTTP {Status} {Type}", (int)api.StatusCode, ex.GetType().Name);
                return new SubscriptionException(502, "Billing provider error.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(504, "Billing provider timed out.", ex);
            case OperationCanceledException:
                _logger.LogError("Maxio call exceeded the {Budget}s budget", Budget.TotalSeconds);
                return new SubscriptionException(504, "Billing provider timed out.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionException(503, "Billing provider unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or not applicable");
                return new SubscriptionException(502, "Billing provider unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionException(500, "Unexpected billing failure.", ex);
        }
    }

    // A 4xx Maxio gave about the caller's request is handed back as 422; auth/quota/5xx are ours -> 5xx.
    private static SubscriptionException Translate(HttpStatusCode status, string detail, Exception ex) => (int)status switch
    {
        401 or 403 => new SubscriptionException(502, "Billing provider unavailable.", ex),
        429 => new SubscriptionException(503, "Billing provider temporarily unavailable.", ex),
        >= 400 and < 500 => new SubscriptionException(422, "Subscription rejected: " + detail, ex),
        _ => new SubscriptionException(502, "Billing provider error.", ex),
    };
}
