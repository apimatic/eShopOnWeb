using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioBillingClient _billingClient;
    private readonly IRepository<SubscriptionRecord> _subscriptionRecords;
    private readonly MaxioOptions _options;
    private readonly SubscriptionConcurrencyGate _concurrencyGate;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient billingClient,
        IRepository<SubscriptionRecord> subscriptionRecords,
        MaxioOptions options,
        SubscriptionConcurrencyGate concurrencyGate,
        IAppLogger<SubscriptionService> logger)
    {
        _billingClient = billingClient;
        _subscriptionRecords = subscriptionRecords;
        _options = options;
        _concurrencyGate = concurrencyGate;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        _options.EnsureConfigured();
        var plans = await _billingClient.GetPlansAsync(_options.ProductFamilyHandle, cancellationToken);
        return plans
            .Where(plan => !plan.Archived)
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken = default)
    {
        _options.EnsureConfigured();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingRequestException("A plan handle is required.");
        }

        planHandle = planHandle.Trim();

        using var lease = await _concurrencyGate.AcquireAsync(user.Key, cancellationToken);

        var plans = await _billingClient.GetPlansAsync(_options.ProductFamilyHandle, cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            !candidate.Archived &&
            !string.IsNullOrWhiteSpace(candidate.Handle) &&
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new BillingRequestException($"Plan '{planHandle}' was not found in the configured Maxio product family.");
        }

        var customerReference = BuildCustomerReference(user);
        var subscriptionReference = BuildSubscriptionReference(user, plan.Handle);

        var existingSubscription = await _billingClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existingSubscription is not null)
        {
            _logger.LogInformation("Subscription {SubscriptionId} already exists for user {UserKey}; returning existing subscription.", existingSubscription.Id, user.Key);
            await UpsertRecordAsync(user, customerReference, existingSubscription, cancellationToken);
            return new SubscribeResult { Subscription = existingSubscription, AlreadySubscribed = true };
        }

        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var (subscription, alreadySubscribed) = await CreateSubscriptionIdempotentlyAsync(customer, plan, subscriptionReference, cancellationToken);

        _logger.LogInformation(
            "Maxio subscription {SubscriptionId} for user {UserKey} on plan {PlanHandle} is {State} (alreadySubscribed={AlreadySubscribed}).",
            subscription.Id,
            user.Key,
            plan.Handle,
            subscription.State,
            alreadySubscribed);

        await UpsertRecordAsync(user, customerReference, subscription, cancellationToken);
        return new SubscribeResult { Subscription = subscription, AlreadySubscribed = alreadySubscribed };
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetMySubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken = default)
    {
        _options.EnsureConfigured();

        using var lease = await _concurrencyGate.AcquireAsync(user.Key, cancellationToken);

        var customerReference = BuildCustomerReference(user);
        var customer = await _billingClient.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billingClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        foreach (var subscription in subscriptions)
        {
            await UpsertRecordAsync(user, customerReference, subscription, cancellationToken);
        }

        return subscriptions;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(SubscriptionUser user, string customerReference, CancellationToken cancellationToken)
    {
        var existingCustomer = await _billingClient.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existingCustomer is not null)
        {
            return existingCustomer;
        }

        try
        {
            return await _billingClient.CreateCustomerAsync(new CreateMaxioCustomerRequest
            {
                FirstName = user.FirstName,
                LastName = user.LastName,
                Email = user.Email,
                Reference = customerReference
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422 || exception.StatusCode == 409)
        {
            var racedCustomer = await _billingClient.GetCustomerByReferenceAsync(customerReference, cancellationToken);
            if (racedCustomer is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private async Task<(BillingSubscription Subscription, bool AlreadySubscribed)> CreateSubscriptionIdempotentlyAsync(
        BillingCustomer customer,
        SubscriptionPlan plan,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var uniquenessToken = CreateDeterministicGuid(subscriptionReference).ToString();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var created = await _billingClient.CreateSubscriptionAsync(new CreateMaxioSubscriptionRequest
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference,
                    UniquenessToken = uniquenessToken
                }, cancellationToken);

                return (created, false);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == 409 || exception.StatusCode == 422)
            {
                var existing = await _billingClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existing is not null)
                {
                    return (existing, true);
                }

                if (exception.StatusCode == 409 && attempt == 0)
                {
                    uniquenessToken = Guid.NewGuid().ToString();
                    continue;
                }

                throw;
            }
        }

        throw new InvalidOperationException("Unable to create the Maxio subscription.");
    }

    private async Task UpsertRecordAsync(SubscriptionUser user, string customerReference, BillingSubscription subscription, CancellationToken cancellationToken)
    {
        var specification = new SubscriptionRecordByMaxioSubscriptionSpecification(user.Key, subscription.Id);
        var existingRecord = await _subscriptionRecords.FirstOrDefaultAsync(specification, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var subscriptionReference = subscription.Reference ?? BuildSubscriptionReference(user, subscription.ProductHandle ?? string.Empty);

        if (existingRecord is null)
        {
            var record = new SubscriptionRecord(
                user.Key,
                customerReference,
                subscription.CustomerId,
                subscription.Id,
                subscriptionReference,
                subscription.ProductHandle ?? string.Empty,
                subscription.ProductName ?? string.Empty,
                subscription.PriceInCents,
                subscription.State,
                subscription.NextBillingDate,
                now);

            await _subscriptionRecords.AddAsync(record, cancellationToken);
            return;
        }

        existingRecord.Update(
            customerReference,
            subscription.CustomerId,
            subscriptionReference,
            subscription.ProductHandle ?? existingRecord.ProductHandle,
            subscription.ProductName ?? existingRecord.ProductName,
            subscription.PriceInCents,
            subscription.State,
            subscription.NextBillingDate,
            now);

        await _subscriptionRecords.UpdateAsync(existingRecord, cancellationToken);
    }

    private static string BuildCustomerReference(SubscriptionUser user) => $"eshop-user:{user.Key}";

    private static string BuildSubscriptionReference(SubscriptionUser user, string planHandle) =>
        $"eshop-sub:{user.Key}:{planHandle.ToLowerInvariant()}";

    private static Guid CreateDeterministicGuid(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
