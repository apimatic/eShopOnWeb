using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const string PlanReferenceMarker = ":plan:";

    private readonly IMaxioApiClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioApiClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = await _client.GetProductsForFamilyAsync(familyHandle, cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var selectedPlan = plans.FirstOrDefault(plan =>
            string.Equals(plan.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (selectedPlan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle.Trim());
        }

        var userKey = NormalizeUserKey(userName);
        var customer = await EnsureCustomerAsync(userKey, userName, cancellationToken);
        var subscriptionReference = BuildSubscriptionReference(userKey, selectedPlan.Handle);

        var existingSubscription = await _client.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existingSubscription is not null)
        {
            return new SubscribeResult
            {
                Subscription = MapSubscription(existingSubscription),
                Created = false
            };
        }

        try
        {
            var created = await _client.CreateSubscriptionAsync(selectedPlan.Handle, customer.Id, subscriptionReference, cancellationToken);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for plan {PlanHandle}", created.Id, selectedPlan.Handle);
            return new SubscribeResult
            {
                Subscription = MapSubscription(created),
                Created = true
            };
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var racedSubscription = await _client.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (racedSubscription is not null)
            {
                return new SubscribeResult
                {
                    Subscription = MapSubscription(racedSubscription),
                    Created = false
                };
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var customerReference = BuildCustomerReference(NormalizeUserKey(userName));
        var customer = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userKey, string userName, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userKey);
        var existing = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (email, firstName, lastName) = DeriveCustomerIdentity(userName);
        try
        {
            var created = await _client.CreateCustomerAsync(reference, email, firstName, lastName, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId}", created.Id);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var racedCustomer = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
            if (racedCustomer is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle?.Trim() ?? string.Empty,
            Name = product.Name ?? product.Handle?.Trim() ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents ?? 0,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            RequireCreditCard = product.RequireCreditCard ?? false,
            RequestCreditCard = product.RequestCreditCard ?? false,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents
        };
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product is null ? null : MapPlan(subscription.Product);
        var planHandle = product?.Handle ?? ExtractPlanHandle(subscription.Reference) ?? string.Empty;

        return new SubscriptionInfo
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = planHandle,
            PlanName = product?.Name ?? planHandle,
            ProductId = product?.Id,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Currency = subscription.Currency,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            CustomerId = subscription.Customer?.Id,
            CustomerEmail = subscription.Customer?.Email,
            CustomerReference = subscription.Customer?.Reference,
            CreatedAt = subscription.CreatedAt,
            Product = product
        };
    }

    private static string NormalizeUserKey(string userName)
    {
        return userName.Trim().ToLowerInvariant();
    }

    private static string BuildCustomerReference(string userKey)
    {
        return $"{CustomerReferencePrefix}{userKey}";
    }

    private static string BuildSubscriptionReference(string userKey, string planHandle)
    {
        return $"{CustomerReferencePrefix}{userKey}{PlanReferenceMarker}{planHandle.Trim().ToLowerInvariant()}";
    }

    private static string? ExtractPlanHandle(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var markerIndex = reference.LastIndexOf(PlanReferenceMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return null;
        }

        var handle = reference[(markerIndex + PlanReferenceMarker.Length)..].Trim();
        return handle.Length == 0 ? null : handle;
    }

    private static (string Email, string FirstName, string LastName) DeriveCustomerIdentity(string userName)
    {
        var trimmed = userName.Trim();
        string email;

        if (trimmed.Contains('@'))
        {
            email = trimmed.ToLowerInvariant();
        }
        else
        {
            var localPart = new string(trimmed
                .Where(character => char.IsLetterOrDigit(character) || character is '.' or '_' or '-')
                .ToArray());
            if (string.IsNullOrWhiteSpace(localPart))
            {
                localPart = "user";
            }

            email = $"{localPart}@eshoponweb.local";
        }

        var atIndex = email.IndexOf('@');
        var firstName = atIndex > 0 ? email[..atIndex] : email;
        if (firstName.Length > 50)
        {
            firstName = firstName[..50];
        }

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        return (email, firstName, "Customer");
    }
}
