using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

public sealed record MySubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? BillingIntervalUnit,
    int? BillingInterval,
    DateTimeOffset? NextBillingDate);

public sealed record SubscriptionCreation(MySubscription Subscription, bool Created);

public sealed class SubscriptionService
{
    private readonly IMaxioBillingClient _maxio;
    private readonly ISubscriptionRequestLock _requestLock;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;

    public SubscriptionService(
        IMaxioBillingClient maxio,
        ISubscriptionRequestLock requestLock,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _requestLock = requestLock;
        _userManager = userManager;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(_options.ProductFamilyHandle, cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null
                && !string.IsNullOrWhiteSpace(product.Handle)
                && product.PriceInCents.HasValue)
            .Select(product => new SubscriptionPlan(
                product.Handle!, product.Name, product.Description, product.PriceInCents!.Value,
                product.Interval, product.IntervalUnit))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<MySubscription>?> ListMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = await FindCallerAsync(principal);
        if (user is null) return null;

        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null) return Array.Empty<MySubscription>();

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToResponse(subscription))
            .OrderByDescending(subscription => subscription.Id).ToArray();
    }

    public async Task<SubscriptionCreation?> SubscribeAsync(
        ClaimsPrincipal principal, string? planHandle, CancellationToken cancellationToken)
    {
        var user = await FindCallerAsync(principal);
        if (user is null) return null;
        if (string.IsNullOrWhiteSpace(planHandle) || planHandle.Length > 200)
        {
            throw new ArgumentException("A valid planHandle is required.", nameof(planHandle));
        }

        using var requestLease = await _requestLock.AcquireAsync($"{user.Id}:{planHandle.ToUpperInvariant()}", cancellationToken);

        var products = await _maxio.ListProductsAsync(_options.ProductFamilyHandle, cancellationToken);
        var product = products.FirstOrDefault(candidate => candidate.ArchivedAt is null
            && string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (product is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var reference = CreateSubscriptionReference(user.Id, product.Handle!);
        var existing = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            EnsureSubscriptionBelongsTo(existing, customer.Id);
            return new SubscriptionCreation(ToResponse(existing), false);
        }

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(customer.Id, product.Handle!, reference, cancellationToken);
            return new SubscriptionCreation(ToResponse(created, product), true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A retry after a successful remote write can arrive while the original response was lost.
            // Re-read the stable subscription reference before surfacing a validation failure.
            var recovered = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                EnsureSubscriptionBelongsTo(recovered, customer.Id);
                return new SubscriptionCreation(ToResponse(recovered), false);
            }

            throw;
        }
    }

    private async Task<ApplicationUser?> FindCallerAsync(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(id))
        {
            var byId = await _userManager.FindByIdAsync(id);
            if (byId is not null) return byId;
        }

        // Tokens issued before the stable user-id claim was added still carry the account name.
        var name = principal.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : await _userManager.FindByNameAsync(name);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is not null) return customer;

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("The account must have an email address to create a billing customer.");
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                // eShopOnWeb accounts do not currently collect a customer's given and family names.
                FirstName = "eShop",
                LastName = "Customer",
                Email = user.Email,
                Reference = user.Id,
                Phone = user.PhoneNumber
            }
        };

        try
        {
            return await _maxio.CreateCustomerAsync(request, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces unique customer references. This also recovers concurrent creation attempts.
            customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (customer is not null) return customer;
            throw;
        }
    }

    private static string CreateSubscriptionReference(string userId, string planHandle) =>
        $"eshop:{userId}:{planHandle}";

    private static void EnsureSubscriptionBelongsTo(MaxioSubscription subscription, long customerId)
    {
        if (subscription.Customer is not null && subscription.Customer.Id != customerId)
        {
            throw new InvalidOperationException("Maxio returned a subscription for a different customer.");
        }
    }

    private static MySubscription ToResponse(MaxioSubscription subscription, MaxioProduct? fallbackProduct = null)
    {
        var product = subscription.Product ?? fallbackProduct;
        return new MySubscription(
            subscription.Id,
            subscription.Reference,
            subscription.State,
            product?.Handle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            product?.IntervalUnit,
            product?.Interval,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException() : base("The requested plan does not exist or is no longer available.") { }
}

public interface ISubscriptionRequestLock
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken);
}

internal sealed class SubscriptionRequestLock : ISubscriptionRequestLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new SemaphoreLease(semaphore);
    }

    private sealed class SemaphoreLease : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public SemaphoreLease(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
