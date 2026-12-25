using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit);

public sealed record SubscriptionDetails(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    string? Status,
    string? NextBillingDate,
    int? BillingInterval,
    string? BillingIntervalUnit);

public sealed class EnrollmentInProgressException : Exception
{
    public EnrollmentInProgressException() : base("A subscription enrollment for this plan is already in progress.")
    {
    }
}

public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException() : base("The selected plan is not available.")
    {
    }
}

public sealed class SubscriptionBillingService
{
    private static readonly TimeSpan PendingAttemptTimeout = TimeSpan.FromMinutes(5);
    private static readonly object EnrollmentLocksGate = new();
    private static readonly Dictionary<(string UserId, string ProductHandle), EnrollmentLockEntry> EnrollmentLocks = new();

    private readonly IMaxioApiClient _maxio;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly MaxioOptions _options;

    public SubscriptionBillingService(
        IMaxioApiClient maxio,
        AppIdentityDbContext identityDbContext,
        IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _identityDbContext = identityDbContext;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        EnsureFamilyConfigured();
        var products = await _maxio.GetProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken).ConfigureAwait(false);

        return products
            .Select(item => item.Product)
            .Where(product => product is not null &&
                              !string.IsNullOrWhiteSpace(product.Handle) &&
                              !string.IsNullOrWhiteSpace(product.Name) &&
                              string.IsNullOrEmpty(product.ArchivedAt) &&
                              !product.RequireCreditCard)
            .Select(product => new SubscriptionPlan(
                product!.Handle!,
                product.Name!,
                product.Description,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.GetCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        await ReconcilePendingEnrollmentsAsync(user.Id, customer.Id, subscriptions, cancellationToken).ConfigureAwait(false);
        return subscriptions.Select(ToDetails).ToArray();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(item => string.Equals(item.Handle, productHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var lockKey = (user.Id, plan.Handle);
        using var enrollmentLock = await AcquireEnrollmentLockAsync(lockKey, cancellationToken).ConfigureAwait(false);
        return await SubscribeUnderLockAsync(user, plan, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SubscriptionDetails> SubscribeUnderLockAsync(
        ApplicationUser user,
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(user.Id, plan.Handle);
        var enrollment = await _identityDbContext.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.UserId == user.Id && item.ProductHandle == plan.Handle, cancellationToken)
            .ConfigureAwait(false);

        if (enrollment?.SubscriptionId is int existingSubscriptionId)
        {
            var current = await _maxio.GetCustomerSubscriptionsAsync(enrollment.CustomerId, cancellationToken).ConfigureAwait(false);
            var existing = current.SingleOrDefault(item => item.Id == existingSubscriptionId);
            if (existing is not null)
            {
                return ToDetails(existing);
            }

            throw new SubscriptionConflictException("The saved subscription could not be found in Maxio. Contact support before trying again.");
        }

        var customer = enrollment is { CustomerId: > 0 }
            ? await _maxio.GetCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken).ConfigureAwait(false)
            : null;
        customer ??= await GetOrCreateCustomerAsync(user, cancellationToken).ConfigureAwait(false);

        var customerSubscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        var matchingSubscriptions = customerSubscriptions
            .Where(subscription => string.Equals(subscription.Reference, reference, StringComparison.Ordinal))
            .ToArray();

        if (matchingSubscriptions.Length > 1)
        {
            throw new SubscriptionConflictException("More than one Maxio subscription matches this enrollment. Contact support before trying again.");
        }

        if (matchingSubscriptions.Length == 1)
        {
            await SaveCompletedEnrollmentAsync(user.Id, plan.Handle, customer.Id, reference, matchingSubscriptions[0], cancellationToken)
                .ConfigureAwait(false);
            return ToDetails(matchingSubscriptions[0]);
        }

        enrollment = await ReserveEnrollmentAsync(user.Id, plan.Handle, customer.Id, reference, enrollment, cancellationToken)
            .ConfigureAwait(false);

        if (enrollment.SubscriptionId is int reservedSubscriptionId)
        {
            var reserved = customerSubscriptions.SingleOrDefault(item => item.Id == reservedSubscriptionId);
            if (reserved is not null)
            {
                return ToDetails(reserved);
            }

            throw new EnrollmentInProgressException();
        }

        MaxioSubscription created;
        try
        {
            created = await _maxio.CreateSubscriptionAsync(plan.Handle, customer.Id, reference, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode < 500)
        {
            // Maxio returned a final client error. Reconcile first because a response can still carry a created
            // subscription (for example, a post-authentication response) before releasing the reservation.
            var afterFailure = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
            var remotelyCreated = afterFailure.SingleOrDefault(item => string.Equals(item.Reference, reference, StringComparison.Ordinal));
            if (remotelyCreated is not null)
            {
                await CompleteEnrollmentAsync(enrollment, remotelyCreated, cancellationToken).ConfigureAwait(false);
                return ToDetails(remotelyCreated);
            }

            _identityDbContext.MaxioSubscriptionEnrollments.Remove(enrollment);
            await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }

        await CompleteEnrollmentAsync(enrollment, created, cancellationToken).ConfigureAwait(false);
        return ToDetails(created);
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var customer = await _maxio.GetCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionConflictException("The signed-in account has no email address for billing.");
        }

        var (firstName, lastName) = GetCustomerName(email);
        try
        {
            return await _maxio.CreateCustomerAsync(new MaxioCustomerAttributes
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // The OpenAPI contract defines customer references as unique. A concurrent create can therefore
            // be resolved by reading the winning customer by that same reference.
            customer = await _maxio.GetCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<MaxioSubscriptionEnrollment> ReserveEnrollmentAsync(
        string userId,
        string productHandle,
        int customerId,
        string reference,
        MaxioSubscriptionEnrollment? enrollment,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = userId,
                ProductHandle = productHandle,
                CustomerId = customerId,
                SubscriptionReference = reference,
                LastAttemptAt = now,
                Version = 0
            };
            _identityDbContext.MaxioSubscriptionEnrollments.Add(enrollment);
            try
            {
                await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return enrollment;
            }
            catch (DbUpdateException)
            {
                _identityDbContext.Entry(enrollment).State = EntityState.Detached;
                var winner = await _identityDbContext.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == productHandle, cancellationToken)
                    .ConfigureAwait(false);
                if (winner is null)
                {
                    throw new EnrollmentInProgressException();
                }

                if (winner.SubscriptionId is null && DateTimeOffset.UtcNow - winner.LastAttemptAt < PendingAttemptTimeout)
                {
                    throw new EnrollmentInProgressException();
                }

                enrollment = winner;
            }
        }

        if (enrollment.SubscriptionId is not null)
        {
            return enrollment;
        }

        if (DateTimeOffset.UtcNow - enrollment.LastAttemptAt < PendingAttemptTimeout)
        {
            throw new EnrollmentInProgressException();
        }

        enrollment.LastAttemptAt = now;
        enrollment.Version++;
        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return enrollment;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new EnrollmentInProgressException();
        }
    }

    private async Task SaveCompletedEnrollmentAsync(
        string userId,
        string productHandle,
        int customerId,
        string reference,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        var enrollment = await _identityDbContext.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == productHandle, cancellationToken)
            .ConfigureAwait(false);

        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = userId,
                ProductHandle = productHandle,
                CustomerId = customerId,
                SubscriptionReference = reference,
                LastAttemptAt = DateTimeOffset.UtcNow
            };
            _identityDbContext.MaxioSubscriptionEnrollments.Add(enrollment);
        }

