using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private readonly MaxioBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _settings;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionBillingService(
        MaxioBillingClient maxio,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _settings = options.Value;
    }

    public string? GetCurrentUsername() => _httpContextAccessor.HttpContext?.User.Identity?.Name;
    public CancellationToken RequestCancellationToken => _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.GetProductsAsync(cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var availableProducts = products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderByDescending(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var defaultHandle = availableProducts.FirstOrDefault()?.Handle;
        return availableProducts
            .Select(product => new SubscriptionPlanResponse(
                product.Handle!,
                product.Name,
                product.Description,
                product.PriceInCents,
                site.Currency,
                product.Interval,
                product.IntervalUnit,
                product.RequireCreditCard,
                string.Equals(product.Handle, defaultHandle, StringComparison.Ordinal)))
            .ToArray();
    }

    public async Task<SubscribeToPlanResponse?> SubscribeAsync(
        string username,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByNameAsync(username);
        if (user is null)
        {
            return null;
        }

        var plans = await GetPlansAsync(cancellationToken);
        var selectedHandle = string.IsNullOrWhiteSpace(planHandle)
            ? plans.FirstOrDefault(item => item.IsDefault)?.Handle
            : planHandle;
        var plan = plans.FirstOrDefault(item => string.Equals(item.Handle, selectedHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionPaymentMethodRequiredException();
        }

        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = SubscriptionReference(user.Id, plan.Handle);
        var existing = await _maxio.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return new SubscribeToPlanResponse(ToSummary(existing, plan), AlreadySubscribed: true);
        }

        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new UserEmailRequiredException();
        }

        await _maxio.EnsureCustomerAsync(
            customerReference,
            email,
            CreateUniquenessToken($"customer:{customerReference}"),
            cancellationToken);

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var created = await _maxio.CreateSubscriptionAsync(
            plan.Handle,
            customerReference,
            subscriptionReference,
            paymentCollectionMethod,
            CreateUniquenessToken($"subscription:{subscriptionReference}"),
            cancellationToken);

        return new SubscribeToPlanResponse(ToSummary(created, plan), AlreadySubscribed: false);
    }

    public async Task<MySubscriptionsResponse?> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByNameAsync(username);
        if (user is null)
        {
            return null;
        }

        var plans = await GetPlansAsync(cancellationToken);
        var subscriptions = new List<SubscriptionSummaryResponse>();
        foreach (var plan in plans)
        {
            var reference = SubscriptionReference(user.Id, plan.Handle);
            var subscription = await _maxio.GetSubscriptionByReferenceAsync(reference, cancellationToken);
            if (subscription is not null &&
                string.Equals(subscription.Customer?.Reference, CustomerReference(user.Id), StringComparison.Ordinal))
            {
                subscriptions.Add(ToSummary(subscription, plan));
            }
        }

        return new MySubscriptionsResponse(subscriptions);
    }

    private static SubscriptionSummaryResponse ToSummary(MaxioSubscription subscription, SubscriptionPlanResponse plan)
    {
        return new SubscriptionSummaryResponse(
            subscription.Id,
            subscription.Reference ?? string.Empty,
            subscription.Product?.Handle ?? plan.Handle,
            subscription.Product?.Name ?? plan.Name,
            subscription.ProductPriceInCents,
            plan.Currency,
            subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt);
    }

    private string CustomerReference(string userId) => $"eshop-customer-{Hash($"{_settings.ProductFamilyHandle}:{userId}")}";

    private string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-subscription-{Hash($"{_settings.ProductFamilyHandle}:{userId}:{planHandle}")}";

    private static string CreateUniquenessToken(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes.AsSpan(0, 16)).ToString("D");
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

public sealed class SubscriptionPlanNotFoundException : Exception { }
public sealed class SubscriptionPaymentMethodRequiredException : Exception { }
public sealed class UserEmailRequiredException : Exception { }
