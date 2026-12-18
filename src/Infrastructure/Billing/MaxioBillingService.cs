using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);
    private static readonly string[] TerminalStates = { "canceled", "expired", "failed_to_create" };

    private readonly IMaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly MaxioUserLockRegistry _userLocks;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        MaxioUserLockRegistry userLocks,
        ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options.Value;
        _cache = cache;
        _userLocks = userLocks;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        _options.Validate();
        var products = await GetProductsAsync(cancellationToken);

        return products
            .Where(product => !product.RequireCreditCard && product.ArchivedAt is null)
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userReference,
        string userEmail,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        _options.Validate();

        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new SubscriptionValidationException("A user reference is required.");
        }

        if (string.IsNullOrWhiteSpace(userEmail))
        {
            throw new SubscriptionValidationException("A user email is required.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionValidationException("A plan handle is required.");
        }

        var normalizedPlanHandle = planHandle.Trim();
        var products = await GetProductsAsync(cancellationToken);
        var plan = products.FirstOrDefault(product =>
            !string.IsNullOrWhiteSpace(product.Handle) &&
            string.Equals(product.Handle, normalizedPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null || plan.ArchivedAt is not null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedPlanHandle);
        }

        if (plan.RequireCreditCard)
        {
            throw new SubscriptionValidationException(
                $"Plan '{plan.Handle}' requires a payment method, which is not supported by this signup flow.");
        }

        using var userLease = await _userLocks.AcquireAsync(userReference, cancellationToken);

        var customer = await EnsureCustomerAsync(userReference, userEmail, cancellationToken);
        var existingSubscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var existingForPlan = existingSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !IsTerminalState(subscription.State));

        if (existingForPlan is not null)
        {
            _logger.LogInformation(
                "Returning existing Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
                existingForPlan.Id,
                plan.Handle);
            return new SubscriptionEnrollmentResult
            {
                Customer = MapCustomer(customer),
                Subscription = MapSubscription(existingForPlan, customer),
                Created = false
            };
        }

        var subscriptionReference = BuildSubscriptionReference(userReference, plan.Handle!, existingSubscriptions.Count);
        var uniquenessToken = DeterministicGuid(
            $"subscription:{userReference}:{plan.Handle!.ToLowerInvariant()}:{existingSubscriptions.Count}");

        MaxioSubscription created;
        try
        {
            created = await CreateSubscriptionAsync(
                plan.Handle!,
                customer.Id,
                subscriptionReference,
                uniquenessToken,
                cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 409)
        {
            var recovered = await RecoverSubscriptionAsync(
                customer,
                plan.Handle!,
                subscriptionReference,
                cancellationToken);

            if (recovered is not null)
            {
                _logger.LogInformation(
                    "Recovered Maxio subscription {SubscriptionId} after duplicate submission.",
                    recovered.Id);

                return new SubscriptionEnrollmentResult
                {
                    Customer = MapCustomer(customer),
                    Subscription = MapSubscription(recovered, customer),
                    Created = false
                };
            }

            _logger.LogWarning(
                "Maxio rejected a duplicate submission for reference {SubscriptionReference} but no subscription exists; retrying once with a fresh token.",
                subscriptionReference);

            try
            {
                created = await CreateSubscriptionAsync(
                    plan.Handle!,
                    customer.Id,
                    subscriptionReference,
                    Guid.NewGuid().ToString("D"),
                    cancellationToken);
            }
            catch (MaxioApiException retryException) when (retryException.StatusCode == 409)
            {
                recovered = await RecoverSubscriptionAsync(
                    customer,
                    plan.Handle!,
                    subscriptionReference,
                    cancellationToken);

                if (recovered is not null)
                {
                    return new SubscriptionEnrollmentResult
                    {
                        Customer = MapCustomer(customer),
                        Subscription = MapSubscription(recovered, customer),
                        Created = false
                    };
                }

                throw;
            }
        }

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
            created.Id,
            plan.Handle);

        return new SubscriptionEnrollmentResult
        {
            Customer = MapCustomer(customer),
            Subscription = MapSubscription(created, customer),
            Created = true
        };
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default)
    {
        _options.Validate();

        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Array.Empty<BillingSubscription>();
        }

        var customer = await _apiClient.FindCustomerByReferenceAsync(userReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => ParseDate(subscription.CreatedAt) ?? DateTimeOffset.MinValue)
            .Select(subscription => MapSubscription(subscription, customer))
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:products:{_options.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<MaxioProduct>? cached) && cached is not null)
        {
            return cached;
        }

        var products = await _apiClient.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);
        var activeProducts = products
            .Where(product => product.ArchivedAt is null)
            .ToList();

        _cache.Set(cacheKey, (IReadOnlyList<MaxioProduct>)activeProducts, CatalogCacheDuration);
        return activeProducts;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userReference,
        string userEmail,
        CancellationToken cancellationToken)
    {
        var existing = await _apiClient.FindCustomerByReferenceAsync(userReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitCustomerName(userEmail);
        try
        {
            return await _apiClient.CreateCustomerAsync(
                new MaxioCustomerCreateInput
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = userEmail,
                    Reference = userReference
                },
                DeterministicGuid($"customer:{userReference}"),
                cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 409 || exception.StatusCode == 422)
        {
            var recovered = await _apiClient.FindCustomerByReferenceAsync(userReference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            if (exception.StatusCode == 409)
            {
                return await _apiClient.CreateCustomerAsync(
                    new MaxioCustomerCreateInput
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = userEmail,
                        Reference = userReference
                    },
                    Guid.NewGuid().ToString("D"),
                    cancellationToken);
            }

            throw;
        }
    }

    private Task<MaxioSubscription> CreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string subscriptionReference,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        return _apiClient.CreateSubscriptionAsync(
            new MaxioSubscriptionCreateInput
            {
                ProductHandle = planHandle,
                CustomerId = customerId,
                Reference = subscriptionReference,
                PaymentCollectionMethod = "remittance"
            },
            uniquenessToken,
            cancellationToken);
    }

    private async Task<MaxioSubscription?> RecoverSubscriptionAsync(
        MaxioCustomer customer,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var byReference = await _apiClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (byReference is not null)
        {
            return byReference;
        }

        var subscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase) &&
            !IsTerminalState(subscription.State));
    }

    private static bool IsTerminalState(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) &&
               TerminalStates.Contains(state, StringComparer.OrdinalIgnoreCase);
    }

    private static string BuildSubscriptionReference(string userReference, string planHandle, int existingCount)
    {
        return $"{userReference}:{planHandle.ToLowerInvariant()}:{existingCount}";
    }

    private static string DeterministicGuid(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }

    private static (string FirstName, string LastName) SplitCustomerName(string emailOrName)
    {
        var localPart = emailOrName;
        var atIndex = localPart.IndexOf('@');
        if (atIndex > 0)
        {
            localPart = localPart[..atIndex];
        }

        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("eShopOnWeb", "Customer");
        }

        if (parts.Length == 1)
        {
            return (parts[0], "Customer");
        }

        return (parts[0], string.Join(" ", parts.Skip(1)));
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            InitialChargeInCents = product.InitialChargeInCents,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            Taxable = product.Taxable,
            RequiresPaymentMethod = product.RequireCreditCard,
            ArchivedAt = product.ArchivedAt
        };
    }

    private static BillingCustomer MapCustomer(MaxioCustomer customer)
    {
        return new BillingCustomer
        {
            Id = customer.Id,
            Reference = customer.Reference,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email
        };
    }

    private static BillingSubscription MapSubscription(MaxioSubscription subscription, MaxioCustomer? customer = null)
    {
        return new BillingSubscription
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference ?? customer?.Reference,
            Reference = subscription.Reference,
            ProductId = subscription.Product?.Id,
            ProductHandle = subscription.Product?.Handle,
            ProductName = subscription.Product?.Name,
            PriceInCents = subscription.PriceInCents,
            State = subscription.State ?? string.Empty,
            CurrentPeriodStartedAt = ParseDate(subscription.CurrentPeriodStartedAt),
            CurrentPeriodEndsAt = ParseDate(subscription.CurrentPeriodEndsAt),
            NextAssessmentAt = ParseDate(subscription.NextAssessmentAt),
            CreatedAt = ParseDate(subscription.CreatedAt),
            UpdatedAt = ParseDate(subscription.UpdatedAt)
        };
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }
}