        enrollment.CustomerId = customerId;
        enrollment.SubscriptionId = subscription.Id;
        enrollment.Version++;
        await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CompleteEnrollmentAsync(
        MaxioSubscriptionEnrollment enrollment,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        enrollment.SubscriptionId = subscription.Id;
        enrollment.Version++;
        await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconcilePendingEnrollmentsAsync(
        string userId,
        int customerId,
        IReadOnlyList<MaxioSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var pending = await _identityDbContext.MaxioSubscriptionEnrollments
            .Where(item => item.UserId == userId && item.CustomerId == customerId && item.SubscriptionId == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var enrollment in pending)
        {
            var match = subscriptions.SingleOrDefault(item => string.Equals(
                item.Reference,
                enrollment.SubscriptionReference,
                StringComparison.Ordinal));
            if (match is not null)
            {
                enrollment.SubscriptionId = match.Id;
                enrollment.Version++;
            }
        }

        if (pending.Any(item => item.SubscriptionId is not null))
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription)
    {
        return new SubscriptionDetails(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents,
            subscription.Currency,
            subscription.State,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit);
    }

    private void EnsureFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle must be configured to use subscription billing.");
        }
    }

    private static string CustomerReference(string userId) => $"eshop-customer:{userId}";

    private static string SubscriptionReference(string userId, string productHandle) => $"eshop-subscription:{userId}:{productHandle}";

    private static async Task<EnrollmentLockLease> AcquireEnrollmentLockAsync(
        (string UserId, string ProductHandle) key,
        CancellationToken cancellationToken)
    {
        EnrollmentLockEntry entry;
        lock (EnrollmentLocksGate)
        {
            if (!EnrollmentLocks.TryGetValue(key, out entry!))
            {
                entry = new EnrollmentLockEntry();
                EnrollmentLocks.Add(key, entry);
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new EnrollmentLockLease(key, entry);
        }
        catch
        {
            ReleaseLockReference(key, entry);
            throw;
        }
    }

    private static void ReleaseLockReference((string UserId, string ProductHandle) key, EnrollmentLockEntry entry)
    {
        lock (EnrollmentLocksGate)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                EnrollmentLocks.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class EnrollmentLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount;
    }

    private sealed class EnrollmentLockLease : IDisposable
    {
        private readonly (string UserId, string ProductHandle) _key;
        private EnrollmentLockEntry? _entry;

        public EnrollmentLockLease((string UserId, string ProductHandle) key, EnrollmentLockEntry entry)
        {
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry is null)
            {
                return;
            }

            entry.Semaphore.Release();
            ReleaseLockReference(_key, entry);
        }
    }

    private static (string FirstName, string LastName) GetCustomerName(string email)
    {
        var localPart = email.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        if (parts.Length == 1)
        {
            return (parts[0], "Shopper");
        }

        return (parts[0], string.Join(' ', parts.Skip(1)));
    }
}
