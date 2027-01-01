using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
    Task<MySubscriptionResponse> SubscribeAsync(ClaimsPrincipal principal, string planHandle, CancellationToken cancellationToken);
}

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private static readonly TimeSpan ReservationTimeout = TimeSpan.FromMinutes(2);
    private readonly MaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly EnrollmentLock _enrollmentLock;

    public MaxioSubscriptionService(
        MaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        EnrollmentLock enrollmentLock)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _userManager = userManager;
        _enrollmentLock = enrollmentLock;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var productsTask = _maxio.GetProductsAsync(cancellationToken);
        var currencyTask = _maxio.GetSiteCurrencyAsync(cancellationToken);
        await Task.WhenAll(productsTask, currencyTask);

        var plans = new List<SubscriptionPlanResponse>();
        foreach (var product in await productsTask)
        {
            if (!product.RequiresPaymentMethod)
            {
                plans.Add(ToPlanResponse(product, await currencyTask));
            }
        }

        return plans;
    }

    public async Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(principal);
        var customerId = await _maxio.FindCustomerIdByReferenceAsync(user.Id, cancellationToken);
        if (!customerId.HasValue)
        {
            return Array.Empty<MySubscriptionResponse>();
        }

        var currency = await _maxio.GetSiteCurrencyAsync(cancellationToken);
        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
        var response = new List<MySubscriptionResponse>(subscriptions.Count);
        foreach (var subscription in subscriptions)
        {
            response.Add(ToSubscriptionResponse(subscription, currency));
        }

        return response;
    }

    public async Task<MySubscriptionResponse> SubscribeAsync(
        ClaimsPrincipal principal,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle) || planHandle.Length > 128)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var user = await GetCurrentUserAsync(principal);
        using var userLock = await _enrollmentLock.AcquireAsync(user.Id, cancellationToken);

        var products = await _maxio.GetProductsAsync(cancellationToken);
        MaxioProduct? selectedProduct = null;
        foreach (var product in products)
        {
            if (string.Equals(product.Handle, planHandle, StringComparison.Ordinal))
            {
                selectedProduct = product;
                break;
            }
        }

        if (selectedProduct is null || selectedProduct.RequiresPaymentMethod)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var key = CreateUserPlanKey(user.Id, selectedProduct.Handle);
        var reference = "eshop-" + key;
        var existingRemote = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        var enrollment = await _identityDb.MaxioSubscriptionEnrollments.FindAsync(new object[] { key }, cancellationToken);
        if (existingRemote is not null)
        {
            enrollment ??= new MaxioSubscriptionEnrollment
            {
                Key = key,
                UserId = user.Id,
                ProductHandle = selectedProduct.Handle,
                SubscriptionReference = reference,
                Status = "Pending",
                LastAttemptAt = DateTime.UtcNow
            };

            if (_identityDb.Entry(enrollment).State == EntityState.Detached)
            {
                _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
            }
            enrollment.MaxioSubscriptionId = existingRemote.Id;
            enrollment.Status = "Complete";
            enrollment.LastAttemptAt = DateTime.UtcNow;
            await SaveEnrollmentAsync(enrollment, cancellationToken);
            return ToSubscriptionResponse(existingRemote, await _maxio.GetSiteCurrencyAsync(cancellationToken));
        }

        if (enrollment is not null && enrollment.Status == "Complete")
        {
            // The local record says enrollment succeeded, but Maxio could not verify it.
            // Do not create another subscription while the system of record is unavailable or inconsistent.
            throw new SubscriptionVerificationException();
        }

        if (enrollment is not null && DateTime.UtcNow - enrollment.LastAttemptAt < ReservationTimeout)
        {
            throw new SubscriptionEnrollmentInProgressException();
        }

        var now = DateTime.UtcNow;
        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                Key = key,
                UserId = user.Id,
                ProductHandle = selectedProduct.Handle,
                SubscriptionReference = reference,
                Status = "Pending",
                LastAttemptAt = now
            };
            _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
        }
        else
        {
            enrollment.LastAttemptAt = now;
            enrollment.Status = "Pending";
        }

        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _identityDb.Entry(enrollment).State = EntityState.Detached;
            throw new SubscriptionEnrollmentInProgressException();
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(enrollment).State = EntityState.Detached;
            throw new SubscriptionEnrollmentInProgressException();
        }

        var customerId = await EnsureCustomerAsync(user, cancellationToken);
        var created = await _maxio.CreateSubscriptionAsync(
            selectedProduct.Handle,
            customerId,
            reference,
            cancellationToken);

        enrollment.MaxioSubscriptionId = created.Id;
        enrollment.Status = "Complete";
        enrollment.LastAttemptAt = DateTime.UtcNow;
        await SaveEnrollmentAsync(enrollment, cancellationToken);

        return ToSubscriptionResponse(created, await _maxio.GetSiteCurrencyAsync(cancellationToken));
    }

    private async Task<ApplicationUser> GetCurrentUserAsync(ClaimsPrincipal principal)
    {
        var username = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SubscriptionIdentityException();
        }

        var user = await _userManager.FindByNameAsync(username);
        return user ?? throw new SubscriptionIdentityException();
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var existingCustomerId = await _maxio.FindCustomerIdByReferenceAsync(user.Id, cancellationToken);
        if (existingCustomerId.HasValue)
        {
            return existingCustomerId.Value;
        }

        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionIdentityException();
        }

        var emailName = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(emailName) ? user.UserName : emailName;
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        try
        {
            return await _maxio.CreateCustomerAsync(user.Id, email, firstName, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // A concurrent request may have created this customer after the lookup.
            var customerId = await _maxio.FindCustomerIdByReferenceAsync(user.Id, cancellationToken);
            if (customerId.HasValue)
            {
                return customerId.Value;
            }

            throw;
        }
    }

    private async Task SaveEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SubscriptionEnrollmentInProgressException();
        }
        catch (DbUpdateException)
        {
            throw new SubscriptionVerificationException();
        }
    }

    private static string CreateUserPlanKey(string userId, string productHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\0" + productHandle));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static SubscriptionPlanResponse ToPlanResponse(MaxioProduct product, string currency)
    {
        return new SubscriptionPlanResponse(
            product.Handle,
            product.Name,
            product.Description,
            product.PriceInCents,
            currency,
            product.Interval,
            product.IntervalUnit,
            product.RequiresPaymentMethod,
            product.PricePointHandle);
    }

    private static MySubscriptionResponse ToSubscriptionResponse(MaxioSubscriptionSnapshot subscription, string currency)
    {
        return new MySubscriptionResponse(
            subscription.Id,
            subscription.ProductHandle,
            subscription.ProductName,
            subscription.PriceInCents,
            currency,
            subscription.State,
            subscription.Interval,
            subscription.IntervalUnit,
            subscription.NextBillingAt);
    }
}

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    string? PricePointHandle);

public sealed record MySubscriptionResponse(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    string State,
    int BillingInterval,
    string BillingIntervalUnit,
    DateTimeOffset? NextBillingAt);

public sealed class EnrollmentLock
{
    private readonly SemaphoreSlim[] _locks = CreateLocks();

    public async Task<IDisposable> AcquireAsync(string userId, CancellationToken cancellationToken)
    {
        var index = (StringComparer.Ordinal.GetHashCode(userId) & int.MaxValue) % _locks.Length;
        var semaphore = _locks[index];
        await semaphore.WaitAsync(cancellationToken);
        return new LockLease(semaphore);
    }

    private static SemaphoreSlim[] CreateLocks()
    {
        var locks = new SemaphoreSlim[128];
        for (var index = 0; index < locks.Length; index++)
        {
            locks[index] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }

    private sealed class LockLease : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        public LockLease(SemaphoreSlim semaphore) => _semaphore = semaphore;
        public void Dispose() => _semaphore.Release();
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception { }
public sealed class SubscriptionEnrollmentInProgressException : Exception { }
public sealed class SubscriptionVerificationException : Exception { }
public sealed class SubscriptionIdentityException : Exception { }
