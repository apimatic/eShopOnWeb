using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private static readonly SemaphoreSlim[] EnrollmentLocks =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IMaxioAdvancedBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioSubscriptionService(
        IMaxioAdvancedBillingClient maxio,
        UserManager<ApplicationUser> userManager,
        Microsoft.Extensions.Options.IOptions<MaxioOptions> options,
        IHttpContextAccessor httpContextAccessor)
    {
        _maxio = maxio;
        _userManager = userManager;
        _options = options.Value;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var planData = await GetPlanDataAsync(cancellationToken);
        return planData.Plans;
    }

    private async Task<(IReadOnlyList<SubscriptionPlanResponse> Plans, string PaymentCollectionMethod)> GetPlanDataAsync(
        CancellationToken cancellationToken)
    {
        var plansTask = _maxio.ListProductsForFamilyAsync(_options.ProductFamilyHandle, cancellationToken);
        var siteTask = _maxio.GetSiteAsync(cancellationToken);
        await Task.WhenAll(plansTask, siteTask);

        var plans = plansTask.Result
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanResponse(
                product.Handle!,
                product.Name,
                product.Description,
                product.PriceInCents,
                siteTask.Result.Currency,
                product.Interval,
                product.IntervalUnit,
                product.RequireCreditCard ?? true))
            .ToArray();

        // Maxio's spec lists remittance for Relationship Invoicing sites and invoice for
        // legacy Statements sites. Both options enroll without requiring a card at signup.
        var collectionMethod = siteTask.Result.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        return (plans, collectionMethod);
    }

    public async Task<(MySubscriptionResponse Subscription, bool Created)> SubscribeAsync(
        string planHandle,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync();
        var planData = await GetPlanDataAsync(cancellationToken);
        var plan = planData.Plans.FirstOrDefault(item => string.Equals(item.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionRequiresPaymentMethodException();
        }

        var key = $"{user.Id}:{planHandle}";
        var lockIndex = (int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)EnrollmentLocks.Length);
        var enrollmentLock = EnrollmentLocks[lockIndex];
        await enrollmentLock.WaitAsync(cancellationToken);

        try
        {
            var customerReference = CustomerReference(user.Id);
            var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
            var subscriptionReference = SubscriptionReference(user.Id, planHandle);
            var existing = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existingMatch = existing.FirstOrDefault(subscription =>
                string.Equals(subscription.Reference, subscriptionReference, StringComparison.Ordinal));
            if (existingMatch is not null)
            {
                return (ToResponse(existingMatch, plan, plan.Currency), false);
            }

            var created = await _maxio.CreateSubscriptionAsync(new MaxioSubscriptionCreate
            {
                ProductHandle = planHandle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = planData.PaymentCollectionMethod
            }, cancellationToken);

            return (ToResponse(created, plan, plan.Currency), true);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<IReadOnlyList<MySubscriptionResponse>> GetMySubscriptionsAsync(
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync();
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionResponse>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var fallbackCurrency = subscriptions.Any(subscription => string.IsNullOrWhiteSpace(subscription.Currency))
            ? (await _maxio.GetSiteAsync(cancellationToken)).Currency
            : string.Empty;

        return subscriptions
            .Select(subscription => ToResponse(subscription, null, fallbackCurrency))
            .OrderByDescending(subscription => subscription.Id)
            .ToArray();
    }

    private async Task<MaxioCustomerDetailsWithReference> GetOrCreateCustomerAsync(
        ApplicationUser user,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionIdentityException();
        }

        var localPart = email.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart;
        var customer = new MaxioCustomerCreate
        {
            FirstName = firstName,
            LastName = "Customer",
            Email = email,
            Reference = reference
        };

        try
        {
            return await _maxio.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 422)
        {
            // Maxio's create-customer contract enforces unique customer references. A
            // concurrent request may have won that race, so reconcile by the same reference.
            existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync()
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            throw new SubscriptionIdentityException();
        }

        var userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        ApplicationUser? user;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            user = await _userManager.FindByIdAsync(userId);
        }
        else if (!string.IsNullOrWhiteSpace(principal.Identity?.Name))
        {
            user = await _userManager.FindByNameAsync(principal.Identity.Name);
        }
        else
        {
            user = null;
        }

        return user ?? throw new SubscriptionIdentityException();
    }

    private static string CustomerReference(string userId) => $"eshop-user:{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-subscription:{userId}:{planHandle}";

    private static MySubscriptionResponse ToResponse(
        MaxioSubscription subscription,
        SubscriptionPlanResponse? fallbackPlan,
        string fallbackCurrency)
    {
        var planHandle = subscription.Product?.Handle ?? fallbackPlan?.Handle ?? string.Empty;
        var planName = subscription.Product?.Name ?? fallbackPlan?.Name ?? planHandle;
        var priceInCents = subscription.ProductPriceInCents ?? fallbackPlan?.PriceInCents ?? 0;

        return new MySubscriptionResponse(
            subscription.Id,
            planHandle,
            planName,
            priceInCents,
            string.IsNullOrWhiteSpace(subscription.Currency) ? fallbackCurrency : subscription.Currency,
            subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }
}
