using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Coordinates Maxio writes so that a double-click (or a retry after a lost
/// response) converges on a single customer and a single subscription per
/// user + plan. Maxio itself is the system of record: the mapping from
/// eShopOnWeb user to Maxio customer is stored in the customer's
/// <c>reference</c> field, so it survives restarts of this app.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const string SubscriptionReferencePrefix = "eshop-sub:";
    private const string DefaultCollectionMethod = "remittance";
    private const string LegacyCollectionMethod = "invoice";

    private readonly IMaxioBillingClient _maxio;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioBillingClient maxio, IAppLogger<SubscriptionService> logger)
    {
        _maxio = Guard.Against.Null(maxio, nameof(maxio));
        _logger = Guard.Against.Null(logger, nameof(logger));
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _maxio.GetPlansAsync(cancellationToken);
        return plans.Where(p => !string.IsNullOrWhiteSpace(p.Handle)).ToList().AsReadOnly();
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        string userId,
        string userEmail,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userId, nameof(userId));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException($"The plan handle '{planHandle}' is not available in the configured product family.", nameof(planHandle));

        var customer = await EnsureCustomerAsync(userId, userEmail, cancellationToken);
        var subscriptionReference = SubscriptionReference(userId, plan.Handle);

        // Fast path: an earlier attempt (possibly from another request) already
        // created this exact subscription.
        var existing = await FindSubscriptionByReferenceAsync(customer.Id, subscriptionReference, cancellationToken);
        if (existing != null)
        {
            return new SubscriptionResult { Subscription = existing, CreatedNow = false };
        }

        return await CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userId, nameof(userId));

        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userId, string userEmail, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var proposed = new MaxioCustomer
        {
            Id = 0,
            Reference = reference,
            Email = string.IsNullOrWhiteSpace(userEmail) ? null : userEmail.Trim(),
        };

        try
        {
            customer = await _maxio.CreateCustomerAsync(proposed, cancellationToken);
            _logger.LogInformation("Created Maxio customer for eShopOnWeb user reference {Reference}.", reference);
            return customer;
        }
        catch (MaxioApiException ex) when (IsConflictOrValidation(ex))
        {
            // Two concurrent first-time clicks can both miss the lookup. Maxio
            // enforces reference uniqueness, so re-read instead of retrying the
            // create. A lost response is recovered the same way.
            customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer != null)
            {
                _logger.LogInformation("Reused Maxio customer after a concurrent create for {Reference}.", reference);
                return customer;
            }

            throw;
        }
    }

    private async Task<SubscriptionResult> CreateSubscriptionAsync(
        long customerId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        try
        {
            var created = await PostSubscriptionAsync(customerId, planHandle, subscriptionReference, DefaultCollectionMethod, cancellationToken);
            return new SubscriptionResult { Subscription = created, CreatedNow = true };
        }
        catch (MaxioApiException ex) when (IsUnsupportedCollectionMethod(ex))
        {
            // Relationship Invoicing sites use "remittance"; legacy Statement
            // sites use "invoice". Both are documented Maxio values.
            _logger.LogInformation("Maxio site rejected the default collection method; trying the legacy value.");
            try
            {
                var created = await PostSubscriptionAsync(customerId, planHandle, subscriptionReference, LegacyCollectionMethod, cancellationToken);
                return new SubscriptionResult { Subscription = created, CreatedNow = true };
            }
            catch (MaxioApiException retryException) when (IsConflictOrValidation(retryException))
            {
                var existingAfterRetry = await FindSubscriptionByReferenceAsync(customerId, subscriptionReference, cancellationToken);
                if (existingAfterRetry != null)
                {
                    return new SubscriptionResult { Subscription = existingAfterRetry, CreatedNow = false };
                }

                throw;
            }
        }
        catch (MaxioApiException ex) when (IsConflictOrValidation(ex))
        {
            var existing = await FindSubscriptionByReferenceAsync(customerId, subscriptionReference, cancellationToken);
            if (existing != null)
            {
                _logger.LogInformation("Reused Maxio subscription {SubscriptionId} after a duplicate create.", existing.Id);
                return new SubscriptionResult { Subscription = existing, CreatedNow = false };
            }

            throw;
        }
    }

    private Task<MaxioSubscription> PostSubscriptionAsync(
        long customerId,
        string planHandle,
        string subscriptionReference,
        string collectionMethod,
        CancellationToken cancellationToken)
    {
        var command = new MaxioCreateSubscriptionCommand
        {
            CustomerId = customerId,
            ProductHandle = planHandle,
            SubscriptionReference = subscriptionReference,
            PaymentCollectionMethod = collectionMethod,
            // Maxio records the token for at least 60 minutes and answers a
            // retry with 409 rather than creating a second subscription.
            UniquenessToken = Guid.NewGuid().ToString("D"),
        };

        return _maxio.CreateSubscriptionAsync(command, cancellationToken);
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        long customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => string.Equals(s.Reference, reference, StringComparison.Ordinal));
    }

    private static bool IsConflictOrValidation(MaxioApiException ex) =>
        ex.StatusCode == 409 || ex.StatusCode == 422;

    private static bool IsUnsupportedCollectionMethod(MaxioApiException ex) =>
        ex.StatusCode == 422 && ex.Errors.Any(e =>
            e.Contains("collection method", StringComparison.OrdinalIgnoreCase) &&
            (e.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
             e.Contains("not valid", StringComparison.OrdinalIgnoreCase) ||
             e.Contains("not permitted", StringComparison.OrdinalIgnoreCase)));

    private static string CustomerReference(string userId) => CustomerReferencePrefix + userId;

    private static string SubscriptionReference(string userId, string planHandle) =>
        SubscriptionReferencePrefix + userId + ":" + planHandle;
}
