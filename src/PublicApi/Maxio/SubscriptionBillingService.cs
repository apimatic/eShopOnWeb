using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionBillingService
{
    private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(2);

    private readonly MaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _dbContext;
    private readonly SubscriptionEnrollmentLocks _locks;

    public SubscriptionBillingService(
        MaxioBillingClient maxio,
        AppIdentityDbContext dbContext,
        SubscriptionEnrollmentLocks locks)
    {
        _maxio = maxio;
        _dbContext = dbContext;
        _locks = locks;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var (plans, _) = await LoadCatalogAsync(cancellationToken);
        return plans;
    }

    private async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, MaxioSite Site)> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var productsTask = _maxio.GetFamilyProductsAsync(cancellationToken);
        var siteTask = _maxio.GetSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);
        var site = siteTask.Result;

        var plans = productsTask.Result
            .Where(product =>
                !string.IsNullOrWhiteSpace(product.Handle) &&
                !string.IsNullOrWhiteSpace(product.Name) &&
                product.ArchivedAt is null &&
                !product.RequireCreditCard)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name!,
                product.Description,
                product.PriceInCents,
                site.Currency ?? throw new InvalidOperationException("Maxio did not return the site's currency."),
                product.Interval,
                product.IntervalUnit))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return (plans, site);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        ApplicationUser user,
        string planHandle,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var (plans, site) = await LoadCatalogAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var gate = _locks.For(user.Id, plan.Handle);
        await gate.WaitAsync(cancellationToken);
        try
        {
            // This flow does not collect a card. Use the site's non-automatic collection option so signup does not attempt a card charge.
            var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            return await SubscribeUnderLockAsync(user, plan, firstName, lastName, paymentCollectionMethod, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var enrollments = await _dbContext.MaxioSubscriptionEnrollments
            .AsNoTracking()
            .Where(enrollment => enrollment.UserId == user.Id)
            .OrderBy(enrollment => enrollment.CreatedAt)
            .ToListAsync(cancellationToken);

        if (enrollments.Count == 0)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var currency = site.Currency ?? throw new InvalidOperationException("Maxio did not return the site's currency.");
        var subscriptions = new List<SubscriptionDto>(enrollments.Count);

        foreach (var enrollment in enrollments)
        {
            var subscription = enrollment.SubscriptionId is int id
                ? await _maxio.GetSubscriptionAsync(id, cancellationToken)
                : null;

            subscription ??= await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (subscription is null)
            {
                continue;
            }

            EnsureSubscriptionBelongsToUser(subscription, enrollment);
            if (enrollment.SubscriptionId != subscription.Id)
            {
                var tracked = await _dbContext.MaxioSubscriptionEnrollments
                    .SingleAsync(item => item.Id == enrollment.Id, cancellationToken);
                tracked.SubscriptionId = subscription.Id;
                tracked.CustomerId = subscription.Customer?.Id ?? tracked.CustomerId;
                tracked.Status = MaxioEnrollmentStatus.Complete;
                tracked.LeaseExpiresAt = null;
                await SaveEnrollmentAsync(tracked, cancellationToken);
            }

            subscriptions.Add(ToSubscriptionDto(subscription, enrollment.PlanHandle, currency));
        }

        return subscriptions;
    }

    private async Task<SubscriptionEnrollmentResult> SubscribeUnderLockAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        string firstName,
        string lastName,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var subscriptionReference = MakeSubscriptionReference(user.Id, plan.Handle);
        var enrollment = await _dbContext.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.UserId == user.Id && item.PlanHandle == plan.Handle, cancellationToken);
        var ownsLease = false;

        if (enrollment is null)
        {
            var now = DateTimeOffset.UtcNow;
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = user.Id,
                PlanHandle = plan.Handle,
                SubscriptionReference = subscriptionReference,
                Status = MaxioEnrollmentStatus.Provisioning,
                LeaseExpiresAt = now.Add(ProcessingLease),
                Version = 1,
                CreatedAt = now,
                UpdatedAt = now
            };

            _dbContext.MaxioSubscriptionEnrollments.Add(enrollment);
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
                ownsLease = true;
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _dbContext.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(item => item.UserId == user.Id && item.PlanHandle == plan.Handle, cancellationToken);
                if (enrollment is null)
                {
                    throw;
                }
            }
        }

        if (enrollment.SubscriptionId is int knownSubscriptionId)
        {
            var knownSubscription = await _maxio.GetSubscriptionAsync(knownSubscriptionId, cancellationToken);
            if (knownSubscription is not null)
            {
                EnsureSubscriptionBelongsToUser(knownSubscription, enrollment);
                return new SubscriptionEnrollmentResult(
                    ToSubscriptionDto(knownSubscription, plan.Handle, plan.Currency),
                    InProgress: false,
                    Created: false);
            }

            enrollment.SubscriptionId = null;
            enrollment.SubscriptionCreateStartedAt = null;
            enrollment.Status = MaxioEnrollmentStatus.Provisioning;
            ownsLease = false;
        }

        if (!ownsLease && enrollment.Status == MaxioEnrollmentStatus.NeedsReconciliation)
        {
            var reconciled = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (reconciled is not null)
            {
                EnsureSubscriptionBelongsToUser(reconciled, enrollment);
                await CompleteEnrollmentAsync(enrollment, reconciled, cancellationToken);
                return new SubscriptionEnrollmentResult(ToSubscriptionDto(reconciled, plan.Handle, plan.Currency), false, false);
            }

            return new SubscriptionEnrollmentResult(null, InProgress: true, Created: false);
        }

        if (!ownsLease && enrollment.LeaseExpiresAt > DateTimeOffset.UtcNow)
        {
            var inFlight = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (inFlight is not null)
            {
                EnsureSubscriptionBelongsToUser(inFlight, enrollment);
                await CompleteEnrollmentAsync(enrollment, inFlight, cancellationToken);
                return new SubscriptionEnrollmentResult(ToSubscriptionDto(inFlight, plan.Handle, plan.Currency), false, false);
            }

            return new SubscriptionEnrollmentResult(null, InProgress: true, Created: false);
        }

        if (!ownsLease)
        {
            ownsLease = await TryClaimLeaseAsync(enrollment, cancellationToken);
            if (!ownsLease)
            {
                return new SubscriptionEnrollmentResult(null, InProgress: true, Created: false);
            }
        }

        try
        {
            var foundByReference = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (foundByReference is not null)
            {
                EnsureSubscriptionBelongsToUser(foundByReference, enrollment);
                await CompleteEnrollmentAsync(enrollment, foundByReference, cancellationToken);
                return new SubscriptionEnrollmentResult(ToSubscriptionDto(foundByReference, plan.Handle, plan.Currency), false, false);
            }

            if (enrollment.SubscriptionCreateStartedAt is not null)
            {
                enrollment.Status = MaxioEnrollmentStatus.NeedsReconciliation;
                enrollment.LeaseExpiresAt = null;
                await SaveEnrollmentAsync(enrollment, cancellationToken);
                return new SubscriptionEnrollmentResult(null, InProgress: true, Created: false);
            }

            var customer = await GetOrCreateCustomerAsync(user, firstName, lastName, cancellationToken);
            enrollment.CustomerId = customer.Id;
            enrollment.SubscriptionCreateStartedAt = DateTimeOffset.UtcNow;
            await SaveEnrollmentAsync(enrollment, cancellationToken);

            MaxioSubscription createdSubscription;
            try
            {
                createdSubscription = await _maxio.CreateSubscriptionAsync(
                    plan.Handle,
                    customer.Id,
                    enrollment.SubscriptionReference,
                    paymentCollectionMethod,
                    cancellationToken);
            }
            catch (MaxioApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
            {
                enrollment.SubscriptionCreateStartedAt = null;
                enrollment.LeaseExpiresAt = null;
                enrollment.Status = MaxioEnrollmentStatus.Provisioning;
                await SaveEnrollmentAsync(enrollment, cancellationToken);
                throw;
            }
            catch
            {
                enrollment.Status = MaxioEnrollmentStatus.NeedsReconciliation;
                enrollment.LeaseExpiresAt = null;
                await SaveEnrollmentAsync(enrollment, cancellationToken);
                throw;
            }

            EnsureSubscriptionBelongsToUser(createdSubscription, enrollment);
            await CompleteEnrollmentAsync(enrollment, createdSubscription, cancellationToken);
            return new SubscriptionEnrollmentResult(ToSubscriptionDto(createdSubscription, plan.Handle, plan.Currency), false, true);
        }
        catch
        {
            if (enrollment.SubscriptionCreateStartedAt is null && enrollment.LeaseExpiresAt is not null)
            {
                enrollment.LeaseExpiresAt = null;
                await SaveEnrollmentAsync(enrollment, cancellationToken);
            }

            throw;
        }
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(
        ApplicationUser user,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(user.Id, firstName, lastName, user.Email ?? throw new InvalidOperationException("The authenticated account has no email address."), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<bool> TryClaimLeaseAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var originalVersion = enrollment.Version;
        enrollment.Version++;
        enrollment.LeaseExpiresAt = now.Add(ProcessingLease);
        enrollment.Status = MaxioEnrollmentStatus.Provisioning;
        enrollment.UpdatedAt = now;

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
        catch
        {
            enrollment.Version = originalVersion;
            throw;
        }
    }

    private async Task CompleteEnrollmentAsync(
        MaxioSubscriptionEnrollment enrollment,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        enrollment.SubscriptionId = subscription.Id;
        enrollment.CustomerId = subscription.Customer?.Id ?? enrollment.CustomerId;
        enrollment.Status = MaxioEnrollmentStatus.Complete;
        enrollment.LeaseExpiresAt = null;
        await SaveEnrollmentAsync(enrollment, cancellationToken);
    }

    private async Task SaveEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        enrollment.Version++;
        enrollment.UpdatedAt = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static void EnsureSubscriptionBelongsToUser(
        MaxioSubscription subscription,
        MaxioSubscriptionEnrollment enrollment)
    {
        if (subscription.Customer?.Reference is string customerReference &&
            !string.Equals(customerReference, enrollment.UserId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Maxio returned a subscription belonging to a different customer reference.");
        }

        if (subscription.Product?.Handle is string productHandle &&
            !string.Equals(productHandle, enrollment.PlanHandle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Maxio returned a subscription for a different product handle.");
        }
    }

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription, string planHandle, string currency)
    {
        return new SubscriptionDto(
            subscription.Id,
            planHandle,
            subscription.Product?.Name ?? planHandle,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static string MakeSubscriptionReference(string userId, string planHandle)
    {
        var material = Encoding.UTF8.GetBytes($"{userId}\n{planHandle}");
        return "eshop-" + Convert.ToHexString(SHA256.HashData(material)).ToLowerInvariant();
    }
}
