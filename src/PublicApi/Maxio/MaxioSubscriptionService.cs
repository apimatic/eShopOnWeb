using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioSubscriptionService
{
    private static readonly SemaphoreSlim[] EnrollmentLocks = CreateEnrollmentLocks();
    private readonly MaxioBillingClient _maxio;
    private readonly CatalogContext _catalogContext;
    private readonly UserManager<ApplicationUser> _userManager;

    public MaxioSubscriptionService(
        MaxioBillingClient maxio,
        CatalogContext catalogContext,
        UserManager<ApplicationUser> userManager)
    {
        _maxio = maxio;
        _catalogContext = catalogContext;
        _userManager = userManager;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.GetProductsAsync(includeArchived: false, cancellationToken);
        var site = await _maxio.GetSiteSettingsAsync(cancellationToken);

        return products
            .Where(product => !product.RequiresPaymentMethod)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto
            {
                Handle = product.Handle,
                Name = product.Name,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Currency = site.Currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit,
                PricePointHandle = product.PricePointHandle,
                RequiresPaymentMethod = product.RequiresPaymentMethod
            })
            .ToList();
    }

    public async Task<MySubscriptionDto> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var lockKey = $"{userId}\n{planHandle}";
        var lockIndex = (int)((uint)StringComparer.Ordinal.GetHashCode(lockKey) % (uint)EnrollmentLocks.Length);
        var enrollmentLock = EnrollmentLocks[lockIndex];
        await enrollmentLock.WaitAsync(cancellationToken);

        try
        {
            var products = await _maxio.GetProductsAsync(includeArchived: false, cancellationToken);
            var product = products.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));
            if (product == null)
            {
                throw new SubscriptionPlanNotFoundException();
            }

            if (product.RequiresPaymentMethod)
            {
                throw new SubscriptionPaymentMethodRequiredException();
            }

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
            {
                throw new InvalidOperationException("The authenticated account could not be found.");
            }

            var enrollment = await _catalogContext.MaxioSubscriptionEnrollments
                .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == product.Handle, cancellationToken);

            if (enrollment?.SubscriptionId is int knownSubscriptionId)
            {
                var knownSubscription = await _maxio.ReadSubscriptionByIdAsync(knownSubscriptionId, cancellationToken);
                return await ToDtoAsync(knownSubscription, product, cancellationToken);
            }

            var customer = await EnsureCustomerAsync(user, cancellationToken);
            var site = await _maxio.GetSiteSettingsAsync(cancellationToken);
            var hasReservation = false;
            if (enrollment == null)
            {
                enrollment = new MaxioSubscriptionEnrollment
                {
                    UserId = userId,
                    ProductHandle = product.Handle,
                    CustomerId = customer.Id,
                    CreatedAt = DateTimeOffset.UtcNow
                };

                _catalogContext.MaxioSubscriptionEnrollments.Add(enrollment);
                try
                {
                    await _catalogContext.SaveChangesAsync(cancellationToken);
                    hasReservation = true;
                }
                catch (DbUpdateException)
                {
                    _catalogContext.Entry(enrollment).State = EntityState.Detached;
                    enrollment = await _catalogContext.MaxioSubscriptionEnrollments
                        .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == product.Handle, cancellationToken);
                    if (enrollment == null)
                    {
                        throw;
                    }

                }

            }

            // A reservation may outlive a timed out request. Reconcile against Maxio before
            // deciding whether another create is safe. An unresolved reservation never posts
            // a second create request.
            var existingSubscription = await FindExistingSubscriptionAsync(product, userId, cancellationToken);
            if (existingSubscription != null)
            {
                enrollment.CustomerId = existingSubscription.CustomerId;
                enrollment.SubscriptionId = existingSubscription.Id;
                await _catalogContext.SaveChangesAsync(cancellationToken);
                return await ToDtoAsync(existingSubscription, product, cancellationToken);
            }

            if (!hasReservation)
            {
                throw new SubscriptionEnrollmentConflictException();
            }

            var subscriptionReference = CreateSubscriptionReference(userId, product.Handle);
            var createdSubscription = await _maxio.CreateSubscriptionAsync(
                product,
                customer.Id,
                subscriptionReference,
                site.RelationshipInvoicingEnabled ? "remittance" : "invoice",
                cancellationToken);

            // Save the Maxio id before reading back the authoritative display fields. If the
            // read fails, a repeated request can still recover using the saved subscription id.
            enrollment.CustomerId = customer.Id;
            enrollment.SubscriptionId = createdSubscription.Id;
            await _catalogContext.SaveChangesAsync(cancellationToken);

            var confirmedSubscription = await _maxio.ReadSubscriptionByIdAsync(createdSubscription.Id, cancellationToken);
            return await ToDtoAsync(confirmedSubscription, product, cancellationToken);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var products = await _maxio.GetProductsAsync(includeArchived: true, cancellationToken);
        var site = await _maxio.GetSiteSettingsAsync(cancellationToken);
        var subscriptions = new List<MySubscriptionDto>();

        foreach (var product in products)
        {
            var productSubscriptions = await _maxio.ListSubscriptionsForProductAsync(product.Id, cancellationToken);
            subscriptions.AddRange(productSubscriptions
                .Where(subscription => string.Equals(subscription.CustomerReference, userId, StringComparison.Ordinal))
                .Select(subscription => ToDto(subscription, product, site.Currency)));
        }

        return subscriptions
            .GroupBy(subscription => subscription.Id)
            .Select(group => group.First())
            .OrderByDescending(subscription => subscription.NextBillingAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = user.Id;
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var (firstName, lastName) = GetCustomerName(user);
        try
        {
            return await _maxio.CreateCustomerAsync(
                firstName,
                lastName,
                user.Email ?? user.UserName ?? throw new InvalidOperationException("The account has no email address."),
                reference,
                cancellationToken);
        }
        catch (MaxioBillingException exception) when (exception.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // Maxio requires customer references to be unique. If another request won the
            // create race, resolve that same customer rather than creating another one.
            customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer != null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindExistingSubscriptionAsync(
        MaxioProduct product,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _maxio.ListSubscriptionsForProductAsync(product.Id, cancellationToken);
        return subscriptions
            .Where(subscription => string.Equals(subscription.CustomerReference, customerReference, StringComparison.Ordinal))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .FirstOrDefault();
    }

    private async Task<MySubscriptionDto> ToDtoAsync(
        MaxioSubscription? subscription,
        MaxioProduct product,
        CancellationToken cancellationToken)
    {
        if (subscription == null)
        {
            throw new MaxioBillingException(System.Net.HttpStatusCode.NotFound);
        }

        var site = await _maxio.GetSiteSettingsAsync(cancellationToken);
        return ToDto(subscription, product, site.Currency);
    }

    private static MySubscriptionDto ToDto(MaxioSubscription subscription, MaxioProduct fallbackProduct, string currency)
    {
        var planHandle = string.IsNullOrWhiteSpace(subscription.ProductHandle)
            ? fallbackProduct.Handle
            : subscription.ProductHandle;
        var planName = string.IsNullOrWhiteSpace(subscription.ProductName)
            ? fallbackProduct.Name
            : subscription.ProductName;

        return new MySubscriptionDto
        {
            Id = subscription.Id,
            PlanHandle = planHandle,
            PlanName = planName,
            PriceInCents = subscription.PriceInCents,
            Currency = currency,
            State = subscription.State,
            NextBillingAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt
        };
    }

    private static (string FirstName, string LastName) GetCustomerName(ApplicationUser user)
    {
        var source = user.Email ?? user.UserName ?? "eShop customer";
        var atIndex = source.IndexOf('@');
        if (atIndex >= 0)
        {
            source = source.Substring(0, atIndex);
        }

        var parts = source.Split(new[] { '.', '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        return (parts[0], parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Customer");
    }

    private static string CreateSubscriptionReference(string userId, string productHandle)
    {
        return $"eshop:{userId}:{productHandle}";
    }

    private static SemaphoreSlim[] CreateEnrollmentLocks()
    {
        var locks = new SemaphoreSlim[256];
        for (var index = 0; index < locks.Length; index++)
        {
            locks[index] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }
}
