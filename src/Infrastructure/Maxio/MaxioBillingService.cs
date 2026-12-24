using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing orchestration. Maxio is the system of record; the
/// eShopOnWeb login name is stored as the Maxio customer reference so no
/// local persistence is required to map a user to their Maxio customer.
/// </summary>
internal sealed class MaxioBillingService : IMaxioBillingService
{
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly MaxioApiClient _apiClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IKeyedAsyncLock _locks;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioApiClient apiClient,
        IOptions<MaxioSettings> settings,
        IKeyedAsyncLock locks,
        ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _settings = settings;
        _locks = locks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var products = await _apiClient.ListProductsAsync(_settings.Value.ProductFamilyHandle!, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => product.ToPlan())
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        BillingCustomer customer,
        string? planHandle,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var plans = await ListPlansAsync(cancellationToken);
        var plan = ResolvePlan(plans, planHandle);

        // Serialise concurrent subscribes for this customer within the process.
        using var _ = await _locks.AcquireAsync(customer.Reference, cancellationToken);

        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);

        var subscriptions = await _apiClient.ListSubscriptionsAsync(maxioCustomer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !EndedStates.Contains(subscription.State ?? string.Empty));

        if (existing is not null)
        {
            _logger.LogInformation(
                "Customer {CustomerReference} is already subscribed to {PlanHandle} (subscription {SubscriptionId}).",
                customer.Reference, plan.Handle, existing.Id);

            return new SubscribeResult(existing.ToSubscription(), AlreadySubscribed: true);
        }

        var reference = $"{customer.Reference}:{plan.Handle}:{Guid.NewGuid():N}";
        var created = await _apiClient.CreateSubscriptionAsync(
            maxioCustomer.Id,
            plan.Handle,
            reference,
            cancellationToken);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} for customer {CustomerReference} on plan {PlanHandle}.",
            created.Id, customer.Reference, plan.Handle);

        return new SubscribeResult(created.ToSubscription(), AlreadySubscribed: false);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(
        BillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var maxioCustomer = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (maxioCustomer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _apiClient.ListSubscriptionsAsync(maxioCustomer.Id, cancellationToken);

        return subscriptions
            .Select(subscription => subscription.ToSubscription())
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _apiClient.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            // Maxio enforces a unique customer reference. A concurrent request
            // may have created the customer between our lookup and create, so
            // resolve the existing record instead of failing.
            var concurrent = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
            if (concurrent is not null)
            {
                return concurrent;
            }

            throw;
        }
    }

    private SubscriptionPlan ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? planHandle)
    {
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            var requested = plans.FirstOrDefault(
                plan => string.Equals(plan.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

            return requested ?? throw new MaxioPlanNotFoundException(
                planHandle, plans.Select(plan => plan.Handle).ToList());
        }

        var defaultPlan = plans.FirstOrDefault(
            plan => string.Equals(plan.Handle, MaxioSettings.DefaultPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (defaultPlan is not null)
        {
            return defaultPlan;
        }

        if (plans.Count > 0)
        {
            return plans[0];
        }

        throw new MaxioPlanNotFoundException(
            MaxioSettings.DefaultPlanHandle,
            Array.Empty<string>());
    }

    private void EnsureConfigured()
    {
        var validationError = _settings.Value.GetValidationError();
        if (validationError is not null)
        {
            throw new MaxioNotConfiguredException(validationError);
        }
    }
}