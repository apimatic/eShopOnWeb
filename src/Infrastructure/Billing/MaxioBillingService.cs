using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioBillingService : IMaxioBillingService
{
    private const string PaymentCollectionMethod = "remittance";
    private const string CustomerReferencePrefix = "eshop-user-";
    private const string SubscriptionReferencePrefix = "eshop-sub-";

    private readonly IMaxioBillingClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IKeyedLockProvider _lockProvider;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        IKeyedLockProvider lockProvider,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _options = options;
        _lockProvider = lockProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var families = await _client.GetProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(item =>
            string.Equals(item.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new MaxioConfigurationException(
                $"Maxio product family '{familyHandle}' was not found on the configured site.");
        }

        var products = await _client.GetProductsForFamilyAsync(family.Id, cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userName,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user identity is required.", nameof(userName));
        }

        var requestedHandle = planHandle?.Trim() ?? string.Empty;
        if (requestedHandle.Length == 0)
        {
            throw new ArgumentException("A subscription plan handle is required.", nameof(planHandle));
        }

        var familyHandle = RequireProductFamilyHandle();
        var customerReference = BuildCustomerReference(userName);

        using var lease = await _lockProvider.AcquireAsync(
            $"maxio-customer:{customerReference}", cancellationToken);

        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken)
            ?? await CreateOrResolveCustomerAsync(userName, customerReference, cancellationToken);

        var product = await _client.GetProductByHandleAsync(requestedHandle, cancellationToken);
        if (product is null)
        {
            throw new MaxioPlanNotFoundException($"Subscription plan '{requestedHandle}' was not found.");
        }

        if (!string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioPlanNotFoundException(
                $"Subscription plan '{requestedHandle}' is not available in product family '{familyHandle}'.");
        }

        if (product.ArchivedAt is not null)
        {
            throw new MaxioPlanNotFoundException($"Subscription plan '{requestedHandle}' is archived.");
        }

        var canonicalHandle = product.Handle ?? requestedHandle;
        var subscriptionReference = BuildSubscriptionReference(customerReference, canonicalHandle);

        var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return new SubscribeResult(MapSubscription(existing, customerReference), false);
        }

        try
        {
            var created = await _client.CreateSubscriptionAsync(new CreateSubscriptionBody
            {
                ProductHandle = canonicalHandle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = PaymentCollectionMethod
            }, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, customer.Id, canonicalHandle);

            return new SubscribeResult(MapSubscription(created, customerReference), true);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var raced = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (raced is not null)
            {
                return new SubscribeResult(MapSubscription(raced, customerReference), false);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user identity is required.", nameof(userName));
        }

        var customerReference = BuildCustomerReference(userName);
        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(subscription => MapSubscription(subscription, customerReference))
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<CustomerDto> CreateOrResolveCustomerAsync(
        string userName,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var email = userName.Trim();
        var localPart = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(localPart))
        {
            localPart = "user";
        }
        if (localPart.Length > 50)
        {
            localPart = localPart[..50];
        }

        try
        {
            return await _client.CreateCustomerAsync(new CreateCustomerBody
            {
                FirstName = localPart,
                LastName = "Customer",
                Email = email,
                Organization = "eShopOnWeb",
                Reference = customerReference
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var existing = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }
            throw;
        }
    }

    private string RequireProductFamilyHandle()
    {
        var handle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }
        return handle.Trim();
    }

    private static string BuildCustomerReference(string userName)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        return CustomerReferencePrefix + ComputeSha256Hex(normalized);
    }

    private static string BuildSubscriptionReference(string customerReference, string planHandle)
    {
        return SubscriptionReferencePrefix + ComputeSha256Hex($"{customerReference}:{planHandle}");
    }

    private static string ComputeSha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static SubscriptionPlan MapPlan(ProductDto product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            RequireCreditCard = product.RequireCreditCard,
            ProductFamilyHandle = product.ProductFamily?.Handle ?? string.Empty
        };
    }

    private static BillingSubscription MapSubscription(SubscriptionDto subscription, string fallbackCustomerReference)
    {
        return new BillingSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference ?? fallbackCustomerReference,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Currency = subscription.Currency ?? string.Empty,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            State = subscription.State ?? string.Empty,
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
