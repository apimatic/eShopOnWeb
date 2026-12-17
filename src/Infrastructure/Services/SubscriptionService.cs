using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);

    private readonly IMaxioBillingClient _maxio;
    private readonly CatalogContext _dbContext;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient maxio,
        CatalogContext dbContext,
        IOptions<MaxioOptions> options,
        IAppLogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _dbContext = dbContext;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxio.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name)
            .Select(p => new SubscriptionPlan
            {
                Id = p.Id,
                Handle = p.Handle!,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                TrialPriceInCents = p.TrialPriceInCents,
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialIntervalUnit,
                RequireCreditCard = p.RequireCreditCard,
                DefaultProductPricePointId = p.DefaultProductPricePointId,
                ProductPricePointId = p.ProductPricePointId,
                ProductPricePointName = p.ProductPricePointName
            })
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionValidationException("A valid user is required to subscribe.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionValidationException("planHandle is required.");
        }

        var products = await _maxio.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);
        var plan = products.FirstOrDefault(p =>
            p.ArchivedAt is null &&
            string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionValidationException($"Plan '{planHandle}' is not available.");
        }

        var userLock = UserLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userId, email, userName, cancellationToken);
            var subscriptionReference = BuildSubscriptionReference(userId, plan.Handle);

            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is null)
            {
                var customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                existing = customerSubscriptions.FirstOrDefault(s =>
                    string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(s.State, "canceled", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(s.State, "expired", StringComparison.OrdinalIgnoreCase));
            }

            var alreadyExisted = existing is not null;
            var subscription = existing ?? await _maxio.CreateSubscriptionAsync(
                new CreateMaxioSubscriptionRequest
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference,
                    PaymentCollectionMethod = "remittance"
                },
                cancellationToken);

            var summary = MapSubscription(subscription, plan, customer.Id, subscriptionReference);
            await UpsertLocalRecordAsync(userId, customer.Id, summary, cancellationToken);

            _logger.LogInformation(
                alreadyExisted
                    ? "Returned existing Maxio subscription {SubscriptionId} for user {UserId} and plan {PlanHandle}."
                    : "Created Maxio subscription {SubscriptionId} for user {UserId} and plan {PlanHandle}.",
                summary.Id,
                userId,
                plan.Handle);

            return new SubscribeResult(summary, alreadyExisted);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var customer = await _maxio.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(s => MapSubscription(s, null, customer.Id, string.Empty))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userId,
        string email,
        string userName,
        CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName, resolvedEmail) = BuildCustomerIdentity(userId, email, userName);

        try
        {
            return await _maxio.CreateCustomerAsync(
                new CreateMaxioCustomerRequest
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = resolvedEmail,
                    Reference = userId
                },
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
        {
            var racedCustomer = await _maxio.FindCustomerByReferenceAsync(userId, cancellationToken);
            if (racedCustomer is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private async Task UpsertLocalRecordAsync(
        string userId,
        long customerId,
        SubscriptionSummary summary,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var record = await _dbContext.SubscriptionRecords
            .FirstOrDefaultAsync(r => r.MaxioSubscriptionId == summary.Id, cancellationToken);

        if (record is null)
        {
            record = new SubscriptionRecord
            {
                UserId = userId,
                UserReference = userId,
                MaxioCustomerId = customerId,
                MaxioSubscriptionId = summary.Id,
                CreatedAt = now
            };
            _dbContext.SubscriptionRecords.Add(record);
        }

        record.MaxioCustomerId = customerId;
        record.SubscriptionReference = summary.Reference;
        record.PlanHandle = summary.PlanHandle;
        record.PlanName = summary.PlanName;
        record.PriceInCents = summary.PriceInCents;
        record.Interval = summary.Interval;
        record.IntervalUnit = summary.IntervalUnit;
        record.State = summary.State;
        record.NextBillingDate = summary.NextBillingDate;
        record.UpdatedAt = now;

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static SubscriptionSummary MapSubscription(
        MaxioSubscription subscription,
        MaxioProduct? fallbackPlan,
        long fallbackCustomerId,
        string fallbackReference)
    {
        var product = subscription.Product;
        var planHandle = product?.Handle ?? fallbackPlan?.Handle ?? string.Empty;
        var planName = product?.Name ?? fallbackPlan?.Name ?? planHandle;
        var priceInCents = subscription.ProductPriceInCents
            ?? product?.PriceInCents
            ?? fallbackPlan?.PriceInCents
            ?? 0;
        var interval = product?.Interval ?? fallbackPlan?.Interval ?? 0;
        var intervalUnit = product?.IntervalUnit ?? fallbackPlan?.IntervalUnit ?? string.Empty;

        return new SubscriptionSummary
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? fallbackReference,
            CustomerId = subscription.Customer?.Id ?? fallbackCustomerId,
            PlanHandle = planHandle,
            PlanName = planName,
            PriceInCents = priceInCents,
            Interval = interval,
            IntervalUnit = intervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        return $"eshop:{userId}:{planHandle}";
    }

    private static (string FirstName, string LastName, string Email) BuildCustomerIdentity(
        string userId,
        string email,
        string userName)
    {
        var resolvedEmail = !string.IsNullOrWhiteSpace(email)
            ? email.Trim()
            : !string.IsNullOrWhiteSpace(userName)
                ? userName.Trim()
                : $"{userId}@users.eshoponweb.local";

        if (!resolvedEmail.Contains('@'))
        {
            resolvedEmail = $"{resolvedEmail}@users.eshoponweb.local";
        }

        var localPart = resolvedEmail.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
        {
            return (parts[0], parts[1], resolvedEmail);
        }

        return parts.Length == 1 && !string.IsNullOrWhiteSpace(parts[0])
            ? (parts[0], "Customer", resolvedEmail)
            : ("eShop", "Customer", resolvedEmail);
    }
}
