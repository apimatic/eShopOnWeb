using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    private readonly IMaxioClient _maxioClient;
    private readonly CatalogContext _catalogContext;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioClient maxioClient,
        CatalogContext catalogContext,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _catalogContext = catalogContext;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        _options.Value.EnsureConfigured();

        var products = await _maxioClient.GetProductsForFamilyAsync(
            _options.Value.ProductFamilyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        string userId,
        string userName,
        string email,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionValidationException("A valid authenticated user is required.");
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionValidationException("A subscription plan handle is required.");
        }

        _options.Value.EnsureConfigured();

        var normalizedProductHandle = productHandle.Trim();
        var userLock = UserLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);

        try
        {
            var product = await _maxioClient.GetProductByHandleAsync(
                normalizedProductHandle, cancellationToken);

            if (product is null)
            {
                throw new SubscriptionPlanNotFoundException(normalizedProductHandle);
            }

            if (product.ArchivedAt is not null)
            {
                throw new SubscriptionValidationException(
                    $"Subscription plan '{normalizedProductHandle}' is archived and cannot be subscribed to.");
            }

            if (!string.Equals(
                    product.ProductFamily?.Handle,
                    _options.Value.ProductFamilyHandle,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new SubscriptionValidationException(
                    $"Subscription plan '{normalizedProductHandle}' does not belong to the configured Maxio product family.");
            }

            var customer = await EnsureCustomerAsync(
                userId, userName, email, cancellationToken);

            var subscriptionReference = BuildSubscriptionReference(userId, product.Handle);
            var existingSubscription = await _maxioClient.LookupSubscriptionByReferenceAsync(
                subscriptionReference, cancellationToken);

            if (existingSubscription is not null && IsReusable(existingSubscription))
            {
                _logger.LogInformation(
                    "Returning existing Maxio subscription {SubscriptionId} for user {UserId} and plan {PlanHandle}.",
                    existingSubscription.Id, userId, product.Handle);

                return await PersistAndMapAsync(
                    userId, userName, customer, existingSubscription, product, cancellationToken);
            }

            var customerSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(
                customer.Id, cancellationToken);

            var matchingCustomerSubscription = customerSubscriptions
                .FirstOrDefault(subscription =>
                    IsReusable(subscription) &&
                    string.Equals(
                        subscription.Product?.Handle,
                        product.Handle,
                        StringComparison.OrdinalIgnoreCase));

            if (matchingCustomerSubscription is not null)
            {
                _logger.LogInformation(
                    "Found existing reusable Maxio subscription {SubscriptionId} for customer {CustomerId} and plan {PlanHandle}.",
                    matchingCustomerSubscription.Id, customer.Id, product.Handle);

                return await PersistAndMapAsync(
                    userId, userName, customer, matchingCustomerSubscription, product, cancellationToken);
            }

            if (existingSubscription is not null)
            {
                subscriptionReference = $"{subscriptionReference}-{Guid.NewGuid():N}";
            }

            MaxioSubscription createdSubscription;
            var uniquenessToken = CreateDeterministicUniquenessToken(
                $"{userId}:subscription:{subscriptionReference}");

            try
            {
                createdSubscription = await _maxioClient.CreateSubscriptionAsync(
                    new MaxioCreateSubscription
                    {
                        ProductHandle = product.Handle,
                        CustomerId = customer.Id,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = "remittance"
                    },
                    uniquenessToken,
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                var recoveredSubscription = await _maxioClient.LookupSubscriptionByReferenceAsync(
                    subscriptionReference, cancellationToken);

                if (recoveredSubscription is null)
                {
                    throw;
                }

                createdSubscription = recoveredSubscription;
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                createdSubscription.Id, userId, product.Handle);

            return await PersistAndMapAsync(
                userId, userName, customer, createdSubscription, product, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionValidationException("A valid authenticated user is required.");
        }

        _options.Value.EnsureConfigured();

        var customer = await _maxioClient.LookupCustomerByReferenceAsync(
            BuildCustomerReference(userId), cancellationToken);

        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(
            customer.Id, cancellationToken);

        return subscriptions
            .Select(subscription => MapSubscription(subscription, customer.Id))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userId,
        string userName,
        string email,
        CancellationToken cancellationToken)
    {
        var customerReference = BuildCustomerReference(userId);
        var existingCustomer = await _maxioClient.LookupCustomerByReferenceAsync(
            customerReference, cancellationToken);

        if (existingCustomer is not null)
        {
            return existingCustomer;
        }

        var normalizedEmail = !string.IsNullOrWhiteSpace(email)
            ? email.Trim()
            : !string.IsNullOrWhiteSpace(userName)
                ? userName.Trim()
                : $"{userId}@eshop.local";

        var (firstName, lastName) = DeriveCustomerName(userName, normalizedEmail);

        try
        {
            var createdCustomer = await _maxioClient.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = normalizedEmail,
                    Reference = customerReference
                },
                CreateDeterministicUniquenessToken($"{userId}:customer"),
                cancellationToken);

            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for user {UserId}.",
                createdCustomer.Id, userId);

            return createdCustomer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var recoveredCustomer = await _maxioClient.LookupCustomerByReferenceAsync(
                customerReference, cancellationToken);

            if (recoveredCustomer is null)
            {
                throw;
            }

            return recoveredCustomer;
        }
    }

    private async Task<SubscriptionDetails> PersistAndMapAsync(
        string userId,
        string userName,
        MaxioCustomer customer,
        MaxioSubscription subscription,
        MaxioProduct requestedProduct,
        CancellationToken cancellationToken)
    {
        var details = MapSubscription(subscription, customer.Id, requestedProduct);
        var customerReference = string.IsNullOrWhiteSpace(customer.Reference)
            ? BuildCustomerReference(userId)
            : customer.Reference!;

        var mapping = await _catalogContext.UserSubscriptions
            .FirstOrDefaultAsync(
                entry => entry.UserId == userId && entry.ProductHandle == details.ProductHandle,
                cancellationToken);

        if (mapping is null)
        {
            mapping = new UserSubscription
            {
                UserId = userId,
                ProductHandle = details.ProductHandle
            };
            _catalogContext.UserSubscriptions.Add(mapping);
        }

        mapping.UserName = userName;
        mapping.MaxioCustomerId = customer.Id;
        mapping.MaxioCustomerReference = customerReference;
        mapping.MaxioSubscriptionId = subscription.Id;
        mapping.MaxioSubscriptionReference = details.Reference;
        mapping.ProductName = details.ProductName;
        mapping.State = details.State;
        mapping.PriceInCents = details.PriceInCents;
        mapping.Currency = details.Currency;
        mapping.NextBillingDate = details.NextBillingDate;
        mapping.CreatedAt = details.CreatedAt;
        mapping.UpdatedAt = details.UpdatedAt;

        await _catalogContext.SaveChangesAsync(cancellationToken);

        return details;
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit,
            ProductFamilyId = product.ProductFamily?.Id,
            ProductFamilyHandle = product.ProductFamily?.Handle,
            ProductFamilyName = product.ProductFamily?.Name,
            ArchivedAt = product.ArchivedAt
        };
    }

    private static SubscriptionDetails MapSubscription(
        MaxioSubscription subscription,
        int customerId,
        MaxioProduct? fallbackProduct = null)
    {
        var product = subscription.Product ?? fallbackProduct;
        var priceInCents = subscription.ProductPriceInCents
            ?? product?.PriceInCents
            ?? 0;
        var nextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt;

        return new SubscriptionDetails
        {
            Id = subscription.Id,
            SubscriptionId = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customerId,
            Reference = subscription.Reference ?? string.Empty,
            State = subscription.State ?? string.Empty,
            ProductHandle = product?.Handle ?? string.Empty,
            ProductName = product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency ?? string.Empty,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            NextBillingDate = nextBillingDate,
            NextBillingAt = nextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }

    private static bool IsReusable(MaxioSubscription subscription)
    {
        return !string.Equals(subscription.State, "canceled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subscription.State, "expired", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subscription.State, "failed_to_create", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string BuildSubscriptionReference(string userId, string productHandle)
        => $"eshop-user-{userId}-plan-{productHandle}";

    private static (string FirstName, string LastName) DeriveCustomerName(string userName, string email)
    {
        var source = !string.IsNullOrWhiteSpace(userName) ? userName : email;
        var localPart = source.Split('@')[0];
        var parts = localPart.Split(
            new[] { '.', '_', '-', '+' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        var firstName = parts[0];
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";

        if (firstName.Length > 100)
        {
            firstName = firstName[..100];
        }

        if (lastName.Length > 100)
        {
            lastName = lastName[..100];
        }

        return (firstName, lastName);
    }

    private static string CreateDeterministicUniquenessToken(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString();
    }
}
