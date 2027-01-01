using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionView> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken);

    Task<MySubscriptionsResponse> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan ReservationLease = TimeSpan.FromMinutes(2);

    private readonly IMaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly EnrollmentLockProvider _locks;

    public SubscriptionBillingService(
        IMaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        EnrollmentLockProvider locks)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _userManager = userManager;
        _locks = locks;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        var catalog = await _maxio.GetCatalogAsync(cancellationToken);
        var defaultHandle = catalog.Plans
            .OrderByDescending(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .Select(plan => plan.Handle)
            .FirstOrDefault();
        var plans = catalog.Plans.Select(plan => ToPlanResponse(plan, catalog.Currency, plan.Handle == defaultHandle)).ToArray();
        return new SubscriptionPlansResponse(catalog.Currency, plans);
    }

    public async Task<SubscriptionView> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken)
    {
        var shopper = await _userManager.FindByNameAsync(userName);
        if (shopper is null)
        {
            throw new ShopperNotFoundException();
        }

        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            throw new ShopperEmailRequiredException();
        }

        var catalog = await _maxio.GetCatalogAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(candidate => string.Equals(candidate.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new PlanNotFoundException();
        }

        await using var lease = await _locks.AcquireAsync(shopper.Id, plan.Handle, cancellationToken);
        var reservation = await GetOrCreateEnrollmentAsync(shopper.Id, plan.Handle, cancellationToken);
        var enrollment = reservation.Enrollment;
        var subscription = await ResolveOrCreateSubscriptionAsync(shopper, plan, enrollment, reservation.IsOwner, catalog.PaymentCollectionMethod, cancellationToken);
        return ToSubscriptionView(subscription, enrollment, plan, catalog.Currency);
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        var shopper = await _userManager.FindByNameAsync(userName);
        if (shopper is null)
        {
            throw new ShopperNotFoundException();
        }

        var catalog = await _maxio.GetCatalogAsync(cancellationToken);
        var enrollments = await _identityDb.SubscriptionEnrollments
            .AsNoTracking()
            .Where(enrollment => enrollment.UserId == shopper.Id)
            .OrderBy(enrollment => enrollment.ProductHandle)
            .ToListAsync(cancellationToken);

        var subscriptions = new System.Collections.Generic.List<SubscriptionView>();
        foreach (var enrollment in enrollments)
        {
            var maxioSubscription = await _maxio.FindSubscriptionByReferenceAsync(enrollment.MaxioReference, cancellationToken);
            if (maxioSubscription is null)
            {
                continue;
            }

            var plan = catalog.Plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, maxioSubscription.Product?.Handle ?? enrollment.ProductHandle, StringComparison.OrdinalIgnoreCase));
            subscriptions.Add(ToSubscriptionView(maxioSubscription, enrollment, plan, catalog.Currency));
        }

        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<(SubscriptionEnrollment Enrollment, bool IsOwner)> GetOrCreateEnrollmentAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        var enrollment = await FindEnrollmentAsync(userId, productHandle, cancellationToken);
        if (enrollment is not null)
        {
            return (enrollment, false);
        }

        var now = DateTime.UtcNow;
        var created = new SubscriptionEnrollment
        {
            UserId = userId,
            ProductHandle = productHandle,
            MaxioReference = CreateSubscriptionReference(userId, productHandle),
            Status = EnrollmentStatus.Pending,
            LeaseExpiresAtUtc = now.Add(ReservationLease)
        };

        _identityDb.SubscriptionEnrollments.Add(created);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return (created, true);
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(created).State = EntityState.Detached;
            enrollment = await FindEnrollmentAsync(userId, productHandle, cancellationToken);
            if (enrollment is null)
            {
                throw;
            }

            return (enrollment, false);
        }
    }

    private async Task<SubscriptionEnrollment?> FindEnrollmentAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        return await _identityDb.SubscriptionEnrollments
            .SingleOrDefaultAsync(enrollment => enrollment.UserId == userId && enrollment.ProductHandle == productHandle, cancellationToken);
    }

    private async Task<MaxioSubscription> ResolveOrCreateSubscriptionAsync(
        ApplicationUser shopper,
        MaxioPlan plan,
        SubscriptionEnrollment enrollment,
        bool isOwner,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindSubscriptionByReferenceAsync(enrollment.MaxioReference, cancellationToken);
        if (existing is not null)
        {
            await MarkCompleteAsync(enrollment, existing, cancellationToken);
            return existing;
        }

        if (!isOwner && enrollment.Status == EnrollmentStatus.Pending && enrollment.LeaseExpiresAtUtc > DateTime.UtcNow)
        {
            throw new SubscriptionEnrollmentInProgressException();
        }

        if (!isOwner)
        {
            await ClaimEnrollmentAsync(enrollment, cancellationToken);
        }

        var customerReference = $"eshop-user-{shopper.Id}";
        var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        MaxioSubscription created;
        try
        {
            created = await _maxio.CreateSubscriptionAsync(plan.Handle, customer.Id, enrollment.MaxioReference, paymentCollectionMethod, cancellationToken);
        }
        catch (Exception exception) when (IsReconcileableRemoteFailure(exception, cancellationToken))
        {
            // A transport failure can happen after Maxio has accepted the request. The reference lookup
            // reconciles that outcome before a later retry can attempt another create.
            var reconciled = await _maxio.FindSubscriptionByReferenceAsync(enrollment.MaxioReference, cancellationToken);
            if (reconciled is null)
            {
                throw;
            }

            created = reconciled;
        }

        await MarkCompleteAsync(enrollment, created, cancellationToken);
        return created;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser shopper, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(
                new MaxioCustomerCreate("eShopOnWeb", "Shopper", shopper.Email!, reference),
                cancellationToken);
        }
        catch (Exception exception) when (IsReconcileableRemoteFailure(exception, cancellationToken))
        {
            var reconciled = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (reconciled is null)
            {
                throw;
            }

            return reconciled;
        }
    }

    private async Task ClaimEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        var previousToken = enrollment.ConcurrencyToken;
        enrollment.ConcurrencyToken = Guid.NewGuid().ToString("N");
        enrollment.LeaseExpiresAtUtc = DateTime.UtcNow.Add(ReservationLease);
        enrollment.Status = EnrollmentStatus.Pending;

        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            enrollment.ConcurrencyToken = previousToken;
            throw new SubscriptionEnrollmentInProgressException();
        }
    }

    private async Task MarkCompleteAsync(SubscriptionEnrollment enrollment, MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        enrollment.Status = EnrollmentStatus.Complete;
        enrollment.MaxioSubscriptionId = subscription.Id;
        enrollment.LeaseExpiresAtUtc = DateTime.UtcNow;
        enrollment.ConcurrencyToken = Guid.NewGuid().ToString("N");
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private static string CreateSubscriptionReference(string userId, string productHandle)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\n{productHandle}"));
        return $"eshop-sub-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private static bool IsReconcileableRemoteFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is MaxioApiException ||
        exception is HttpRequestException ||
        (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static SubscriptionPlanResponse ToPlanResponse(MaxioPlan plan, string currency, bool isDefault)
    {
        return new SubscriptionPlanResponse(
            plan.Handle,
            plan.Name,
            plan.PriceInCents / 100m,
            currency,
            plan.Interval,
            plan.IntervalUnit,
            isDefault);
    }

    private static SubscriptionView ToSubscriptionView(
        MaxioSubscription subscription,
        SubscriptionEnrollment enrollment,
        MaxioPlan? plan,
        string currency)
    {
        var handle = subscription.Product?.Handle ?? plan?.Handle ?? enrollment.ProductHandle;
        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents ?? 0;
        var planName = plan?.Name ?? subscription.Product?.Name ?? handle;
        return new SubscriptionView(
            subscription.Id,
            planName,
            handle,
            priceInCents / 100m,
            currency,
            subscription.State,
            subscription.CurrentPeriodEndsAt);
    }
}

public sealed class EnrollmentLockProvider
{
    private readonly object _sync = new();
    private readonly System.Collections.Generic.Dictionary<string, LockEntry> _locks = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        var key = $"{userId}\n{productHandle}";
        LockEntry entry;
        lock (_sync)
        {
            if (!_locks.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                _locks.Add(key, entry);
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new SemaphoreLease(this, key, entry);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }
    }

    private void ReleaseReference(string key, LockEntry entry)
    {
        lock (_sync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                _locks.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int ReferenceCount { get; set; }
    }

    private sealed class SemaphoreLease : IAsyncDisposable
    {
        private readonly EnrollmentLockProvider _owner;
        private readonly string _key;
        private readonly LockEntry _entry;
        private int _disposed;

        public SemaphoreLease(EnrollmentLockProvider owner, string key, LockEntry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _entry.Semaphore.Release();
                _owner.ReleaseReference(_key, _entry);
            }

            return ValueTask.CompletedTask;
        }
    }
}

public sealed class ShopperNotFoundException : Exception { }
public sealed class ShopperEmailRequiredException : Exception { }
public sealed class PlanNotFoundException : Exception { }
public sealed class SubscriptionEnrollmentInProgressException : Exception { }
