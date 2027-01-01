using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionPlanNotFoundException : Exception
{
}

public sealed class SubscriptionEnrollmentInProgressException : Exception
{
}

public sealed class SubscriptionEnrollmentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnrollmentLocks = new();

    private readonly MaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityContext;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionEnrollmentService(
        MaxioBillingClient maxio,
        AppIdentityDbContext identityContext,
        UserManager<ApplicationUser> userManager)
    {
        _maxio = maxio;
        _identityContext = identityContext;
        _userManager = userManager;
    }

    public async Task<SubscriptionPlanDto[]> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plans = (await _maxio.GetPlansAsync(cancellationToken))
            .Where(plan => !plan.RequireCreditCard)
            .ToArray();
        var defaultPlan = SelectDefaultPlan(plans);
        return plans
            .Where(plan => !string.IsNullOrWhiteSpace(plan.Handle))
            .Select(plan => ToPlanDto(plan, string.Equals(plan.Handle, defaultPlan?.Handle, StringComparison.Ordinal)))
            .ToArray();
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        ApplicationUser user,
        string? productHandle,
        CancellationToken cancellationToken)
    {
        var availablePlans = (await _maxio.GetPlansAsync(cancellationToken))
            .Where(candidate => !candidate.RequireCreditCard)
            .ToArray();
        var plan = string.IsNullOrWhiteSpace(productHandle)
            ? SelectDefaultPlan(availablePlans)
            : availablePlans.SingleOrDefault(candidate => string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }
        productHandle = plan.Handle!;

        var reference = CreateSubscriptionReference(user.Id, productHandle);
        var lockKey = $"{user.Id}:{productHandle}";
        var enrollmentLock = EnrollmentLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await enrollmentLock.WaitAsync(cancellationToken);
        try
        {
            var enrollment = await _identityContext.MaxioSubscriptionEnrollments
                .SingleOrDefaultAsync(row => row.UserId == user.Id && row.ProductHandle == productHandle, cancellationToken);

            if (enrollment?.MaxioSubscriptionId is int existingId)
            {
                return ToSubscriptionDto(await _maxio.GetSubscriptionAsync(existingId, cancellationToken), plan);
            }

            if (enrollment is not null)
            {
                var reconciled = await _maxio.FindSubscriptionAsync(enrollment.SubscriptionReference, cancellationToken);
                if (reconciled is not null)
                {
                    enrollment.MaxioSubscriptionId = reconciled.Id;
                    enrollment.UpdatedAtUtc = DateTime.UtcNow;
                    await _identityContext.SaveChangesAsync(cancellationToken);
                    return ToSubscriptionDto(reconciled, plan);
                }

                // A previous request may have reached Maxio even if its response was lost.
                // Keep the reservation until Maxio can confirm the outcome.
                throw new SubscriptionEnrollmentInProgressException();
            }

            var existingRemoteSubscription = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (existingRemoteSubscription is not null)
            {
                enrollment = NewEnrollment(user.Id, productHandle, reference, existingRemoteSubscription.Id);
                _identityContext.MaxioSubscriptionEnrollments.Add(enrollment);
                await _identityContext.SaveChangesAsync(cancellationToken);
                return ToSubscriptionDto(existingRemoteSubscription, plan);
            }

            enrollment = NewEnrollment(user.Id, productHandle, reference, null);
            _identityContext.MaxioSubscriptionEnrollments.Add(enrollment);
            try
            {
                await _identityContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _identityContext.Entry(enrollment).State = EntityState.Detached;
                var racedEnrollment = await _identityContext.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(row => row.UserId == user.Id && row.ProductHandle == productHandle, cancellationToken);
                if (racedEnrollment?.MaxioSubscriptionId is int racedId)
                {
                    return ToSubscriptionDto(await _maxio.GetSubscriptionAsync(racedId, cancellationToken), plan);
                }

                var racedSubscription = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
                if (racedSubscription is not null && racedEnrollment is not null)
                {
                    racedEnrollment.MaxioSubscriptionId = racedSubscription.Id;
                    racedEnrollment.UpdatedAtUtc = DateTime.UtcNow;
                    await _identityContext.SaveChangesAsync(cancellationToken);
                    return ToSubscriptionDto(racedSubscription, plan);
                }

                throw new SubscriptionEnrollmentInProgressException();
            }

            try
            {
                var customer = await EnsureCustomerAsync(user, cancellationToken);
                var site = await _maxio.GetSiteAsync(cancellationToken);
                var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
                var created = await _maxio.CreateSubscriptionAsync(
                    plan.Handle!, customer.Id, reference, collectionMethod, cancellationToken);
                enrollment.MaxioSubscriptionId = created.Id;
                enrollment.UpdatedAtUtc = DateTime.UtcNow;
                await _identityContext.SaveChangesAsync(cancellationToken);
                return ToSubscriptionDto(created, plan);
            }
            catch (MaxioApiException exception)
            {
                var reconciled = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
                if (reconciled is not null)
                {
                    enrollment.MaxioSubscriptionId = reconciled.Id;
                    enrollment.UpdatedAtUtc = DateTime.UtcNow;
                    await _identityContext.SaveChangesAsync(cancellationToken);
                    return ToSubscriptionDto(reconciled, plan);
                }

                if ((int)exception.StatusCode < 500 && exception.StatusCode != HttpStatusCode.RequestTimeout)
                {
                    _identityContext.MaxioSubscriptionEnrollments.Remove(enrollment);
                    await _identityContext.SaveChangesAsync(cancellationToken);
                }

                throw;
            }
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<SubscriptionDto[]> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CreateCustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToSubscriptionDto(subscription, null)).ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CreateCustomerReference(user.Id);
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The authenticated eShop user has no email address.");
        }

        // eShopOnWeb's current user profile has no first/last-name fields. Maxio requires
        // both values, so the username is used as the first name and the app name as surname.
        var firstName = string.IsNullOrWhiteSpace(user.UserName) ? "eShopOnWeb" : user.UserName;
        if (firstName.Length > 100)
        {
            firstName = firstName[..100];
        }

        try
        {
            return await _maxio.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = "eShopOnWeb",
                Email = email,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // Maxio enforces customer-reference uniqueness; a concurrent create can be
            // recovered by looking up that same reference after the response.
            customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private static MaxioSubscriptionEnrollment NewEnrollment(string userId, string handle, string reference, int? subscriptionId)
    {
        var now = DateTime.UtcNow;
        return new MaxioSubscriptionEnrollment
        {
            UserId = userId,
            ProductHandle = handle,
            SubscriptionReference = reference,
            MaxioSubscriptionId = subscriptionId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product, bool isDefault) => new(
        product.Handle!,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit,
        product.RequireCreditCard,
        isDefault);

    private static MaxioProduct? SelectDefaultPlan(System.Collections.Generic.IReadOnlyList<MaxioProduct> plans)
    {
        var noCardPlans = plans.Where(plan => !plan.RequireCreditCard && !string.IsNullOrWhiteSpace(plan.Handle)).ToArray();
        return noCardPlans.OrderByDescending(plan => plan.PriceInCents).FirstOrDefault();
    }

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription, MaxioProduct? fallbackProduct) => new(
        subscription.Id,
        subscription.Product?.Handle ?? fallbackProduct?.Handle ?? string.Empty,
        subscription.Product?.Name ?? fallbackProduct?.Name ?? string.Empty,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? fallbackProduct?.PriceInCents ?? 0,
        subscription.Product?.Interval ?? fallbackProduct?.Interval,
        subscription.Product?.IntervalUnit ?? fallbackProduct?.IntervalUnit,
        subscription.State,
        subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt);

    private static string CreateCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string CreateSubscriptionReference(string userId, string productHandle)
    {
        var input = Encoding.UTF8.GetBytes($"{userId}:{productHandle}");
        return $"eshop-sub-{Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant()}";
    }
}
