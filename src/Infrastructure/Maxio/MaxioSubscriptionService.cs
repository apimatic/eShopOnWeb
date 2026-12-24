using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing. Maxio is the system of
/// record: the eShop user name is mapped to a deterministic customer reference, and
/// enrollment references are deterministic per user and plan, so repeated requests
/// cannot create duplicate customers or subscriptions.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Maxio collection method for subscriptions that are invoiced rather than
    // charged automatically. The seeded plans do not require a payment method.
    private const string InvoiceCollectionMethod = "remittance";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    private readonly IMaxioApiClient _maxio;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioApiClient maxio, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxio.GetProductsByFamilyHandleAsync(_options.ProductFamilyHandle, cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);

        return products
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => MapPlan(p, site.Currency))
            .ToList();
    }

    public async Task<SubscriptionEnrollment> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A signed-in user is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);
        }

        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customerReference = BuildCustomerReference(userName);
        var userLock = UserLocks.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));

        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userName, customerReference, cancellationToken);
            var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = subscriptions.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                IsCurrentState(s.State));

            if (existing is not null)
            {
                _logger.LogInformation("User already has an active subscription to plan {PlanHandle}", plan.Handle);
                return new SubscriptionEnrollment(MapSubscription(existing), alreadySubscribed: true);
            }

            var reference = NextSubscriptionReference(subscriptions, customerReference, plan.Handle);

            try
            {
                var created = await _maxio.CreateSubscriptionAsync(
                    new MaxioCreateSubscriptionRequest(plan.Handle, customer.Id, reference, InvoiceCollectionMethod),
                    cancellationToken);

                _logger.LogInformation("Created Maxio subscription {SubscriptionId} for plan {PlanHandle}", created.Id, plan.Handle);
                return new SubscriptionEnrollment(MapSubscription(created), alreadySubscribed: false);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A concurrent request may have created the subscription between our
                // check and create. Maxio enforces unique references, so recover the
                // existing subscription and treat the call as idempotent.
                var raced = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (raced is not null)
                {
                    _logger.LogInformation("Recovered existing Maxio subscription for reference after a duplicate create");
                    return new SubscriptionEnrollment(MapSubscription(raced), alreadySubscribed: true);
                }

                throw;
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Array.Empty<CustomerSubscription>();
        }

        var customerReference = BuildCustomerReference(userName);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapSubscription)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userName, string customerReference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveName(userName);

        try
        {
            return await _maxio.CreateCustomerAsync(
                new MaxioCreateCustomerRequest(firstName, lastName, userName, customerReference),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another request created the same deterministic customer reference.
            var raced = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static bool IsCurrentState(string? state) =>
        !string.IsNullOrWhiteSpace(state) &&
        !string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(state, "trial_ended", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase);

    private static string NextSubscriptionReference(IReadOnlyList<MaxioSubscription> subscriptions, string customerReference, string planHandle)
    {
        var baseReference = BuildSubscriptionReference(customerReference, planHandle);
        var usedReferences = new HashSet<string>(
            subscriptions.Select(s => s.Reference).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!),
            StringComparer.OrdinalIgnoreCase);

        if (!usedReferences.Contains(baseReference))
        {
            return baseReference;
        }

        // A previous subscription to this plan was canceled. Keep the reference
        // deterministic and unique so a re-subscription does not collide with it.
        var suffix = 2;
        string candidate;
        do
        {
            candidate = $"{baseReference}-{suffix++}";
        }
        while (usedReferences.Contains(candidate));

        return candidate;
    }

    private static string BuildCustomerReference(string userName)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        var reference = $"eshop-user-{normalized}";

        return reference.Length <= 180
            ? reference
            : $"eshop-user-{Hash(normalized)}";
    }

    private static string BuildSubscriptionReference(string customerReference, string planHandle)
    {
        var reference = $"{customerReference}-sub-{planHandle.Trim().ToLowerInvariant()}";

        return reference.Length <= 200
            ? reference
            : $"eshop-sub-{Hash($"{customerReference}|{planHandle.Trim().ToLowerInvariant()}")}";
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static (string FirstName, string LastName) DeriveName(string userName)
    {
        var at = userName.IndexOf('@');
        var localPart = at > 0 ? userName[..at] : userName;
        if (string.IsNullOrWhiteSpace(localPart))
        {
            localPart = "eShop";
        }

        return (localPart.Length > 100 ? localPart[..100] : localPart, "Customer");
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, string currency) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static CustomerSubscription MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency ?? string.Empty,
        Interval = subscription.Product?.Interval ?? 0,
        IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
        State = subscription.State,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? string.Empty,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt,
        ExpiresAt = subscription.ExpiresAt
    };
}