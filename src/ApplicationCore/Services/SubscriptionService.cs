using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly IMaxioBillingClient _maxioClient;
    private readonly ISubscriptionRepository _subscriptionRepository;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient maxioClient,
        ISubscriptionRepository subscriptionRepository,
        MaxioOptions options,
        IAppLogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _subscriptionRepository = subscriptionRepository;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyHandle = _options.RequireProductFamilyHandle();
        return await _maxioClient.GetPlansAsync(productFamilyHandle, cancellationToken);
    }

    public async Task<SubscriptionCreationResult> SubscribeAsync(
        string userIdentity,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        var normalizedIdentity = NormalizeIdentity(userIdentity);
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionValidationException("A subscription plan handle is required.");
        }

        var productFamilyHandle = _options.RequireProductFamilyHandle();
        var plans = await _maxioClient.GetPlansAsync(productFamilyHandle, cancellationToken);
        var selectedPlan = plans.FirstOrDefault(plan =>
            string.Equals(plan.Handle, productHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (selectedPlan is null)
        {
            throw new SubscriptionPlanNotFoundException(productHandle.Trim());
        }

        var userLock = UserLocks.GetOrAdd(normalizedIdentity, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(normalizedIdentity, cancellationToken);
            var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = FindMatchingSubscription(existingSubscriptions, selectedPlan.Handle);
            if (existing is not null)
            {
                await UpsertMappingAsync(normalizedIdentity, existing);
                return new SubscriptionCreationResult(existing, created: false);
            }

            var subscriptionReference = BuildSubscriptionReference(normalizedIdentity, selectedPlan.Handle);
            SubscriptionDetails created;
            try
            {
                created = await _maxioClient.CreateSubscriptionAsync(new MaxioSubscriptionRequest
                {
                    ProductHandle = selectedPlan.Handle,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference
                }, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 422)
            {
                var refreshed = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var racedSubscription = FindMatchingSubscription(refreshed, selectedPlan.Handle);
                if (racedSubscription is not null)
                {
                    await UpsertMappingAsync(normalizedIdentity, racedSubscription);
                    return new SubscriptionCreationResult(racedSubscription, created: false);
                }

                if (!IsReferenceConflict(ex))
                {
                    throw;
                }

                var uniqueReference = subscriptionReference + ":" + Guid.NewGuid().ToString("N");
                created = await _maxioClient.CreateSubscriptionAsync(new MaxioSubscriptionRequest
                {
                    ProductHandle = selectedPlan.Handle,
                    CustomerId = customer.Id,
                    Reference = uniqueReference
                }, cancellationToken);
            }

            await UpsertMappingAsync(normalizedIdentity, created);
            return new SubscriptionCreationResult(created, created: true);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetUserSubscriptionsAsync(
        string userIdentity,
        CancellationToken cancellationToken = default)
    {
        var normalizedIdentity = NormalizeIdentity(userIdentity);
        var customerReference = BuildCustomerReference(normalizedIdentity);
        var customer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        foreach (var subscription in subscriptions)
        {
            await UpsertMappingAsync(normalizedIdentity, subscription);
        }

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string normalizedIdentity, CancellationToken cancellationToken)
    {
        var customerReference = BuildCustomerReference(normalizedIdentity);
        var customer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = normalizedIdentity.Contains('@', StringComparison.Ordinal)
            ? normalizedIdentity
            : $"{normalizedIdentity}@eshop.local";
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        var lastName = "Customer";

        try
        {
            return await _maxioClient.CreateCustomerAsync(new MaxioCustomerRequest
            {
                Reference = customerReference,
                Email = email,
                FirstName = firstName,
                LastName = lastName,
                Organization = "eShopOnWeb"
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            customer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task UpsertMappingAsync(string userIdentity, SubscriptionDetails details)
    {
        try
        {
            var record = new SubscriptionRecord(userIdentity, details);
            await _subscriptionRepository.UpsertAsync(record);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Unable to persist local subscription mapping for Maxio subscription {SubscriptionId}: {Message}",
                details.Id,
                ex.Message);
        }
    }

    private static SubscriptionDetails? FindMatchingSubscription(
        IEnumerable<SubscriptionDetails> subscriptions,
        string productHandle)
    {
        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase) &&
            !IsInactiveState(subscription.State));
    }

    private static bool IsInactiveState(string? state)
    {
        return string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "ended", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReferenceConflict(MaxioApiException exception)
    {
        return exception.Errors.Any(error =>
            error.Contains("unique", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("taken", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("reference", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeIdentity(string? userIdentity)
    {
        if (string.IsNullOrWhiteSpace(userIdentity))
        {
            throw new SubscriptionValidationException("An authenticated user identity is required.");
        }

        return userIdentity.Trim().ToLowerInvariant();
    }

    private static string BuildCustomerReference(string normalizedIdentity)
    {
        var candidate = "eshop:" + normalizedIdentity;
        if (candidate.Length <= 200)
        {
            return candidate;
        }

        return "eshop:user:" + ComputeSha256(normalizedIdentity);
    }

    private static string BuildSubscriptionReference(string normalizedIdentity, string productHandle)
    {
        var candidate = BuildCustomerReference(normalizedIdentity) + ":" + productHandle.Trim().ToLowerInvariant();
        if (candidate.Length <= 200)
        {
            return candidate;
        }

        return "eshop:sub:" + ComputeSha256(normalizedIdentity + ":" + productHandle.Trim().ToLowerInvariant());
    }

    private static string ComputeSha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
