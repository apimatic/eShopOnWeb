using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio-backed implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Idempotency strategy (a double-click must never create two customers/subscriptions):
///  - The billing customer is keyed by a stable application-side reference (the eShopOnWeb
///    user name). Customers are looked up by reference before creation, and a 422 "reference
///    already taken" race is resolved by re-fetching the existing customer.
///  - Before creating a subscription, the customer's existing subscriptions are listed and a
///    live subscription to the same plan is returned as-is instead of creating a duplicate.
///  - A per-reference async lock serializes concurrent enrollments for the same customer
///    within the process, closing the check-then-create race window.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Subscription states in which a subscription is still considered live for idempotency
    /// purposes (values from the Maxio OpenAPI Subscription-State-Filter enum). A customer
    /// with one of these states on a plan is not enrolled onto that plan again.
    /// </summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "past_due",
        "on_hold",
        "trialing",
        "pending_cancellation",
        "expired_cards",
        "unpaid",
        "suspended"
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnrollmentLocks = new(StringComparer.Ordinal);

    private readonly IMaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        IMaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        IAppLogger<MaxioSubscriptionBillingService> logger)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ResolveProductFamilyHandle();

        // GET /product_families/handle:{handle}/products.json — handles are stable across re-seeds; ids are not.
        var products = await _apiClient.ListFamilyProductsAsync($"handle:{familyHandle}", cancellationToken);

        var plans = products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .ToList();

        _logger.LogInformation("Listed {Count} subscription plans from Maxio product family '{FamilyHandle}'.", plans.Count, familyHandle);
        return plans;
    }

    public async Task<SubscriptionEnrollmentResult> EnrollAsync(SubscriptionEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        Guard.NotBlank(request.CustomerReference, nameof(request.CustomerReference));
        Guard.NotBlank(request.PlanHandle, nameof(request.PlanHandle));

        var enrollmentLock = EnrollmentLocks.GetOrAdd(request.CustomerReference, _ => new SemaphoreSlim(1, 1));
        await enrollmentLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(request, cancellationToken);

            var existingSubscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var liveSubscription = existingSubscriptions.FirstOrDefault(subscription =>
                IsLiveState(subscription.State) &&
                string.Equals(subscription.Product?.Handle, request.PlanHandle, StringComparison.OrdinalIgnoreCase));

            if (liveSubscription is not null)
            {
                _logger.LogInformation(
                    "Customer '{Reference}' already has live subscription {SubscriptionId} to plan '{PlanHandle}'; returning it without creating a duplicate.",
                    request.CustomerReference, liveSubscription.Id, request.PlanHandle);

                return new SubscriptionEnrollmentResult
                {
                    Customer = MapCustomer(customer),
                    Subscription = MapSubscription(liveSubscription),
                    Created = false
                };
            }

            var created = await CreateSubscriptionWithPaymentFallbackAsync(request.PlanHandle, customer.Id, cancellationToken);

            _logger.LogInformation(
                "Enrolled customer '{Reference}' (Maxio customer {CustomerId}) onto plan '{PlanHandle}' as subscription {SubscriptionId} in state '{State}'.",
                request.CustomerReference, customer.Id, request.PlanHandle, created.Id, created.State);

            return new SubscriptionEnrollmentResult
            {
                Customer = MapCustomer(customer),
                Subscription = MapSubscription(created),
                Created = true
            };
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(customerReference));
        }

        var customer = await _apiClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — no billing customer exists yet.
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    /// <summary>
    /// Creates the subscription using the site's default collection behavior. If Maxio
    /// rejects the signup because no payment method is on file for the initial balance
    /// (a 422 on sites that cannot capture a card at signup), retries as a remittance
    /// subscription — a Create-Subscription option defined by the Maxio OpenAPI spec
    /// (Collection-Method: automatic | remittance | prepaid) that activates the
    /// subscription without card capture.
    /// </summary>
    private async Task<Dto.MaxioSubscription> CreateSubscriptionWithPaymentFallbackAsync(
        string planHandle, long customerId, CancellationToken cancellationToken)
    {
        try
        {
            return await _apiClient.CreateSubscriptionAsync(new Dto.MaxioCreateSubscription
            {
                ProductHandle = planHandle,
                CustomerId = customerId
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (IsMissingPaymentMethod(ex))
        {
            _logger.LogInformation(
                "Maxio requires a payment method for the plan '{PlanHandle}' signup balance; retrying with remittance collection.",
                planHandle);

            return await _apiClient.CreateSubscriptionAsync(new Dto.MaxioCreateSubscription
            {
                ProductHandle = planHandle,
                CustomerId = customerId,
                PaymentCollectionMethod = "remittance"
            }, cancellationToken);
        }
    }

    private static bool IsMissingPaymentMethod(MaxioApiException exception) =>
        (int)exception.StatusCode == 422 &&
        exception.Errors.Any(error => error.Contains("No payment method", StringComparison.OrdinalIgnoreCase));

    private async Task<Dto.MaxioCustomer> EnsureCustomerAsync(SubscriptionEnrollmentRequest request, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerOrNullAsync(request.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _apiClient.CreateCustomerAsync(new Dto.MaxioCreateCustomer
            {
                Reference = request.CustomerReference,
                FirstName = request.CustomerFirstName,
                LastName = request.CustomerLastName,
                Email = request.CustomerEmail
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict ||
                                           (int)ex.StatusCode == 422)
        {
            // The customer reference is unique in Maxio; a 422/409 here means a concurrent
            // request already created it. Re-fetch instead of failing the caller.
            _logger.LogInformation(
                "Customer reference '{Reference}' was already taken at Maxio ({StatusCode}); re-using the existing customer.",
                request.CustomerReference, (int)ex.StatusCode);

            var refetched = await FindCustomerOrNullAsync(request.CustomerReference, cancellationToken);
            if (refetched is not null)
            {
                return refetched;
            }

            throw;
        }
    }

    private async Task<Dto.MaxioCustomer?> FindCustomerOrNullAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _apiClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static bool IsLiveState(string? state) => state is not null && LiveStates.Contains(state);

    private static SubscriptionPlan MapPlan(Dto.MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable,
        ProductFamilyHandle = product.ProductFamily?.Handle
    };

    private static BillingCustomer MapCustomer(Dto.MaxioCustomer customer) => new()
    {
        Id = customer.Id,
        Reference = customer.Reference ?? string.Empty,
        Email = customer.Email,
        FirstName = customer.FirstName,
        LastName = customer.LastName
    };

    private static BillingSubscription MapSubscription(Dto.MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        Interval = subscription.Product?.Interval ?? 0,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        CustomerId = subscription.Customer?.Id
    };

    private static class Guard
    {
        public static void NotBlank(string? value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"'{paramName}' is required.", paramName);
            }
        }
    }
}