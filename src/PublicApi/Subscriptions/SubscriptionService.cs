using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "on_hold",
        "suspended",
        "trial_ended"
    };

    private readonly IMaxioClient _maxioClient;
    private readonly CatalogContext _dbContext;
    private readonly ISubscriptionLockProvider _lockProvider;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxioClient,
        CatalogContext dbContext,
        ISubscriptionLockProvider lockProvider,
        ILogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _dbContext = dbContext;
        _lockProvider = lockProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxioClient.ListFamilyProductsAsync(cancellationToken);
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken = default)
    {
        var normalizedHandle = planHandle.Trim();

        await using var lease = await _lockProvider.AcquireAsync(user.Reference, cancellationToken);

        var products = await _maxioClient.ListFamilyProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(p =>
            p.ArchivedAt is null
            && !string.IsNullOrWhiteSpace(p.Handle)
            && string.Equals(p.Handle, normalizedHandle, StringComparison.OrdinalIgnoreCase));

        if (product is null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedHandle);
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var samePlanSubscriptions = existingSubscriptions
            .Where(s => string.Equals(s.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var existingLiveSubscription = samePlanSubscriptions.FirstOrDefault(IsLiveOrPending);

        if (existingLiveSubscription is not null)
        {
            await SyncLocalAsync(user.Reference, customer.Id, new[] { existingLiveSubscription }, cancellationToken);
            _logger.LogInformation(
                "User {UserReference} is already subscribed to plan {PlanHandle} with Maxio subscription {SubscriptionId}.",
                user.Reference,
                product.Handle,
                existingLiveSubscription.Id);
            return new SubscribeResult(MapSubscription(existingLiveSubscription, customer.Id), alreadyExisted: true);
        }

        var uniquenessToken = DeterministicGuid($"subscription:{customer.Id}:{product.Handle}:{samePlanSubscriptions.Count}");
        var site = await _maxioClient.GetSiteAsync(cancellationToken);
        var subscriptionAttributes = new MaxioSubscriptionAttributes
        {
            ProductHandle = product.Handle!,
            CustomerId = customer.Id,
            PaymentCollectionMethod = product.RequireCreditCard
                ? null
                : site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
        };

        MaxioSubscription createdSubscription;
        var alreadyExisted = false;
        try
        {
            createdSubscription = await _maxioClient.CreateSubscriptionAsync(
                subscriptionAttributes,
                uniquenessToken,
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var concurrentSubscription = await WaitForLiveSubscriptionAsync(customer.Id, product.Handle!, cancellationToken);
            if (concurrentSubscription is not null)
            {
                createdSubscription = concurrentSubscription;
                alreadyExisted = true;
            }
            else
            {
                createdSubscription = await _maxioClient.CreateSubscriptionAsync(
                    subscriptionAttributes,
                    Guid.NewGuid().ToString("D"),
                    cancellationToken);
            }
        }

        await SyncLocalAsync(user.Reference, customer.Id, new[] { createdSubscription }, cancellationToken);
        _logger.LogInformation(
            "User {UserReference} subscribed to plan {PlanHandle} with Maxio subscription {SubscriptionId} (already existed: {AlreadyExisted}).",
            user.Reference,
            product.Handle,
            createdSubscription.Id,
            alreadyExisted);

        return new SubscribeResult(MapSubscription(createdSubscription, customer.Id), alreadyExisted);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken = default)
    {
        await using var lease = await _lockProvider.AcquireAsync(user.Reference, cancellationToken);

        var customer = await _maxioClient.LookupCustomerByReferenceAsync(user.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        await SyncLocalAsync(user.Reference, customer.Id, subscriptions, cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .Select(s => MapSubscription(s, customer.Id))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.LookupCustomerByReferenceAsync(user.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var attributes = new MaxioCustomerAttributes
        {
            FirstName = user.FirstName,
            LastName = user.LastName,
            Email = user.Email,
            Reference = user.Reference
        };
        var uniquenessToken = DeterministicGuid($"customer:{user.Reference}");

        try
        {
            return await _maxioClient.CreateCustomerAsync(attributes, uniquenessToken, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(200, cancellationToken);
                }

                var raced = await _maxioClient.LookupCustomerByReferenceAsync(user.Reference, cancellationToken);
                if (raced is not null)
                {
                    return raced;
                }
            }

            if (ex.StatusCode == HttpStatusCode.Conflict)
            {
                return await _maxioClient.CreateCustomerAsync(attributes, Guid.NewGuid().ToString("D"), cancellationToken);
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> WaitForLiveSubscriptionAsync(int customerId, string productHandle, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(250, cancellationToken);
            }

            var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            var match = subscriptions.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase)
                && IsLiveOrPending(s));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private async Task SyncLocalAsync(
        string userReference,
        int customerId,
        IReadOnlyCollection<MaxioSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        if (subscriptions.Count == 0)
        {
            return;
        }

        var ids = subscriptions.Select(s => s.Id).Distinct().ToList();
        var rows = await _dbContext.UserSubscriptions
            .Where(s => ids.Contains(s.MaxioSubscriptionId))
            .ToListAsync(cancellationToken);

        foreach (var subscription in subscriptions)
        {
            var productHandle = subscription.Product?.Handle ?? string.Empty;
            var planName = subscription.Product?.Name ?? string.Empty;
            var state = subscription.State ?? "unknown";
            var nextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
            var row = rows.FirstOrDefault(r => r.MaxioSubscriptionId == subscription.Id);

            if (row is null)
            {
                row = new UserSubscription(
                    userReference,
                    customerId,
                    subscription.Id,
                    productHandle,
                    planName,
                    subscription.ProductPriceInCents,
                    state,
                    nextBillingAt,
                    subscription.CreatedAt ?? DateTimeOffset.UtcNow);
                _dbContext.UserSubscriptions.Add(row);
                rows.Add(row);
            }
            else
            {
                row.UpdateFromMaxio(
                    customerId,
                    productHandle,
                    planName,
                    subscription.ProductPriceInCents,
                    state,
                    nextBillingAt);
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool IsLiveOrPending(MaxioSubscription subscription)
    {
        return string.IsNullOrWhiteSpace(subscription.State) || !EndOfLifeStates.Contains(subscription.State);
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            ProductPricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            ProductPricePointName = product.ProductPricePointName,
            ProductPricePointHandle = product.ProductPricePointHandle
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, int customerId)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customerId,
            ProductHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents,
            Price = subscription.ProductPriceInCents / 100m,
            Currency = subscription.Currency,
            State = subscription.State ?? "unknown",
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CanceledAt = subscription.CanceledAt,
            BalanceInCents = subscription.BalanceInCents,
            ProductPricePointType = subscription.ProductPricePointType
        };
    }

    private static string DeterministicGuid(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }
}
