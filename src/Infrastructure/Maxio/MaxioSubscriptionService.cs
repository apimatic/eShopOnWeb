using System;
using System.Collections.Generic;
using System.Linq;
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
    private const string CustomerReferencePrefix = "eshoponweb:";
    private const string SubscriptionReferenceMarker = ":sub:";

    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create"
    };

    private readonly IMaxioApiClient _client;
    private readonly KeyedAsyncLock _locks;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioApiClient client,
        KeyedAsyncLock locks,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _locks = locks;
        _options = options.Value ?? new MaxioOptions();
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        IReadOnlyList<MaxioProduct> products;
        try
        {
            products = await _client.GetProductsForProductFamilyAsync(familyHandle, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            throw new SubscriptionPlanNotFoundException($"Product family '{familyHandle}' was not found.");
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => MapPlan(product))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userName,
        string email,
        string productHandle,
        string? productPricePointHandle = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user identity is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        var normalizedHandle = productHandle.Trim();
        var normalizedPricePointHandle = string.IsNullOrWhiteSpace(productPricePointHandle)
            ? null
            : productPricePointHandle.Trim();
        var familyHandle = RequireProductFamilyHandle();
        var customerReference = BuildCustomerReference(userName);

        using var lease = await _locks.AcquireAsync(customerReference, cancellationToken);
        try
        {
            var product = await _client.GetProductByHandleAsync(normalizedHandle, cancellationToken);
            if (product is null
                || product.ArchivedAt is not null
                || !string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            {
                throw new SubscriptionPlanNotFoundException($"Subscription plan '{normalizedHandle}' was not found.");
            }

            var customer = await EnsureCustomerAsync(customerReference, userName, email, cancellationToken);
            var existingSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var baseReference = BuildBaseSubscriptionReference(customerReference, normalizedHandle);

            var activeSubscription = existingSubscriptions.FirstOrDefault(subscription =>
                IsForProduct(subscription, normalizedHandle, baseReference) && !IsTerminal(subscription.State));

            if (activeSubscription is not null)
            {
                _logger.LogInformation(
                    "User {CustomerReference} already has active subscription {SubscriptionId} for plan {ProductHandle}.",
                    customerReference,
                    activeSubscription.Id,
                    normalizedHandle);

                return new SubscribeResult(MapSubscription(activeSubscription, product, customer), created: false);
            }

            var subscriptionReference = BuildUniqueSubscriptionReference(baseReference, existingSubscriptions);
            var createRequest = new MaxioCreateSubscription
            {
                ProductHandle = normalizedHandle,
                ProductPricePointHandle = normalizedPricePointHandle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = "remittance"
            };

            try
            {
                var created = await _client.CreateSubscriptionAsync(createRequest, cancellationToken);
                _logger.LogInformation(
                    "Created subscription {SubscriptionId} for user {CustomerReference} on plan {ProductHandle}.",
                    created.Id,
                    customerReference,
                    normalizedHandle);

                return new SubscribeResult(MapSubscription(created, product, customer), created: true);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 422 && IsDuplicateReferenceError(ex))
            {
                var existingByReference = await _client.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existingByReference is not null)
                {
                    return new SubscribeResult(MapSubscription(existingByReference, product, customer), created: false);
                }

                var currentSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var concurrentSubscription = currentSubscriptions.FirstOrDefault(subscription =>
                    IsForProduct(subscription, normalizedHandle, baseReference) && !IsTerminal(subscription.State));

                if (concurrentSubscription is not null)
                {
                    return new SubscribeResult(MapSubscription(concurrentSubscription, product, customer), created: false);
                }

                throw;
            }
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
    }

    public async Task<IReadOnlyList<UserSubscription>> GetMySubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user identity is required.", nameof(userName));
        }

        var customerReference = BuildCustomerReference(userName);

        try
        {
            var customer = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is null)
            {
                return Array.Empty<UserSubscription>();
            }

            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return subscriptions
                .Select(subscription => MapSubscription(subscription, subscription.Product, customer))
                .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(subscription => subscription.Id)
                .ToList();
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string customerReference,
        string userName,
        string email,
        CancellationToken cancellationToken)
    {
        var existing = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveNames(userName, email);
        var customerEmail = string.IsNullOrWhiteSpace(email) ? userName.Trim() : email.Trim();
        var createCustomer = new MaxioCreateCustomer
        {
            FirstName = firstName,
            LastName = lastName,
            Email = customerEmail,
            Reference = customerReference,
            Organization = "eShopOnWeb"
        };

        try
        {
            return await _client.CreateCustomerAsync(createCustomer, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var racedCustomer = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
            if (racedCustomer is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio configuration is incomplete: Maxio:ProductFamilyHandle is required.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private static string BuildCustomerReference(string userName)
    {
        return CustomerReferencePrefix + userName.Trim().ToLowerInvariant();
    }

    private static string BuildBaseSubscriptionReference(string customerReference, string productHandle)
    {
        return customerReference + SubscriptionReferenceMarker + productHandle.Trim().ToLowerInvariant();
    }

    private static string BuildUniqueSubscriptionReference(
        string baseReference,
        IReadOnlyCollection<MaxioSubscription> existingSubscriptions)
    {
        var usedReferences = existingSubscriptions
            .Where(subscription => !string.IsNullOrWhiteSpace(subscription.Reference))
            .Select(subscription => subscription.Reference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!usedReferences.Contains(baseReference))
        {
            return baseReference;
        }

        var suffix = 2;
        while (usedReferences.Contains($"{baseReference}:{suffix}"))
        {
            suffix++;
        }

        return $"{baseReference}:{suffix}";
    }

    private static bool IsForProduct(MaxioSubscription subscription, string productHandle, string baseReference)
    {
        if (!string.IsNullOrWhiteSpace(subscription.Product?.Handle))
        {
            return string.Equals(subscription.Product.Handle, productHandle, StringComparison.OrdinalIgnoreCase);
        }

        return subscription.Reference is not null
               && (string.Equals(subscription.Reference, baseReference, StringComparison.OrdinalIgnoreCase)
                   || subscription.Reference.StartsWith(baseReference + ":", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTerminal(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && TerminalStates.Contains(state);
    }

    private static bool IsDuplicateReferenceError(MaxioApiException exception)
    {
        return exception.Errors.Any(error =>
            error.Contains("reference", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("unique", StringComparison.OrdinalIgnoreCase)
                || error.Contains("taken", StringComparison.OrdinalIgnoreCase)
                || error.Contains("already", StringComparison.OrdinalIgnoreCase)));
    }

    private static (string FirstName, string LastName) DeriveNames(string userName, string email)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = source.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var firstName = parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        var lastName = parts.Length > 1 ? Capitalize(parts[1]) : "Customer";

        return (Truncate(firstName, 100), Truncate(lastName, 100));
    }

    private static string Capitalize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, long? priceOverrideInCents = null)
    {
        var priceInCents = priceOverrideInCents ?? product.PriceInCents ?? 0;
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? "Subscription Plan",
            Description = product.Description,
            PriceInCents = priceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            PricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            PricePointHandle = product.ProductPricePointHandle,
            PricePointName = product.ProductPricePointName,
            InitialChargeInCents = product.InitialChargeInCents,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable
        };
    }

    private static UserSubscription MapSubscription(
        MaxioSubscription subscription,
        MaxioProduct? fallbackProduct,
        MaxioCustomer fallbackCustomer)
    {
        var product = subscription.Product ?? fallbackProduct;
        var customer = subscription.Customer ?? fallbackCustomer;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new UserSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State ?? "unknown",
            Plan = product is null ? null : MapPlan(product, priceInCents),
            ProductId = product?.Id,
            ProductHandle = product?.Handle,
            ProductName = product?.Name,
            PriceInCents = priceInCents,
            Currency = subscription.Currency,
            ProductPricePointId = subscription.ProductPricePointId
                                  ?? product?.ProductPricePointId
                                  ?? product?.DefaultProductPricePointId,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CanceledAt = subscription.CanceledAt,
            ExpiresAt = subscription.ExpiresAt,
            CustomerId = customer?.Id,
            CustomerReference = customer?.Reference ?? subscription.Customer?.Reference,
            CustomerEmail = customer?.Email,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }

    private static BillingProviderException Translate(MaxioApiException exception)
    {
        var message = exception.StatusCode is 401 or 403
            ? "The billing provider rejected the configured credentials."
            : "The billing provider returned an error.";

        return new BillingProviderException(
            message,
            exception.StatusCode,
            exception.Errors,
            innerException: exception);
    }
}
