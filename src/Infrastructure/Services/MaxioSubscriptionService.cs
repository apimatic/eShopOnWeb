using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class MaxioSubscriptionService : ISubscriptionService
{
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _client;
    private readonly CatalogContext _dbContext;
    private readonly KeyedAsyncLock _locks;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingClient client,
        CatalogContext dbContext,
        KeyedAsyncLock locks,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _client.GetPlansAsync(cancellationToken).ConfigureAwait(false);
        return plans
            .Where(plan => !plan.Archived && !plan.RequiresPaymentMethod)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriberProfile profile, string productHandle, CancellationToken cancellationToken = default)
    {
        var handle = productHandle?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingRequestException(400, "A subscription plan handle is required.");
        }

        var plan = await _client.GetPlanByHandleAsync(handle, cancellationToken).ConfigureAwait(false);
        if (plan is null)
        {
            throw new BillingRequestException(404, $"Subscription plan '{handle}' was not found.");
        }

        if (plan.Archived)
        {
            throw new BillingRequestException(422, $"Subscription plan '{handle}' is archived and cannot be subscribed to.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRequestException(422, $"Subscription plan '{handle}' requires a payment method and cannot be enrolled without card capture.");
        }

        using var _ = await _locks.AcquireAsync(profile.UserId, cancellationToken).ConfigureAwait(false);

        var customer = await EnsureCustomerAsync(profile, cancellationToken).ConfigureAwait(false);
        var existing = await FindExistingSubscriptionAsync(customer.Id, plan.Handle, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            await UpsertEnrollmentAsync(profile.UserId, customer.Id, existing, cancellationToken).ConfigureAwait(false);
            return new SubscribeResult(existing, created: false);
        }

        var bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300;
        var uniquenessToken = CreateDeterministicToken($"eshop-subscription:{profile.UserId}:{plan.Handle}:{bucket}");

        BillingSubscription subscription;
        try
        {
            subscription = await _client.CreateSubscriptionAsync(customer.Id, plan.Handle, uniquenessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateConflict)
        {
            var reconciled = await FindExistingSubscriptionAsync(customer.Id, plan.Handle, cancellationToken).ConfigureAwait(false);
            if (reconciled is not null)
            {
                await UpsertEnrollmentAsync(profile.UserId, customer.Id, reconciled, cancellationToken).ConfigureAwait(false);
                return new SubscribeResult(reconciled, created: false);
            }

            subscription = await _client.CreateSubscriptionAsync(
                customer.Id,
                plan.Handle,
                Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(false);
        }

        await UpsertEnrollmentAsync(profile.UserId, customer.Id, subscription, cancellationToken).ConfigureAwait(false);
        return new SubscribeResult(subscription, created: true);
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetMySubscriptionsAsync(SubscriberProfile profile, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(profile.UserId, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        foreach (var subscription in subscriptions)
        {
            await UpsertEnrollmentAsync(profile.UserId, customer.Id, subscription, cancellationToken).ConfigureAwait(false);
        }

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriberProfile profile, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(profile.UserId, cancellationToken).ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        var uniquenessToken = CreateDeterministicToken($"eshop-customer:{profile.UserId}");
        try
        {
            return await _client.CreateCustomerAsync(profile, uniquenessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateConflict || LooksLikeDuplicateReference(ex))
        {
            customer = await _client.FindCustomerByReferenceAsync(profile.UserId, cancellationToken).ConfigureAwait(false);
            if (customer is not null)
            {
                return customer;
            }

            return await _client.CreateCustomerAsync(profile, Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<BillingSubscription?> FindExistingSubscriptionAsync(int customerId, string productHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customerId, cancellationToken).ConfigureAwait(false);
        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase) &&
            !EndedStates.Contains(subscription.State));
    }

    private async Task UpsertEnrollmentAsync(string userId, int customerId, BillingSubscription subscription, CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _dbContext.SubscriptionEnrollments
                .FirstOrDefaultAsync(enrollment => enrollment.MaxioSubscriptionId == subscription.Id, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                _dbContext.SubscriptionEnrollments.Add(new SubscriptionEnrollment(userId, customerId, subscription));
            }
            else
            {
                existing.UpdateFrom(subscription);
            }

            await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Unable to persist subscription enrollment for Maxio subscription {SubscriptionId}.", subscription.Id);
            _dbContext.ChangeTracker.Clear();
        }
    }

    private static bool LooksLikeDuplicateReference(MaxioApiException exception)
    {
        if ((int)exception.StatusCode != 422)
        {
            return false;
        }

        return exception.Errors.Any(error =>
            error.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
            (error.Contains("taken", StringComparison.OrdinalIgnoreCase) || error.Contains("unique", StringComparison.OrdinalIgnoreCase)));
    }

    private static string CreateDeterministicToken(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
