using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBillingService
{
    private const string Provisioning = "Provisioning";
    private const string Complete = "Complete";
    private const string Failed = "Failed";
    private const string Unknown = "Unknown";
    private static readonly ConcurrentDictionary<string, RequestLock> RequestLocks = new(StringComparer.Ordinal);
    private readonly MaxioApiClient _maxio;
    private readonly AppIdentityDbContext _identityDb;

    public SubscriptionBillingService(MaxioApiClient maxio, AppIdentityDbContext identityDb)
    {
        _maxio = maxio;
        _identityDb = identityDb;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.GetPlansAsync(cancellationToken);
        return products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanResponse(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                product.PriceInCents,
                product.PriceInCents / 100m,
                product.Interval,
                product.IntervalUnit ?? string.Empty,
                product.RequireCreditCard != false))
            .ToArray();
    }

    public async Task<MySubscriptionResponse> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionUserEmailRequiredException();
        }

        var plan = (await _maxio.GetPlansAsync(cancellationToken))
            .FirstOrDefault(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionPlanNotFoundException();
        }

        if (plan.RequireCreditCard != false)
        {
            throw new SubscriptionRequiresPaymentMethodException();
        }

        var requestLockKey = $"{user.Id}\0{plan.Handle}";
        using var requestLock = await AcquireRequestLockAsync(requestLockKey, cancellationToken);
        return await SubscribeUnderLockAsync(user, plan, cancellationToken);
    }

    public async Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionResponse>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(ToResponse)
            .ToArray();
    }

    private async Task<MySubscriptionResponse> SubscribeUnderLockAsync(ApplicationUser user, MaxioProduct plan, CancellationToken cancellationToken)
    {
        var subscriptionCreateStarted = false;
        var enrollment = await _identityDb.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.UserId == user.Id && item.ProductHandle == plan.Handle, cancellationToken);

        if (enrollment is not null)
        {
            var existingRemote = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (existingRemote is not null)
            {
                MarkComplete(enrollment, existingRemote.Subscription.Id);
                await _identityDb.SaveChangesAsync(cancellationToken);
                return ToResponse(existingRemote.Subscription);
            }

            if (enrollment.Status == Provisioning)
            {
                throw new SubscriptionInProgressException();
            }

            if (enrollment.Status == Unknown)
            {
                throw new SubscriptionOutcomeUnknownException();
            }

            if (enrollment.Status == Complete)
            {
                throw new InvalidOperationException("The saved subscription reference is missing from Maxio.");
            }

            enrollment.Status = Provisioning;
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        else
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = user.Id,
                ProductHandle = plan.Handle!,
                SubscriptionReference = SubscriptionReference(user.Id, plan.Handle!),
                Status = Provisioning,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
            try
            {
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _identityDb.Entry(enrollment).State = EntityState.Detached;
                var concurrentRequest = await _identityDb.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(item => item.UserId == user.Id && item.ProductHandle == plan.Handle, cancellationToken);
                if (concurrentRequest is null)
                {
                    throw;
                }

                throw new SubscriptionInProgressException();
            }
        }

        try
        {
            await EnsureCustomerAsync(user, cancellationToken);

            // A stable reference lets a retry recover a remote success when the local process
            // stopped before saving the Maxio subscription id.
            var previouslyCreated = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
            if (previouslyCreated is not null)
            {
                MarkComplete(enrollment, previouslyCreated.Subscription.Id);
                await _identityDb.SaveChangesAsync(cancellationToken);
                return ToResponse(previouslyCreated.Subscription);
            }

            subscriptionCreateStarted = true;
            var created = await _maxio.CreateSubscriptionAsync(new CreateMaxioSubscriptionRequest
            {
                Subscription = new CreateMaxioSubscription
                {
                    ProductHandle = plan.Handle!,
                    CustomerReference = CustomerReference(user.Id),
                    Reference = enrollment.SubscriptionReference
                }
            }, cancellationToken);

            MarkComplete(enrollment, created.Subscription.Id);
            await _identityDb.SaveChangesAsync(cancellationToken);
            return ToResponse(created.Subscription);
        }
        catch (MaxioApiException exception)
        {
            enrollment.Status = subscriptionCreateStarted && exception.MayHaveSucceeded ? Unknown : Failed;
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (HttpRequestException)
        {
            enrollment.Status = subscriptionCreateStarted ? Unknown : Failed;
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            enrollment.Status = subscriptionCreateStarted ? Unknown : Failed;
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        if (await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken) is not null)
        {
            return;
        }

        var localPart = user.Email!.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        try
        {
            await _maxio.CreateCustomerAsync(new CreateMaxioCustomerRequest
            {
                Customer = new CreateMaxioCustomer
                {
                    FirstName = firstName,
                    LastName = "Shopper",
                    Email = user.Email,
                    Reference = reference
                }
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // Customer references are unique in Maxio. A concurrent first signup can win
            // the create while this request was doing its initial lookup.
            if (await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken) is null)
            {
                throw;
            }
        }
    }

    private static string CustomerReference(string userId) => $"eshop-customer-{StableHash(userId)}";

    private static string SubscriptionReference(string userId, string productHandle) =>
        $"eshop-subscription-{StableHash($"{userId}\n{productHandle}")}";

    private static string StableHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static async Task<RequestLockLease> AcquireRequestLockAsync(string key, CancellationToken cancellationToken)
    {
        RequestLock requestLock;
        while (true)
        {
            requestLock = RequestLocks.GetOrAdd(key, _ => new RequestLock());
            lock (requestLock.Sync)
            {
                if (RequestLocks.TryGetValue(key, out var current) && ReferenceEquals(current, requestLock))
                {
                    requestLock.ReferenceCount++;
                    break;
                }
            }
        }

        try
        {
            await requestLock.Semaphore.WaitAsync(cancellationToken);
            return new RequestLockLease(key, requestLock);
        }
        catch
        {
            ReleaseRequestLock(key, requestLock, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseRequestLock(string key, RequestLock requestLock, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            requestLock.Semaphore.Release();
        }

        lock (requestLock.Sync)
        {
            requestLock.ReferenceCount--;
            if (requestLock.ReferenceCount == 0)
            {
                ((ICollection<KeyValuePair<string, RequestLock>>)RequestLocks)
                    .Remove(new KeyValuePair<string, RequestLock>(key, requestLock));
                requestLock.Semaphore.Dispose();
            }
        }
    }

    private static void MarkComplete(MaxioSubscriptionEnrollment enrollment, int maxioSubscriptionId)
    {
        enrollment.MaxioSubscriptionId = maxioSubscriptionId;
        enrollment.Status = Complete;
        enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    private static MySubscriptionResponse ToResponse(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents;
        var product = subscription.Product;
        return new MySubscriptionResponse(
            subscription.Id,
            product?.Handle,
            product?.Name ?? product?.Handle ?? "Subscription",
            priceInCents,
            priceInCents / 100m,
            subscription.Currency,
            subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            product?.Interval ?? 0,
            product?.IntervalUnit);
    }

    private sealed class RequestLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public object Sync { get; } = new();

        public int ReferenceCount { get; set; }
    }

    private sealed class RequestLockLease : IDisposable
    {
        private readonly string _key;
        private RequestLock? _requestLock;

        public RequestLockLease(string key, RequestLock requestLock)
        {
            _key = key;
            _requestLock = requestLock;
        }

        public void Dispose()
        {
            var requestLock = Interlocked.Exchange(ref _requestLock, null);
            if (requestLock is not null)
            {
                ReleaseRequestLock(_key, requestLock, releaseSemaphore: true);
            }
        }
    }
}

internal sealed class SubscriptionPlanNotFoundException : Exception { }

internal sealed class SubscriptionInProgressException : Exception { }

internal sealed class SubscriptionOutcomeUnknownException : Exception { }

internal sealed class SubscriptionRequiresPaymentMethodException : Exception { }

internal sealed class SubscriptionUserEmailRequiredException : Exception { }
