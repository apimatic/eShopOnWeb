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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string DefaultPlanHandle = "eshop-pro";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly MaxioApiClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioApiClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var products = await _client.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);
        var active = products.Where(p => p.ArchivedAt is null).ToList();
        var defaultPlan = SelectDefaultPlan(active);
        return active
            .Select(p => MapPlan(p, IsDefaultPlan(p, defaultPlan)))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id)
            .ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        BillingCustomerProfile customer,
        string? planHandle,
        long? planId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (customer is null)
        {
            throw new ArgumentNullException(nameof(customer));
        }
        if (string.IsNullOrWhiteSpace(customer.Reference))
        {
            throw new BillingException(BillingErrorType.InvalidRequest, "Customer reference is required.");
        }
        if (string.IsNullOrWhiteSpace(customer.Email))
        {
            throw new BillingException(BillingErrorType.InvalidRequest, "Customer email is required.");
        }

        var products = await _client.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);
        var active = products.Where(p => p.ArchivedAt is null).ToList();
        var plan = ResolvePlan(products, active, planHandle, planId);

        var customerReference = BuildCustomerReference(customer.Reference);
        var gate = CustomerGates.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var maxioCustomer = await EnsureCustomerAsync(customer, customerReference, cancellationToken);
            var existingSubscriptions = await _client.ListCustomerSubscriptionsAsync(maxioCustomer.Id!.Value, cancellationToken);
            var existing = existingSubscriptions.FirstOrDefault(s => !IsTerminalState(s.State) && MatchesPlan(s, plan));
            if (existing is not null)
            {
                _logger.LogInformation(
                    "Customer {CustomerReference} already has live Maxio subscription {SubscriptionId} for plan {PlanHandle}; returning existing.",
                    customerReference, existing.Id, plan.Handle);
                return new SubscribeOutcome(MapSubscription(existing, plan), alreadyExisted: true);
            }

            var baseReference = $"eshop-sub:{customer.Reference}:{plan.Handle}";
            var reference = existingSubscriptions.Any(s => string.Equals(s.Reference, baseReference, StringComparison.Ordinal))
                ? $"{baseReference}:{Guid.NewGuid():N}"
                : baseReference;

            var created = await _client.CreateSubscriptionAsync(new MaxioSubscriptionInput
            {
                ProductHandle = plan.Handle,
                CustomerId = maxioCustomer.Id!.Value,
                PaymentCollectionMethod = "remittance",
                Reference = reference
            }, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, maxioCustomer.Id, plan.Handle);

            return new SubscribeOutcome(MapSubscription(created, plan), alreadyExisted: false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            throw new BillingException(BillingErrorType.InvalidRequest, "Customer reference is required.");
        }

        var reference = BuildCustomerReference(customerReference);
        var customer = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (customer?.Id is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id.Value, cancellationToken);
        return subscriptions
            .Select(s => MapSubscription(s, null))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new BillingException(BillingErrorType.Configuration, "Maxio:ApiKey is not configured.");
        }
        if (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new BillingException(BillingErrorType.Configuration, "Maxio:Subdomain (or Maxio:BaseUrl) is not configured.");
        }
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingException(BillingErrorType.Configuration, "Maxio:ProductFamilyHandle is not configured.");
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        BillingCustomerProfile customer,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var existing = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            if (existing.Id is null)
            {
                throw new BillingException(BillingErrorType.Upstream, "Maxio returned a customer without an id.");
            }
            return existing;
        }

        try
        {
            var created = await _client.CreateCustomerAsync(new MaxioCustomerInput
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customerReference
            }, cancellationToken);

            if (created.Id is null)
            {
                throw new BillingException(BillingErrorType.Upstream, "Maxio returned a customer without an id.");
            }

            return created;
        }
        catch (BillingException ex) when (ex.ErrorType == BillingErrorType.Unprocessable)
        {
            // Maxio enforces uniqueness on customer reference. A concurrent request may have won the race.
            var raced = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
            if (raced?.Id is not null)
            {
                return raced;
            }
            throw;
        }
    }

    private static MaxioProduct ResolvePlan(
        IReadOnlyList<MaxioProduct> allProducts,
        IReadOnlyList<MaxioProduct> activeProducts,
        string? planHandle,
        long? planId)
    {
        MaxioProduct? match;
        var handle = planHandle?.Trim();

        if (!string.IsNullOrWhiteSpace(handle))
        {
            match = allProducts.FirstOrDefault(p =>
                string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new BillingException(
                    BillingErrorType.NotFound,
                    $"Subscription plan '{handle}' was not found in the configured product family.");
            }
            if (planId.HasValue && match.Id.HasValue && match.Id.Value != planId.Value)
            {
                throw new BillingException(
                    BillingErrorType.InvalidRequest,
                    $"Plan handle '{handle}' does not match plan id {planId.Value}.");
            }
        }
        else if (planId.HasValue)
        {
            match = allProducts.FirstOrDefault(p => p.Id == planId.Value);
            if (match is null)
            {
                throw new BillingException(
                    BillingErrorType.NotFound,
                    $"Subscription plan with id {planId.Value} was not found in the configured product family.");
            }
        }
        else
        {
            match = SelectDefaultPlan(activeProducts);
            if (match is null)
            {
                throw new BillingException(
                    BillingErrorType.NotFound,
                    "No subscription plans are available in the configured product family.");
            }
        }

        if (match.ArchivedAt is not null || string.IsNullOrWhiteSpace(match.Handle))
        {
            throw new BillingException(
                BillingErrorType.InvalidRequest,
                $"Subscription plan '{match.Handle ?? match.Name}' is not available.");
        }

        return match;
    }

    private static MaxioProduct? SelectDefaultPlan(IReadOnlyList<MaxioProduct> activeProducts)
    {
        var preferred = activeProducts.FirstOrDefault(p =>
            string.Equals(p.Handle, DefaultPlanHandle, StringComparison.OrdinalIgnoreCase));
        if (preferred is not null)
        {
            return preferred;
        }

        return activeProducts
            .OrderByDescending(p => p.PriceInCents ?? 0)
            .ThenBy(p => p.Id ?? long.MaxValue)
            .FirstOrDefault();
    }

    private static bool IsDefaultPlan(MaxioProduct product, MaxioProduct? defaultPlan)
    {
        if (defaultPlan is null)
        {
            return false;
        }
        if (product.Id.HasValue && defaultPlan.Id.HasValue)
        {
            return product.Id == defaultPlan.Id;
        }
        return string.Equals(product.Handle, defaultPlan.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesPlan(MaxioSubscription subscription, MaxioProduct plan)
    {
        if (subscription.Product?.Id.HasValue == true && plan.Id.HasValue &&
            subscription.Product.Id == plan.Id)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(subscription.Product?.Handle)
            && !string.IsNullOrWhiteSpace(plan.Handle)
            && string.Equals(subscription.Product!.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminalState(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && TerminalStates.Contains(state);
    }

    private static string BuildCustomerReference(string userReference)
    {
        return $"eshop-user:{userReference.Trim()}";
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, bool isDefault)
    {
        return new SubscriptionPlan
        {
            Id = product.Id ?? 0,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents ?? 0,
            Interval = product.Interval ?? 0,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            IsDefault = isDefault
        };
    }

    private static BillingSubscription MapSubscription(MaxioSubscription subscription, MaxioProduct? fallbackPlan)
    {
        var product = subscription.Product ?? fallbackPlan;
        return new BillingSubscription
        {
            Id = subscription.Id ?? 0,
            Reference = subscription.Reference,
            State = subscription.State ?? string.Empty,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanId = product?.Id ?? fallbackPlan?.Id,
            PlanHandle = product?.Handle ?? fallbackPlan?.Handle,
            PlanName = product?.Name ?? fallbackPlan?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Interval = product?.Interval ?? fallbackPlan?.Interval,
            IntervalUnit = product?.IntervalUnit ?? fallbackPlan?.IntervalUnit,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt
        };
    }
}
