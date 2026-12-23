using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBillingService
{
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(1);
    private readonly IMaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionEnrollmentLock _enrollmentLock;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        SubscriptionEnrollmentLock enrollmentLock,
        IMemoryCache cache,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _userManager = userManager;
        _enrollmentLock = enrollmentLock;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await _cache.GetOrCreateAsync("maxio-subscription-plans", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PlanCacheDuration;
            return await _maxio.ListSubscriptionPlansAsync(cancellationToken);
        });

        return plans ?? Array.Empty<SubscriptionPlanResponse>();
    }

    public async Task<SubscriptionCreationResult> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        var selectedPlan = plans.FirstOrDefault(plan => string.Equals(plan.Handle, planHandle, StringComparison.Ordinal));
        if (selectedPlan is null)
        {
            throw new SubscriptionPlanNotAvailableException();
        }

        if (selectedPlan.RequiresPaymentMethod)
        {
            throw new SubscriptionPlanRequiresPaymentMethodException();
        }

        using var heldLock = await _enrollmentLock.AcquireAsync($"{userId}\0{selectedPlan.Handle}", cancellationToken);
        var reference = BuildSubscriptionReference(userId, selectedPlan.Handle);

        var existingSubscription = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (existingSubscription is not null)
        {
            await SaveEnrollmentAsync(userId, selectedPlan.Handle, reference, existingSubscription.Id, cancellationToken);
            return new SubscriptionCreationResult(ToResponse(existingSubscription), CreatedNow: false);
        }

        var existingEnrollment = await _identityDb.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(
                enrollment => enrollment.UserId == userId && enrollment.ProductHandle == selectedPlan.Handle,
                cancellationToken);

        if (existingEnrollment is not null)
        {
            if (existingEnrollment.MaxioSubscriptionId is int existingId)
            {
                var savedSubscription = await _maxio.GetSubscriptionAsync(existingId, cancellationToken);
                if (savedSubscription is not null)
                {
                    return new SubscriptionCreationResult(ToResponse(savedSubscription), CreatedNow: false);
                }
            }

            // A previous request may have reached Maxio without receiving its response. The
            // stable Maxio reference is checked above; do not issue a second POST while that
            // first result cannot be determined.
            throw new SubscriptionEnrollmentInProgressException();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionUserNotFoundException();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionUserEmailMissingException();
        }

        var reservation = new MaxioSubscriptionEnrollment
        {
            UserId = userId,
            ProductHandle = selectedPlan.Handle,
            MaxioSubscriptionReference = reference,
            CreatedAtUtc = DateTime.UtcNow
        };

        _identityDb.MaxioSubscriptionEnrollments.Add(reservation);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(reservation).State = EntityState.Detached;
            var concurrentReservation = await _identityDb.MaxioSubscriptionEnrollments
                .AsNoTracking()
                .AnyAsync(
                    enrollment => enrollment.UserId == userId && enrollment.ProductHandle == selectedPlan.Handle,
                    cancellationToken);
            if (!concurrentReservation)
            {
                throw;
            }

            _logger.LogInformation("A subscription enrollment reservation already exists for user {UserId} and plan {PlanHandle}.", userId, selectedPlan.Handle);
            throw new SubscriptionEnrollmentInProgressException();
        }

        MaxioCustomer customer;
        try
        {
            customer = await _maxio.GetOrCreateCustomerAsync(user, cancellationToken);
        }
        catch
        {
            await RemoveReservationAsync(reservation, CancellationToken.None);
            throw;
        }

        try
        {
            var subscription = await _maxio.CreateSubscriptionAsync(
                customer.Id,
                selectedPlan.Handle,
                reference,
                cancellationToken);

            await SaveEnrollmentAsync(userId, selectedPlan.Handle, reference, subscription.Id, cancellationToken);
            return new SubscriptionCreationResult(ToResponse(subscription), CreatedNow: true);
        }
        catch (MaxioApiException exception) when ((int)exception.StatusCode >= 400 && (int)exception.StatusCode < 500)
        {
            // A client error is a definitive rejection by Maxio, so this reservation can be
            // released and the shopper can correct the request or retry later.
            await RemoveReservationAsync(reservation, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Maxio subscription creation outcome is uncertain for user {UserId} and plan {PlanHandle}.", userId, selectedPlan.Handle);

            try
            {
                var reconciled = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (reconciled is not null)
                {
                    await SaveEnrollmentAsync(userId, selectedPlan.Handle, reference, reconciled.Id, cancellationToken);
                    return new SubscriptionCreationResult(ToResponse(reconciled), CreatedNow: true);
                }
            }
            catch (Exception lookupException)
            {
                _logger.LogWarning(lookupException, "Maxio subscription reference reconciliation failed for user {UserId} and plan {PlanHandle}.", userId, selectedPlan.Handle);
            }

            throw new SubscriptionOutcomeUnknownException();
        }
    }

    public async Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionResponse>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToResponse).ToArray();
    }

    private async Task SaveEnrollmentAsync(
        string userId,
        string planHandle,
        string reference,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var enrollment = await _identityDb.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == planHandle,
                cancellationToken);

        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = userId,
                ProductHandle = planHandle,
                MaxioSubscriptionReference = reference,
                CreatedAtUtc = DateTime.UtcNow
            };
            _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
        }

        enrollment.MaxioSubscriptionId = subscriptionId;
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            if (_identityDb.Entry(enrollment).State == EntityState.Added)
            {
                _identityDb.Entry(enrollment).State = EntityState.Detached;
            }

            var existing = await _identityDb.MaxioSubscriptionEnrollments
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.UserId == userId && item.ProductHandle == planHandle,
                    cancellationToken);
            if (existing?.MaxioSubscriptionId == subscriptionId && existing.MaxioSubscriptionReference == reference)
            {
                return;
            }

            throw;
        }
    }

    private async Task RemoveReservationAsync(MaxioSubscriptionEnrollment reservation, CancellationToken cancellationToken)
    {
        _identityDb.MaxioSubscriptionEnrollments.Remove(reservation);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\0{planHandle}"));
        return $"eshoponweb-{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    private static MySubscriptionResponse ToResponse(MaxioSubscription subscription)
    {
        return new MySubscriptionResponse(
            subscription.Id,
            subscription.ProductHandle,
            subscription.ProductName,
            subscription.ProductPriceInCents,
            subscription.Currency,
            subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.Reference);
    }
}

internal sealed class SubscriptionPlanNotAvailableException : Exception
{
    public SubscriptionPlanNotAvailableException() : base("The selected plan is not available.")
    {
    }
}

internal sealed class SubscriptionPlanRequiresPaymentMethodException : Exception
{
    public SubscriptionPlanRequiresPaymentMethodException() : base("This plan requires payment details that this API does not collect.")
    {
    }
}

internal sealed class SubscriptionUserNotFoundException : Exception
{
    public SubscriptionUserNotFoundException() : base("The authenticated eShopOnWeb user no longer exists.")
    {
    }
}

internal sealed class SubscriptionUserEmailMissingException : Exception
{
    public SubscriptionUserEmailMissingException() : base("The authenticated eShopOnWeb user does not have an email address.")
    {
    }
}
