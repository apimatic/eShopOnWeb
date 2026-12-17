using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(
        string userReference,
        string userEmail,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken);
}

public sealed record SubscribeResult(SubscriptionDto Subscription, bool Created);

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}

public sealed class MaxioCatalogNotFoundException : Exception
{
    public MaxioCatalogNotFoundException(string message) : base(message)
    {
    }
}

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> UserLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IMaxioBillingClient _client;
    private readonly MaxioSettings _settings;

    public SubscriptionBillingService(IMaxioBillingClient client, IOptions<MaxioSettings> settings)
    {
        _client = client;
        _settings = settings.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _client.ListProductsAsync(cancellationToken);
        return products
            .Where(product => IsInFamily(product, family) && product.ArchivedAt == null)
            .OrderBy(product => product.PriceInCents ?? long.MaxValue)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userReference,
        string userEmail,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new ArgumentException("A user reference is required.", nameof(userReference));
        }

        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _client.ListProductsAsync(cancellationToken);
        var plan = products.FirstOrDefault(product =>
            IsInFamily(product, family) &&
            product.ArchivedAt == null &&
            (planId.HasValue
                ? product.Id == planId.Value
                : string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase)));

        if (plan == null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionPlanNotFoundException(
                planId.HasValue
                    ? $"Subscription plan with id {planId.Value} was not found in product family '{_settings.ProductFamilyHandle}'."
                    : $"Subscription plan '{planHandle}' was not found in product family '{_settings.ProductFamilyHandle}'.");
        }

        var userLock = UserLocks.GetOrAdd(userReference, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userReference, userEmail, cancellationToken);
            var subscriptionReference = BuildSubscriptionReference(userReference, plan.Handle);

            var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing != null)
            {
                return new SubscribeResult(MapSubscription(existing, plan), false);
            }

            MaxioSubscription created;
            try
            {
                created = await _client.CreateSubscriptionAsync(
                    new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = (plan.RequireCreditCard ?? false) ? null : "remittance"
                    },
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 422)
            {
                existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existing == null)
                {
                    throw;
                }

                return new SubscribeResult(MapSubscription(existing, plan), false);
            }

            return new SubscribeResult(MapSubscription(created, plan), true);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Array.Empty<SubscriptionDto>();
        }

        var customer = await _client.LookupCustomerByReferenceAsync(userReference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListSubscriptionsByCustomerAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .Select(subscription => MapSubscription(subscription, null))
            .ToList();
    }

    private async Task<MaxioProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new MaxioCatalogNotFoundException("Maxio:ProductFamilyHandle is not configured.");
        }

        var families = await _client.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(item =>
            string.Equals(item.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));
        if (family == null)
        {
            throw new MaxioCatalogNotFoundException(
                $"Product family '{_settings.ProductFamilyHandle}' was not found in Maxio.");
        }

        return family;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userReference,
        string userEmail,
        CancellationToken cancellationToken)
    {
        var customer = await _client.LookupCustomerByReferenceAsync(userReference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var (firstName, lastName) = SplitDisplayName(userReference);
        var email = !string.IsNullOrWhiteSpace(userEmail)
            ? userEmail
            : userReference.Contains('@', StringComparison.Ordinal)
                ? userReference
                : $"{userReference}@eshoponweb.local";

        try
        {
            return await _client.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = email,
                    Reference = userReference,
                    Organization = "eShopOnWeb"
                },
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            customer = await _client.LookupCustomerByReferenceAsync(userReference, cancellationToken);
            if (customer != null)
            {
                return customer;
            }

            throw;
        }
    }

    private static bool IsInFamily(MaxioProduct product, MaxioProductFamily family)
    {
        if (product.ProductFamily == null)
        {
            return false;
        }

        if (product.ProductFamily.Id == family.Id)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(family.Handle) &&
               string.Equals(product.ProductFamily.Handle, family.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSubscriptionReference(string userReference, string planHandle)
    {
        return $"eshop:{userReference}:{planHandle}";
    }

    private static (string FirstName, string LastName) SplitDisplayName(string userReference)
    {
        var localPart = userReference;
        var atIndex = localPart.IndexOf('@', StringComparison.Ordinal);
        if (atIndex > 0)
        {
            localPart = localPart[..atIndex];
        }

        var parts = localPart
            .Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..])
            .ToList();

        return parts.Count switch
        {
            0 => ("eShop", "Customer"),
            1 => (parts[0], "Customer"),
            _ => (parts[0], string.Join(" ", parts.Skip(1)))
        };
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        var priceInCents = product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            RequireCreditCard = product.RequireCreditCard ?? false,
            RequestCreditCard = product.RequestCreditCard ?? false,
            Taxable = product.Taxable ?? false,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            InitialChargeInCents = product.InitialChargeInCents,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit,
            ProductFamilyId = product.ProductFamily?.Id,
            ProductFamilyHandle = product.ProductFamily?.Handle,
            ProductFamilyName = product.ProductFamily?.Name,
            ProductPricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            ProductPricePointName = product.ProductPricePointName,
            DefaultProductPricePointId = product.DefaultProductPricePointId
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, MaxioProduct? fallbackPlan)
    {
        var product = subscription.Product ?? fallbackPlan;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents;
        var nextAssessmentAt = subscription.NextAssessmentAt;
        var currentPeriodEndsAt = subscription.CurrentPeriodEndsAt;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            CustomerId = subscription.CustomerId ?? subscription.Customer?.Id,
            PlanId = product?.Id,
            ProductId = product?.Id,
            PlanHandle = product?.Handle,
            ProductHandle = product?.Handle,
            PlanName = product?.Name,
            ProductName = product?.Name,
            Plan = product == null
                ? null
                : new SubscriptionPlanSummary
                {
                    Id = product.Id,
                    Handle = product.Handle,
                    Name = product.Name,
                    PriceInCents = product.PriceInCents ?? priceInCents,
                    Price = (product.PriceInCents ?? priceInCents) / 100m,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit
                },
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            Currency = subscription.Currency,
            NextBillingAt = nextAssessmentAt ?? currentPeriodEndsAt,
            NextAssessmentAt = nextAssessmentAt,
            CurrentPeriodEndsAt = currentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            TrialStartedAt = subscription.TrialStartedAt,
            TrialEndedAt = subscription.TrialEndedAt,
            ExpiresAt = subscription.ExpiresAt,
            BalanceInCents = subscription.BalanceInCents,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            PaymentType = subscription.PaymentType,
            ProductPricePointId = subscription.ProductPricePointId ?? product?.ProductPricePointId
        };
    }
}
