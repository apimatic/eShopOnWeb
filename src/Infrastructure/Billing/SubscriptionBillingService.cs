using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class SubscriptionBillingService : ISubscriptionBillingService
{
    private readonly IMaxioBillingClient _maxioClient;
    private readonly CatalogContext _dbContext;
    private readonly UserSubscriptionLockProvider _lockProvider;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient maxioClient,
        CatalogContext dbContext,
        UserSubscriptionLockProvider lockProvider,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _dbContext = dbContext;
        _lockProvider = lockProvider;
        _options = options;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        var productFamilyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete: Maxio:ProductFamilyHandle is not set.");
        }

        return _maxioClient.GetPlansAsync(productFamilyHandle.Trim(), cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userId,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identifier is required.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle.Trim());
        }

        using var _ = await _lockProvider.AcquireAsync(
            $"subscription:{userId}",
            cancellationToken);

        var customerReference = BuildCustomerReference(userId);
        var customer = await _maxioClient.GetCustomerByReferenceAsync(
            customerReference,
            cancellationToken);

        if (customer is null)
        {
            var normalizedEmail = NormalizeEmail(userId, email);
            var (firstName, lastName) = BuildCustomerName(userId, normalizedEmail);

            try
            {
                customer = await _maxioClient.CreateCustomerAsync(
                    customerReference,
                    firstName,
                    lastName,
                    normalizedEmail,
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 422)
            {
                customer = await _maxioClient.GetCustomerByReferenceAsync(
                    customerReference,
                    cancellationToken);

                if (customer is null)
                {
                    throw;
                }
            }
        }

        var subscriptionReference = BuildSubscriptionReference(userId, plan.Handle);
        var subscription = await _maxioClient.GetSubscriptionByReferenceAsync(
            subscriptionReference,
            cancellationToken);

        if (subscription is null)
        {
            var customerSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(
                customer.Id,
                cancellationToken);

            subscription = customerSubscriptions.FirstOrDefault(s =>
                string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                && IsReusableState(s.State));
        }

        var created = false;
        if (subscription is null)
        {
            try
            {
                subscription = await _maxioClient.CreateSubscriptionAsync(
                    customer.Id,
                    plan.Handle,
                    subscriptionReference,
                    cancellationToken);
                created = true;
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 422)
            {
                subscription = await _maxioClient.GetSubscriptionByReferenceAsync(
                    subscriptionReference,
                    cancellationToken);

                if (subscription is null)
                {
                    throw;
                }
            }
        }

        await UpsertMappingAsync(
            userId,
            customer.Id,
            plan,
            subscription,
            subscriptionReference,
            cancellationToken);

        _logger.LogInformation(
            "Subscription {SubscriptionId} for user {UserId} on plan {PlanHandle} was {Outcome}.",
            subscription.SubscriptionId,
            userId,
            plan.Handle,
            created ? "created" : "reused");

        return new SubscribeResult(subscription, created);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identifier is required.", nameof(userId));
        }

        var customer = await _maxioClient.GetCustomerByReferenceAsync(
            BuildCustomerReference(userId),
            cancellationToken);

        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(
            customer.Id,
            cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task UpsertMappingAsync(
        string userId,
        int customerId,
        SubscriptionPlan plan,
        CustomerSubscription subscription,
        string fallbackReference,
        CancellationToken cancellationToken)
    {
        var reference = string.IsNullOrWhiteSpace(subscription.Reference)
            ? fallbackReference
            : subscription.Reference!;

        var mapping = await _dbContext.UserSubscriptions
            .FirstOrDefaultAsync(
                x => x.UserId == userId && x.PlanHandle == plan.Handle,
                cancellationToken);

        if (mapping is null)
        {
            mapping = await _dbContext.UserSubscriptions
                .FirstOrDefaultAsync(
                    x => x.SubscriptionReference == reference,
                    cancellationToken);
        }

        if (mapping is null)
        {
            mapping = new UserSubscription(
                userId,
                customerId,
                subscription.SubscriptionId,
                plan.Handle,
                plan.Name,
                reference);
            _dbContext.UserSubscriptions.Add(mapping);
        }
        else
        {
            mapping.Update(customerId, subscription.SubscriptionId, plan.Name);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static string BuildCustomerReference(string userId)
    {
        return $"eshop:{userId}";
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        return $"eshop:{userId}:{planHandle}";
    }

    private static bool IsReusableState(string? state)
    {
        return state is not null
            && (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "trialing", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "past_due", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeEmail(string userId, string email)
    {
        if (!string.IsNullOrWhiteSpace(email) && email.Contains('@'))
        {
            return email.Trim();
        }

        if (!string.IsNullOrWhiteSpace(userId) && userId.Contains('@'))
        {
            return userId.Trim();
        }

        return $"{userId}@example.com";
    }

    private static (string FirstName, string LastName) BuildCustomerName(string userId, string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();

        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[^1] : "Shopper";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        if (string.IsNullOrWhiteSpace(lastName))
        {
            lastName = "Shopper";
        }

        return (Truncate(firstName, 50), Truncate(lastName, 50));
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
