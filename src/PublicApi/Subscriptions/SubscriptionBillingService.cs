using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanListResponse> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionEnrollmentResult> SubscribeAsync(string userId, string? productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetailsResponse>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan EnrollmentLease = TimeSpan.FromMinutes(2);

    private readonly IMaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionKeyedLock _keyedLock;
    private readonly MaxioOptions _options;

    public SubscriptionBillingService(
        IMaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        SubscriptionKeyedLock keyedLock,
        IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _userManager = userManager;
        _keyedLock = keyedLock;
        _options = options.Value;
    }

    public async Task<SubscriptionPlanListResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        var products = (await _maxio.GetPlansAsync(cancellationToken))
            .OrderByDescending(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .ToArray();

        var plans = products.Select((product, index) => new SubscriptionPlanResponse
        {
            Handle = product.Handle!,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Currency = currency,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            IsDefault = index == 0
        }).ToArray();

        return new SubscriptionPlanListResponse(currency, plans);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userId,
        string? productHandle,
        CancellationToken cancellationToken)
    {
        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        var plans = await _maxio.GetPlansAsync(cancellationToken);
        var selectedPlan = string.IsNullOrWhiteSpace(productHandle)
            ? plans.OrderByDescending(product => product.PriceInCents)
                .ThenBy(product => product.Handle, StringComparer.Ordinal)
                .FirstOrDefault()
            : plans.FirstOrDefault(product => string.Equals(product.Handle, productHandle, StringComparison.Ordinal));

        if (selectedPlan?.Handle is null)
        {
            throw new InvalidSubscriptionPlanException();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new UnauthorizedAccessException("The authenticated account no longer exists.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionAccountException();
        }

        var customer = await _maxio.EnsureCustomerAsync(user, cancellationToken);
        var reference = CreateSubscriptionReference(userId, selectedPlan.Handle);
        var lockKey = $"{userId}\0{selectedPlan.Handle}";

        using var lease = await _keyedLock.AcquireAsync(lockKey, cancellationToken);
        var enrollment = await ReserveEnrollmentAsync(userId, selectedPlan.Handle, reference, cancellationToken);

        try
        {
            var existing = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                await MarkEnrollmentCompleteAsync(enrollment, existing.Id, cancellationToken);
                return new SubscriptionEnrollmentResult(ToDetails(existing, selectedPlan, currency), IsNew: false);
            }

            var created = await _maxio.CreateSubscriptionAsync(customer.Id, selectedPlan.Handle, reference, cancellationToken);
            await MarkEnrollmentCompleteAsync(enrollment, created.Id, cancellationToken);
            return new SubscriptionEnrollmentResult(ToDetails(created, selectedPlan, currency), IsNew: true);
        }
        catch (Exception exception) when (CanRecoverCreate(exception, cancellationToken))
        {
            // A response can be lost after Maxio has committed the subscription. Resolve
            // by the stable reference before allowing any subsequent attempt to create.
            var recovered = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                await MarkEnrollmentCompleteAsync(enrollment, recovered.Id, cancellationToken);
                return new SubscriptionEnrollmentResult(ToDetails(recovered, selectedPlan, currency), IsNew: false);
            }

            if (IsDefiniteCreateFailure(exception))
            {
                await ReleaseEnrollmentAsync(enrollment, cancellationToken);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetailsResponse>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        var customer = await _maxio.FindCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetailsResponse>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Where(subscription => string.Equals(
                subscription.Product?.ProductFamily?.Handle,
                _options.ProductFamilyHandle,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(subscription => ToDetails(subscription, fallbackProduct: null, currency))
            .ToArray();
    }

    private async Task<MaxioSubscriptionEnrollment> ReserveEnrollmentAsync(
        string userId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var enrollment = await _identityDb.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(entry => entry.UserId == userId && entry.ProductHandle == productHandle, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = userId,
                ProductHandle = productHandle,
                SubscriptionReference = reference,
                LeaseExpiresAt = now.Add(EnrollmentLease)
            };
            _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);

            try
            {
                await _identityDb.SaveChangesAsync(cancellationToken);
                return enrollment;
            }
            catch (DbUpdateException)
            {
                _identityDb.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _identityDb.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(entry => entry.UserId == userId && entry.ProductHandle == productHandle, cancellationToken);
                if (enrollment is null)
                {
                    throw;
                }
            }
        }

        if (enrollment.LeaseExpiresAt > now)
        {
            throw new SubscriptionEnrollmentInProgressException();
        }

        enrollment.LeaseExpiresAt = now.Add(EnrollmentLease);
        enrollment.ConcurrencyStamp = Guid.NewGuid().ToString();
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SubscriptionEnrollmentInProgressException();
        }

        return enrollment;
    }

    private async Task MarkEnrollmentCompleteAsync(
        MaxioSubscriptionEnrollment enrollment,
        int maxioSubscriptionId,
        CancellationToken cancellationToken)
    {
        enrollment.MaxioSubscriptionId = maxioSubscriptionId;
        enrollment.LeaseExpiresAt = DateTimeOffset.UtcNow;
        enrollment.ConcurrencyStamp = Guid.NewGuid().ToString();
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        enrollment.LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        enrollment.ConcurrencyStamp = Guid.NewGuid().ToString();
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private static bool CanRecoverCreate(Exception exception, CancellationToken cancellationToken) =>
        exception is MaxioApiException or HttpRequestException ||
        (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static bool IsDefiniteCreateFailure(Exception exception) =>
        exception is MaxioApiException apiException &&
        (int)apiException.StatusCode is >= 400 and < 500 &&
        apiException.StatusCode is not HttpStatusCode.RequestTimeout and
            not HttpStatusCode.Conflict and
            not HttpStatusCode.TooManyRequests;

    private string CreateSubscriptionReference(string userId, string productHandle)
    {
        var identity = Encoding.UTF8.GetBytes($"{userId}\n{productHandle}");
        var hash = Convert.ToHexString(SHA256.HashData(identity)).ToLowerInvariant();
        return $"eshop-sub-{hash}";
    }

    private SubscriptionDetailsResponse ToDetails(MaxioSubscription subscription, MaxioProduct? fallbackProduct, string? currency = null)
    {
        var product = subscription.Product ?? fallbackProduct;
        return new SubscriptionDetailsResponse
        {
            SubscriptionId = subscription.Id,
            ProductHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Currency = currency,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            State = subscription.State,
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt
        };
    }
}

public sealed class SubscriptionKeyedLock
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new Lease(this, key, entry);
        }
        catch
        {
            ReleaseReference(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseReference(string key, Entry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_sync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class Lease : IDisposable
    {
        private readonly SubscriptionKeyedLock _owner;
        private readonly string _key;
        private readonly Entry _entry;
        private bool _disposed;

        public Lease(SubscriptionKeyedLock owner, string key, Entry entry)
        {
            _owner = owner;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.ReleaseReference(_key, _entry, releaseSemaphore: true);
        }
    }
}

public sealed class InvalidSubscriptionPlanException : Exception { }

public sealed class SubscriptionEnrollmentInProgressException : Exception { }

public sealed class SubscriptionAccountException : Exception { }

public sealed record SubscriptionEnrollmentResult(SubscriptionDetailsResponse Subscription, bool IsNew);

public sealed record SubscriptionPlanListResponse(string? Currency, IReadOnlyList<SubscriptionPlanResponse> Plans);

public sealed class SubscriptionPlanResponse
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
}

public sealed class SubscriptionDetailsResponse
{
    public int SubscriptionId { get; init; }
    public string ProductHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
