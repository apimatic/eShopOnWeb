using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioClient _maxioClient;
    private readonly CatalogContext _catalogContext;
    private readonly MaxioSettings _settings;
    private readonly ISubscriptionLockProvider _lockProvider;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxioClient,
        CatalogContext catalogContext,
        IOptions<MaxioSettings> settings,
        ISubscriptionLockProvider lockProvider,
        ILogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _catalogContext = catalogContext;
        _settings = settings.Value;
        _lockProvider = lockProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetPlanProductsAsync(cancellationToken);
        return products
            .Select(MapPlan)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var normalizedHandle = planHandle.Trim();
        var plan = (await GetPlanProductsAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, normalizedHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedHandle);
        }

        if (plan.RequireCreditCard == true)
        {
            throw new PlanRequiresPaymentMethodException(normalizedHandle);
        }

        var customerReference = SubscriptionReferences.ForCustomer(user.Id);
        var subscriptionReference = SubscriptionReferences.ForSubscription(user.Id, plan.Handle!);

        var gate = _lockProvider.GetLock(subscriptionReference);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(user, cancellationToken);

            var existing = await _maxioClient.FindSubscriptionByReferenceAsync(
                subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                EnsureSameCustomer(existing, customer, subscriptionReference);
                await UpsertEnrollmentAsync(user.Id, customer, existing, cancellationToken);
                return new SubscribeResult(MapSubscription(existing), created: false);
            }

            MaxioSubscription subscription;
            try
            {
                subscription = await _maxioClient.CreateSubscriptionAsync(new MaxioCreateSubscription
                {
                    ProductHandle = plan.Handle!,
                    CustomerReference = customerReference,
                    Reference = subscriptionReference,
                    PaymentCollectionMethod = "remittance"
                }, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.IsDuplicateReference)
            {
                // Another request won the race between lookup and create.
                // Maxio's unique reference constraint guarantees it is the
                // same logical enrollment, so return it instead of failing.
                var raced = await _maxioClient.FindSubscriptionByReferenceAsync(
                    subscriptionReference, cancellationToken);
                if (raced is null)
                {
                    throw new InvalidOperationException(
                        "Maxio reported a duplicate subscription reference but the subscription could not be read.", ex);
                }

                EnsureSameCustomer(raced, customer, subscriptionReference);
                await UpsertEnrollmentAsync(user.Id, customer, raced, cancellationToken);
                return new SubscribeResult(MapSubscription(raced), created: false);
            }

            await UpsertEnrollmentAsync(user.Id, customer, subscription, cancellationToken);
            return new SubscribeResult(MapSubscription(subscription), created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var customerReference = SubscriptionReferences.ForCustomer(user.Id);
        var customer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListSubscriptionsForCustomerAsync(
            customer.Id, cancellationToken);

        var result = new List<SubscriptionDto>(subscriptions.Count);
        foreach (var subscription in subscriptions)
        {
            result.Add(MapSubscription(subscription));
            await UpsertEnrollmentAsync(user.Id, customer, subscription, cancellationToken);
        }

        return result
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetPlanProductsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Load it from MAXIO_DEFAULT_PRODUCT_FAMILY into user-secrets.");
        }

        var family = (await _maxioClient.ListProductFamiliesAsync(cancellationToken))
            .FirstOrDefault(f => string.Equals(
                f.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new InvalidOperationException(
                $"Maxio product family '{_settings.ProductFamilyHandle}' was not found. " +
                "Verify Maxio:ProductFamilyHandle and that the catalog has been seeded.");
        }

        var products = await _maxioClient.ListProductsForProductFamilyAsync(family.Id, cancellationToken);
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferences.ForCustomer(user.Id);
        var existing = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = !string.IsNullOrWhiteSpace(user.Email)
            ? user.Email!
            : !string.IsNullOrWhiteSpace(user.UserName)
                ? user.UserName!
                : $"{user.Id}@eshop.local";

        var nameSource = !string.IsNullOrWhiteSpace(user.UserName) ? user.UserName! : email;
        var firstName = nameSource.Split('@')[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        var newCustomer = new MaxioCreateCustomer
        {
            FirstName = Truncate(firstName, 100),
            LastName = "Customer",
            Email = email,
            Reference = reference
        };

        try
        {
            return await _maxioClient.CreateCustomerAsync(newCustomer, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // A concurrent request created the same deterministic reference.
            return await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new InvalidOperationException(
                    "Maxio reported a duplicate customer reference but the customer could not be read.", ex);
        }
    }

    private static void EnsureSameCustomer(
        MaxioSubscription subscription, MaxioCustomer customer, string subscriptionReference)
    {
        if (subscription.Customer is not null && subscription.Customer.Id != customer.Id)
        {
            throw new InvalidOperationException(
                $"Subscription reference '{subscriptionReference}' is already associated with a different Maxio customer.");
        }
    }

    private async Task UpsertEnrollmentAsync(
        string userId,
        MaxioCustomer customer,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        var planHandle = subscription.Product?.Handle ?? "unknown";
        var planName = subscription.Product?.Name ?? planHandle;
        var priceInCents = GetPriceInCents(subscription);
        var currency = subscription.Currency ?? string.Empty;
        var intervalUnit = subscription.Product?.IntervalUnit ?? string.Empty;
        var state = subscription.State ?? string.Empty;
        var nextBillingAt = GetNextBillingDate(subscription);
        var subscriptionReference = string.IsNullOrWhiteSpace(subscription.Reference)
            ? SubscriptionReferences.ForSubscription(userId, planHandle)
            : subscription.Reference!;

        try
        {
            var enrollment = await _catalogContext.SubscriptionEnrollments
                .FirstOrDefaultAsync(
                    e => e.UserId == userId && e.PlanHandle == planHandle,
                    cancellationToken);

            if (enrollment is null)
            {
                enrollment = new SubscriptionEnrollment(
                    userId,
                    customer.Reference ?? SubscriptionReferences.ForCustomer(userId),
                    customer.Id,
                    subscription.Id,
                    subscriptionReference,
                    planHandle,
                    planName,
                    priceInCents,
                    currency,
                    intervalUnit,
                    state,
                    nextBillingAt);
                _catalogContext.SubscriptionEnrollments.Add(enrollment);
            }
            else
            {
                enrollment.UpdateFrom(
                    customer.Id,
                    planName,
                    priceInCents,
                    currency,
                    intervalUnit,
                    state,
                    nextBillingAt);
            }

            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // Maxio is the system of record. A local projection failure must
            // not fail the subscription flow; surface it in logs instead.
            _logger.LogWarning(ex,
                "Failed to persist local subscription enrollment for user {UserId} and plan {PlanHandle}.",
                userId, planHandle);
        }
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        ProductId = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle ?? string.Empty : product.Name!,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Price = (product.PriceInCents ?? 0) / 100m,
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit ?? "month",
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        SetupFeeInCents = product.InitialChargeInCents,
        RequiresPaymentMethod = product.RequireCreditCard ?? false,
        ProductFamilyHandle = product.ProductFamily?.Handle
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        SubscriptionId = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        ProductFamilyHandle = subscription.Product?.ProductFamily?.Handle,
        PriceInCents = GetPriceInCents(subscription),
        Price = GetPriceInCents(subscription) / 100m,
        Currency = subscription.Currency,
        State = subscription.State,
        NextBillingDate = GetNextBillingDate(subscription),
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod
    };

    private static long GetPriceInCents(MaxioSubscription subscription) =>
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;

    private static DateTimeOffset? GetNextBillingDate(MaxioSubscription subscription) =>
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}