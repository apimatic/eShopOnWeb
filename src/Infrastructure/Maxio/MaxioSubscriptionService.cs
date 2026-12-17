using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new(StringComparer.Ordinal);

    private readonly IMaxioBillingClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyHandle = _options.Value.ResolveProductFamilyHandle();
        var products = await _client
            .ListProductFamilyProductsAsync(productFamilyHandle, cancellationToken)
            .ConfigureAwait(false);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan
            {
                ProductId = product.Id,
                Handle = product.Handle!.Trim(),
                Name = product.Name ?? product.Handle!.Trim(),
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit,
                PricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
                PricePointHandle = product.ProductPricePointHandle,
                PricePointName = product.ProductPricePointName
            })
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionValidationException("The authenticated user name is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionValidationException("planHandle is required.");
        }

        var normalizedUserName = userName.Trim();
        var normalizedPlanHandle = planHandle.Trim();

        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, normalizedPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedPlanHandle);
        }

        var customerReference = BuildCustomerReference(normalizedUserName);
        var subscriptionReference = BuildSubscriptionReference(normalizedUserName, plan.Handle);
        var gate = CustomerLocks.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingSubscription = await _client
                .LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                .ConfigureAwait(false);

            if (existingSubscription is not null)
            {
                return new SubscribeResult(MapSubscription(existingSubscription), created: false);
            }

            var customer = await EnsureCustomerAsync(normalizedUserName, customerReference, cancellationToken)
                .ConfigureAwait(false);

            MaxioSubscription createdSubscription;
            try
            {
                createdSubscription = await _client
                    .CreateSubscriptionAsync(new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = "remittance"
                    }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var replayedSubscription = await _client
                    .LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                    .ConfigureAwait(false);

                if (replayedSubscription is not null)
                {
                    return new SubscribeResult(MapSubscription(replayedSubscription), created: false);
                }

                throw;
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}",
                createdSubscription.Id,
                customer.Id,
                plan.Handle);

            return new SubscribeResult(MapSubscription(createdSubscription), created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionValidationException("The authenticated user name is required.");
        }

        var customerReference = BuildCustomerReference(userName.Trim());
        var customer = await _client
            .LookupCustomerByReferenceAsync(customerReference, cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await _client
            .ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userName, string customerReference, CancellationToken cancellationToken)
    {
        var existingCustomer = await _client
            .LookupCustomerByReferenceAsync(customerReference, cancellationToken)
            .ConfigureAwait(false);

        if (existingCustomer is not null)
        {
            return existingCustomer;
        }

        var (firstName, lastName, email) = DeriveCustomerIdentity(userName);

        try
        {
            return await _client
                .CreateCustomerAsync(new MaxioCreateCustomer
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = email,
                    Reference = customerReference
                }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var replayedCustomer = await _client
                .LookupCustomerByReferenceAsync(customerReference, cancellationToken)
                .ConfigureAwait(false);

            if (replayedCustomer is not null)
            {
                return replayedCustomer;
            }

            throw;
        }
    }

    private static UserSubscription MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;
        var nextAssessmentAt = subscription.NextAssessmentAt;
        var currentPeriodEndsAt = subscription.CurrentPeriodEndsAt;

        return new UserSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Currency = subscription.Currency,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            State = subscription.State ?? string.Empty,
            NextBillingDate = nextAssessmentAt ?? currentPeriodEndsAt,
            NextAssessmentAt = nextAssessmentAt,
            CurrentPeriodEndsAt = currentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            ExpiresAt = subscription.ExpiresAt
        };
    }

    private static string BuildCustomerReference(string userName)
    {
        return $"eshop-user:{userName}";
    }

    private static string BuildSubscriptionReference(string userName, string planHandle)
    {
        return $"eshop-user:{userName}:plan:{planHandle}";
    }

    private static (string FirstName, string LastName, string Email) DeriveCustomerIdentity(string userName)
    {
        var trimmed = userName.Trim();
        var atIndex = trimmed.IndexOf('@');
        var localPart = atIndex > 0 ? trimmed[..atIndex] : trimmed;
        var email = atIndex > 0 ? trimmed : $"{trimmed}@users.eshoponweb.local";

        var nameParts = localPart
            .Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToArray();

        var firstName = nameParts.Length > 0 ? nameParts[0] : localPart;
        var lastName = nameParts.Length > 1 ? nameParts[^1] : "Customer";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        return (firstName, lastName, email);
    }
}
