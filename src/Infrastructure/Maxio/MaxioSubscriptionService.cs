using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "past_due",
        "pending",
        "assessing",
        "awaiting_signup"
    };

    private readonly IMaxioApiClient _api;
    private readonly SubscriptionDbContext _db;
    private readonly KeyedAsyncLock _lock;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioApiClient api,
        SubscriptionDbContext db,
        KeyedAsyncLock keyedLock,
        ILogger<MaxioSubscriptionService> logger)
    {
        _api = api;
        _db = db;
        _lock = keyedLock;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _api.ListFamilyProductsAsync(cancellationToken).ConfigureAwait(false);
        return products
            .Where(p => !p.ArchivedAt.HasValue && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
                RequiresPaymentMethod = p.RequireCreditCard ?? false,
                TrialPriceInCents = p.TrialPriceInCents,
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialIntervalUnit
            })
            .ToList();
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userIdentifier,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userIdentifier))
        {
            throw new ArgumentException("A user identifier is required.", nameof(userIdentifier));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var normalizedUser = NormalizeUserIdentifier(userIdentifier);
        var lockKey = $"subscribe:{normalizedUser}";

        using var _ = await _lock.AcquireAsync(lockKey, cancellationToken).ConfigureAwait(false);

        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customer = await EnsureCustomerAsync(normalizedUser, cancellationToken).ConfigureAwait(false);

        var existingSubscriptions = await _api
            .ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        var existing = FindLiveSubscriptionForPlan(existingSubscriptions, plan.Handle);
        if (existing is not null)
        {
            await RecordAsync(normalizedUser, plan.Handle, existing, cancellationToken).ConfigureAwait(false);
            return new SubscriptionEnrollmentResult(MapSubscription(existing, plan), created: false);
        }

        var baseReference = BuildSubscriptionReference(normalizedUser, plan.Handle);
        var subscriptionWithReference = await _api
            .FindSubscriptionByReferenceAsync(baseReference, cancellationToken)
            .ConfigureAwait(false);

        if (subscriptionWithReference is not null && IsLiveState(subscriptionWithReference.State))
        {
            await RecordAsync(normalizedUser, plan.Handle, subscriptionWithReference, cancellationToken).ConfigureAwait(false);
            return new SubscriptionEnrollmentResult(MapSubscription(subscriptionWithReference, plan), created: false);
        }

        var referenceInUse = subscriptionWithReference is not null ||
            existingSubscriptions.Any(s => string.Equals(s.Reference, baseReference, StringComparison.OrdinalIgnoreCase));

        var reference = referenceInUse
            ? BuildUniqueSubscriptionReference(normalizedUser, plan.Handle)
            : baseReference;

        var uniquenessToken = referenceInUse
            ? $"eshop-sub-{Guid.NewGuid():N}"
            : BuildSubscriptionUniquenessToken(normalizedUser, plan.Handle);

        MaxioSubscription created;
        try
        {
            created = await _api.CreateSubscriptionAsync(
                new MaxioCreateSubscriptionEnvelope
                {
                    Subscription = new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = reference,
                        PaymentCollectionMethod = plan.RequiresPaymentMethod ? null : "remittance"
                    },
                    UniquenessToken = uniquenessToken
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 409)
        {
            var afterConflict = await _api
                .ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
                .ConfigureAwait(false);
            var recovered = FindLiveSubscriptionForPlan(afterConflict, plan.Handle);
            if (recovered is not null)
            {
                await RecordAsync(normalizedUser, plan.Handle, recovered, cancellationToken).ConfigureAwait(false);
                return new SubscriptionEnrollmentResult(MapSubscription(recovered, plan), created: false);
            }

            created = await _api.CreateSubscriptionAsync(
                new MaxioCreateSubscriptionEnvelope
                {
                    Subscription = new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = BuildUniqueSubscriptionReference(normalizedUser, plan.Handle),
                        PaymentCollectionMethod = plan.RequiresPaymentMethod ? null : "remittance"
                    },
                    UniquenessToken = $"eshop-sub-{Guid.NewGuid():N}"
                },
                cancellationToken).ConfigureAwait(false);
        }

        await RecordAsync(normalizedUser, plan.Handle, created, cancellationToken).ConfigureAwait(false);
        return new SubscriptionEnrollmentResult(MapSubscription(created, plan), created: true);
    }

    public async Task<IReadOnlyList<UserSubscription>> GetUserSubscriptionsAsync(
        string userIdentifier,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userIdentifier))
        {
            return Array.Empty<UserSubscription>();
        }

        var normalizedUser = NormalizeUserIdentifier(userIdentifier);
        var reference = BuildCustomerReference(normalizedUser);
        var customer = await _api.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await _api
            .ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(s => MapSubscription(s, null))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string normalizedUser, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(normalizedUser);
        var existing = await _api.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var localPart = normalizedUser.Split('@')[0];
        var firstName = SanitizeName(localPart, "Customer");
        var email = normalizedUser.Contains('@') ? normalizedUser : $"{normalizedUser}@eshoponweb.local";

        try
        {
            return await _api.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = firstName,
                    LastName = "Customer",
                    Email = email,
                    Reference = reference,
                    Organization = "eShopOnWeb"
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
        {
            var recovered = await _api.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (recovered is not null)
            {
                return recovered;
            }

            throw;
        }
    }

    private async Task RecordAsync(
        string normalizedUser,
        string planHandle,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        try
        {
            var record = await _db.UserSubscriptions
                .FirstOrDefaultAsync(
                    r => r.UserIdentifier == normalizedUser && r.MaxioSubscriptionId == subscription.Id,
                    cancellationToken)
                .ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            if (record is null)
            {
                _db.UserSubscriptions.Add(new UserSubscriptionRecord
                {
                    UserIdentifier = normalizedUser,
                    MaxioCustomerId = subscription.Customer?.Id ?? 0,
                    MaxioSubscriptionId = subscription.Id,
                    PlanHandle = planHandle,
                    State = subscription.State ?? string.Empty,
                    MaxioReference = subscription.Reference,
                    CreatedAt = subscription.CreatedAt ?? now,
                    UpdatedAt = now
                });
            }
            else
            {
                record.State = subscription.State ?? string.Empty;
                record.PlanHandle = planHandle;
                record.MaxioReference = subscription.Reference;
                record.UpdatedAt = now;
            }

            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to persist local subscription mapping for Maxio subscription {SubscriptionId}.", subscription.Id);
            _db.ChangeTracker.Clear();
        }
    }

    private static MaxioSubscription? FindLiveSubscriptionForPlan(IEnumerable<MaxioSubscription> subscriptions, string planHandle)
    {
        return subscriptions.FirstOrDefault(s =>
            IsLiveState(s.State) &&
            string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLiveState(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && LiveStates.Contains(state);
    }

    private static UserSubscription MapSubscription(MaxioSubscription subscription, SubscriptionPlan? plan)
    {
        var planHandle = subscription.Product?.Handle ?? plan?.Handle ?? string.Empty;
        var planName = subscription.Product?.Name ?? plan?.Name ?? planHandle;
        var priceInCents = subscription.ProductPriceInCents
            ?? subscription.Product?.PriceInCents
            ?? plan?.PriceInCents
            ?? 0;

        return new UserSubscription
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanHandle = planHandle,
            PlanName = planName,
            PriceInCents = priceInCents,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            Reference = subscription.Reference,
            CreatedAt = subscription.CreatedAt,
            IsActive = IsLiveState(subscription.State)
        };
    }

    private static string NormalizeUserIdentifier(string userIdentifier)
    {
        return userIdentifier.Trim().ToLowerInvariant();
    }

    private static string BuildCustomerReference(string normalizedUser)
    {
        return $"eshop-customer-{Sha256Hex(normalizedUser)}";
    }

    private static string BuildSubscriptionReference(string normalizedUser, string planHandle)
    {
        var key = normalizedUser + ":" + planHandle.ToLowerInvariant();
        return $"eshop-subscription-{Sha256Hex(key)}";
    }

    private static string BuildUniqueSubscriptionReference(string normalizedUser, string planHandle)
    {
        var key = normalizedUser + ":" + planHandle.ToLowerInvariant() + ":" + Guid.NewGuid().ToString("N");
        return $"eshop-subscription-{Sha256Hex(key)}";
    }

    private static string BuildSubscriptionUniquenessToken(string normalizedUser, string planHandle)
    {
        var key = normalizedUser + ":" + planHandle.ToLowerInvariant();
        return $"eshop-sub-{Sha256Hex(key)}";
    }

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string SanitizeName(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
        {
            return fallback;
        }

        return cleaned.Length > 50 ? cleaned[..50] : cleaned;
    }
}

