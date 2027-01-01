using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SignupLocks = new();
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromMinutes(1);
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingApiClient _maxioClient;
    private readonly IMemoryCache _cache;
    private readonly MaxioBillingOptions _options;

    public MaxioSubscriptionBillingService(
        AppIdentityDbContext identityDbContext,
        UserManager<ApplicationUser> userManager,
        MaxioBillingApiClient maxioClient,
        IMemoryCache cache,
        IOptions<MaxioBillingOptions> options)
    {
        _identityDbContext = identityDbContext;
        _userManager = userManager;
        _maxioClient = maxioClient;
        _cache = cache;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        return catalog.Products
            .Where(IsInConfiguredFamily)
            .Where(product => product.ArchivedAt is null)
            .Where(product => !product.RequireCreditCard)
            .Where(product => product.PriceInCents >= 0)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => ToPlanResponse(product, catalog.Currency))
            .ToArray();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(userId);
        var catalog = await GetCatalogAsync(cancellationToken);
        var plan = catalog.Products.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle, StringComparison.Ordinal) &&
            IsInConfiguredFamily(product) && product.ArchivedAt is null &&
            !product.RequireCreditCard && product.PriceInCents >= 0);

        if (plan?.Handle is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var lockKey = $"{user.Id}\u001f{plan.Handle}";
        var signupLock = SignupLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await signupLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(user, cancellationToken);
            var signup = await GetOrCreateSignupAsync(user.Id, plan.Handle, cancellationToken);

            var existing = await _maxioClient.FindSubscriptionByReferenceAsync(
                signup.SubscriptionReference, cancellationToken);
            if (existing is not null)
            {
                EnsureSubscriptionMatches(existing, user.Id, plan.Handle);
                await SaveSubscriptionIdAsync(signup, existing.Id, cancellationToken);
                return new SubscribeResult(ToResponse(existing, plan, catalog.Currency), false);
            }

            MaxioSubscription created;
            try
            {
                created = await _maxioClient.CreateSubscriptionAsync(
                    plan.Handle,
                    customer.Id,
                    signup.SubscriptionReference,
                    signup.UniquenessToken,
                    catalog.PaymentCollectionMethod,
                    cancellationToken);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                // Maxio's uniqueness token can reject a retry after an earlier request succeeded.
                // Resolve the remote subscription by its durable reference before returning.
                var resultOfRetry = await _maxioClient.FindSubscriptionByReferenceAsync(
                    signup.SubscriptionReference, cancellationToken);
                if (resultOfRetry is null)
                {
                    throw;
                }

                EnsureSubscriptionMatches(resultOfRetry, user.Id, plan.Handle);
                await SaveSubscriptionIdAsync(signup, resultOfRetry.Id, cancellationToken);
                return new SubscribeResult(ToResponse(resultOfRetry, plan, catalog.Currency), false);
            }

            EnsureSubscriptionMatches(created, user.Id, plan.Handle);
            await SaveSubscriptionIdAsync(signup, created.Id, cancellationToken);
            return new SubscribeResult(ToResponse(created, plan, catalog.Currency), true);
        }
        finally
        {
            signupLock.Release();
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(userId);
        var customer = await _maxioClient.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse(Array.Empty<MySubscriptionResponse>());
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var availableProducts = catalog.Products
            .Where(IsInConfiguredFamily)
            .Where(product => product.Handle is not null)
            .ToDictionary(product => product.Handle!, StringComparer.Ordinal);

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var response = subscriptions
            .Where(subscription => subscription.Product?.Handle is not null &&
                availableProducts.ContainsKey(subscription.Product.Handle))
            .Select(subscription => ToResponse(
                subscription,
                availableProducts[subscription.Product!.Handle!],
                catalog.Currency))
            .OrderByDescending(subscription => subscription.NextBillingDate)
            .ToArray();

        return new MySubscriptionsResponse(response);
    }

    private async Task<MaxioCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-catalog:{_options.Subdomain}:{_options.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out MaxioCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await _maxioClient.GetCatalogAsync(cancellationToken);
        _cache.Set(cacheKey, catalog, CatalogCacheDuration);
        return catalog;
    }

    private bool IsInConfiguredFamily(MaxioProduct product) =>
        string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

    private async Task<ApplicationUser> FindUserAsync(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        return user ?? throw new AuthenticatedUserNotFoundException();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("The signed-in eShop user must have an email address to subscribe.");
        }

        var firstName = user.Email.Split('@', 2)[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        try
        {
            return await _maxioClient.CreateCustomerAsync(
                firstName,
                "Customer",
                user.Email,
                user.Id,
                cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The customer reference is unique in Maxio, so a concurrent signup may have won.
            var customerCreatedByAnotherRequest = await _maxioClient.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (customerCreatedByAnotherRequest is not null)
            {
                return customerCreatedByAnotherRequest;
            }

            throw;
        }
    }

    private async Task<MaxioSubscriptionSignup> GetOrCreateSignupAsync(
        string userId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        var signup = await _identityDbContext.MaxioSubscriptionSignups
            .SingleOrDefaultAsync(
                candidate => candidate.UserId == userId && candidate.ProductHandle == productHandle,
                cancellationToken);
        if (signup is not null)
        {
            return signup;
        }

        signup = new MaxioSubscriptionSignup
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = Guid.NewGuid().ToString("N"),
            UniquenessToken = Guid.NewGuid().ToString(),
            CreatedAtUtc = DateTime.UtcNow
        };
        _identityDbContext.MaxioSubscriptionSignups.Add(signup);

        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            return signup;
        }
        catch (DbUpdateException)
        {
            _identityDbContext.Entry(signup).State = EntityState.Detached;
            var winner = await _identityDbContext.MaxioSubscriptionSignups
                .SingleOrDefaultAsync(
                    candidate => candidate.UserId == userId && candidate.ProductHandle == productHandle,
                    cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    private async Task SaveSubscriptionIdAsync(
        MaxioSubscriptionSignup signup,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        if (signup.MaxioSubscriptionId == subscriptionId)
        {
            return;
        }

        signup.MaxioSubscriptionId = subscriptionId;
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private static void EnsureSubscriptionMatches(MaxioSubscription subscription, string userId, string planHandle)
    {
        if ((subscription.Customer?.Reference is not null &&
             !string.Equals(subscription.Customer.Reference, userId, StringComparison.Ordinal)) ||
            (subscription.Product?.Handle is not null &&
             !string.Equals(subscription.Product.Handle, planHandle, StringComparison.Ordinal)))
        {
            throw new ExistingSubscriptionMismatchException();
        }
    }

    private static SubscriptionPlanResponse ToPlanResponse(MaxioProduct product, string currency) => new(
        product.Handle!,
        product.Name,
        product.Description,
        product.PriceInCents / 100m,
        product.PriceInCents,
        currency,
        FormatInterval(product.Interval, product.IntervalUnit));

    private static MySubscriptionResponse ToResponse(MaxioSubscription subscription, MaxioProduct fallbackProduct, string currency)
    {
        var handle = subscription.Product?.Handle ?? fallbackProduct.Handle!;
        var name = subscription.Product?.Name ?? fallbackProduct.Name;
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? fallbackProduct.PriceInCents;

        return new MySubscriptionResponse(
            subscription.Id,
            handle,
            name,
            priceInCents / 100m,
            priceInCents,
            currency,
            subscription.State,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt);
    }

    private static string FormatInterval(int interval, string unit)
    {
        if (interval == 1)
        {
            return $"1 {unit}";
        }

        return $"{interval} {unit}s";
    }
}

public sealed class AuthenticatedUserNotFoundException : Exception
{
    public AuthenticatedUserNotFoundException() : base("The authenticated eShop user no longer exists.") { }
}
