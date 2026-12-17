using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed class MaxioSubscriptionService : ISubscriptionBillingService
{
    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create"
    };

    private readonly IMaxioBillingClient _client;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _customerLocks = new(StringComparer.OrdinalIgnoreCase);

    public MaxioSubscriptionService(IMaxioBillingClient client, IOptionsMonitor<MaxioOptions> options)
    {
        _client = client;
        _options = options;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = _options.CurrentValue;
        options.Validate();
        var products = await _client.GetProductsForFamilyAsync(options.ProductFamilyHandle!, cancellationToken);

        return products
            .Where(product => product.ArchivedAt == null)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        BillingUser user,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(
                "A plan handle is required.",
                SubscriptionBillingFailure.Validation);
        }

        var options = _options.CurrentValue;
        options.Validate();
        var normalizedHandle = planHandle.Trim();
        var products = await _client.GetProductsForFamilyAsync(options.ProductFamilyHandle!, cancellationToken);
        var plan = products.FirstOrDefault(product =>
            product.ArchivedAt == null &&
            string.Equals(product.Handle, normalizedHandle, StringComparison.OrdinalIgnoreCase));

        if (plan == null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedHandle);
        }

        var customerReference = BuildCustomerReference(user);
        var customerLock = _customerLocks.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));
        await customerLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken)
                ?? await CreateCustomerAsync(user, customerReference, cancellationToken);

            var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = subscriptions.FirstOrDefault(subscription =>
                subscription.Product != null &&
                string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                !EndOfLifeStates.Contains(subscription.State ?? string.Empty));

            if (existing != null)
            {
                return new SubscribeResult(MapSubscription(existing, plan, customer), false);
            }

            var created = await CreateSubscriptionAsync(customer.Id, plan.Handle, customerReference, cancellationToken);
            return new SubscribeResult(MapSubscription(created, plan, customer), true);
        }
        finally
        {
            customerLock.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        BillingUser user,
        CancellationToken cancellationToken = default)
    {
        var customerReference = BuildCustomerReference(user);
        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(subscription => MapSubscription(subscription, null, customer))
            .ToList();
    }

    private async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string planHandle,
        string customerReference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CreateSubscriptionAsync(BuildSubscriptionRequest(customerId, planHandle, customerReference, "remittance"), cancellationToken);
        }
        catch (SubscriptionBillingException ex) when (ex.Failure == SubscriptionBillingFailure.Validation &&
            ex.Errors.Any(error => error.Contains("collection method", StringComparison.OrdinalIgnoreCase) ||
                                   error.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase)))
        {
            return await _client.CreateSubscriptionAsync(BuildSubscriptionRequest(customerId, planHandle, customerReference, "invoice"), cancellationToken);
        }
    }

    private static MaxioCreateSubscription BuildSubscriptionRequest(
        int customerId,
        string planHandle,
        string customerReference,
        string paymentCollectionMethod)
    {
        return new MaxioCreateSubscription
        {
            ProductHandle = planHandle,
            CustomerId = customerId,
            Reference = $"{customerReference}:{planHandle}",
            PaymentCollectionMethod = paymentCollectionMethod
        };
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(
        BillingUser user,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var (firstName, lastName) = BuildCustomerName(user);
        try
        {
            return await _client.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email,
                Reference = customerReference
            }, cancellationToken);
        }
        catch (SubscriptionBillingException ex) when (ex.Failure == SubscriptionBillingFailure.Validation)
        {
            var existing = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw;
        }
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle,
            ProductPricePointName = product.ProductPricePointName,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit
        };
    }

    private static BillingSubscription MapSubscription(
        MaxioSubscription subscription,
        MaxioProduct? plan,
        MaxioCustomer customer)
    {
        var product = subscription.Product ?? plan;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new BillingSubscription
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customer.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Currency = subscription.Currency,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt,
            Reference = subscription.Reference
        };
    }

    private static string BuildCustomerReference(BillingUser user)
    {
        var identity = string.IsNullOrWhiteSpace(user.UserName) ? user.UserId : user.UserName;
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new SubscriptionBillingException(
                "The authenticated user does not have a usable identity.",
                SubscriptionBillingFailure.Validation);
        }

        return $"eshop:{identity.Trim().ToLowerInvariant()}";
    }

    private static (string FirstName, string LastName) BuildCustomerName(BillingUser user)
    {
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
        {
            return (parts[0], parts[1]);
        }

        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        return (firstName, "Customer");
    }
}
