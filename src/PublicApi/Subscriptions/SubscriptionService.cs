using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates subscribing a JWT-authenticated shopper to a Maxio plan. Maxio remains
/// the system of record: the mapping from eShopOnWeb user to Maxio customer uses a
/// deterministic reference, so no local persistence is required and a double-click
/// resolves to the same customer and subscription.
/// </summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResponse> SubscribeAsync(ClaimsPrincipal principal, string productHandle, Guid correlationId, CancellationToken cancellationToken);
    Task<MySubscriptionListResponse> GetMySubscriptionsAsync(ClaimsPrincipal principal, Guid correlationId, CancellationToken cancellationToken);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user-";
    private const string SubscriptionReferencePrefix = "eshop-sub-";

    private readonly IMaxioClient _maxio;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _settings = settings.Value;
        _settings.Validate();
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.ProductFamilyHandle;
        var products = await _maxio.ListProductsInFamilyAsync(familyHandle, cancellationToken);

        return products
            .Where(product => string.IsNullOrWhiteSpace(product.ArchivedAt))
            .Select(product => ToPlan(product, familyHandle))
            .Where(plan => !string.IsNullOrWhiteSpace(plan.Handle))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResponse> SubscribeAsync(ClaimsPrincipal principal, string productHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        var identity = await ResolveIdentityAsync(principal, cancellationToken);

        // Only plans from the configured family can be subscribed to through this API.
        var plans = await ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(productHandle, _settings.ProductFamilyHandle);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var subscriptionReference = SubscriptionReferencePrefix + Hash($"{identity.UserId}|{plan.Handle}")[..40];
        var subscription = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        var createdNew = false;

        if (subscription is null)
        {
            var customer = await EnsureCustomerAsync(identity, cancellationToken);
            var token = DeterministicToken("subscription", subscriptionReference);

            try
            {
                subscription = await _maxio.CreateSubscriptionAsync(
                    plan.Handle, customer.IdText, subscriptionReference, token.ToString(), cancellationToken);
                createdNew = true;
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // A concurrent/duplicate submission may already have created it: reconcile
                // by reading from Maxio rather than retrying blindly.
                subscription = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (subscription is null)
                {
                    throw;
                }
            }

            // Confirm plan, price, state and next billing date from the system of record.
            // If the read-back itself fails, keep the successful create response: the
            // subscription exists in Maxio and can be listed again with GET /api/my-subscriptions.
            try
            {
                var confirmed = await _maxio.GetSubscriptionAsync(subscription.IdText, cancellationToken);
                if (confirmed is not null)
                {
                    subscription = confirmed;
                }
            }
            catch (MaxioApiException ex)
            {
                _logger.LogWarning(ex, "Could not read back subscription {SubscriptionId} [correlation {CorrelationId}]",
                    subscription.IdText, correlationId);
            }
        }

        _logger.LogInformation(
            "Subscription {SubscriptionId} resolved for user {UserId} on plan {PlanHandle} (new: {CreatedNew}) [correlation {CorrelationId}]",
            subscription.IdText, identity.UserId, plan.Handle, createdNew, correlationId);

        return new SubscribeResponse(correlationId)
        {
            Subscription = MapSubscription(subscription, plan, identity.CustomerReference),
            CreatedNewSubscription = createdNew
        };
    }

    public async Task<MySubscriptionListResponse> GetMySubscriptionsAsync(ClaimsPrincipal principal, Guid correlationId, CancellationToken cancellationToken)
    {
        var identity = await ResolveIdentityAsync(principal, cancellationToken);
        var customer = await _maxio.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionListResponse(correlationId);
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.IdText, cancellationToken);
        var familyHandle = _settings.ProductFamilyHandle;

        var mine = subscriptions
            .Where(item => item.Product?.ProductFamily?.Handle is not null &&
                           string.Equals(item.Product.ProductFamily.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .Select(item => MapSubscription(item, ToPlan(item.Product!, familyHandle), identity.CustomerReference))
            .OrderBy(item => item.PlanHandle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MySubscriptionListResponse(correlationId) { Subscriptions = mine };
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionIdentity identity, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = SplitName(identity.UserName);
        var token = DeterministicToken("customer", identity.CustomerReference);

        try
        {
            return await _maxio.CreateCustomerAsync(
                identity.CustomerReference, firstName, lastName, identity.UserName, token.ToString(), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Another request created the customer first; use the record Maxio has.
            customer = await _maxio.FindCustomerByReferenceAsync(identity.CustomerReference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<SubscriptionIdentity> ResolveIdentityAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var userName = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("A valid bearer token is required.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new UnauthorizedAccessException("The bearer token does not identify a known eShopOnWeb user.");
        }

        var customerReference = CustomerReferencePrefix + Hash(user.Id)[..32];
        return new SubscriptionIdentity(user.Id, userName, customerReference);
    }

    private static (string FirstName, string LastName) SplitName(string userName)
    {
        var at = userName.IndexOf('@');
        if (at <= 0)
        {
            return (userName, "eShopOnWeb");
        }

        return (userName[..at], userName[(at + 1)..]);
    }

    private static SubscriptionPlanDto ToPlan(MaxioProduct product, string familyHandle) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.Price,
        BillingInterval = product.BillingInterval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentMethod = product.RequiresPaymentMethod,
        ProductFamilyHandle = product.ProductFamily?.Handle ?? familyHandle
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, SubscriptionPlanDto plan, string customerReference)
    {
        return new SubscriptionDto
        {
            Id = subscription.IdText,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? plan.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? plan.Name ?? string.Empty,
            PriceInCents = subscription.Product?.Price ?? plan.PriceInCents,
            BillingInterval = subscription.Product?.BillingInterval ?? plan.BillingInterval,
            IntervalUnit = subscription.Product?.IntervalUnit ?? plan.IntervalUnit,
            NextBillingAt = ParseDate(subscription.CurrentPeriodEndsAt) ?? ParseDate(subscription.NextAssessmentAt),
            ActivatedAt = ParseDate(subscription.ActivatedAt),
            CreatedAt = ParseDate(subscription.CreatedAt),
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            CustomerReference = customerReference
        };
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static Guid DeterministicToken(string scope, string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}:{key}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private sealed record SubscriptionIdentity(string UserId, string UserName, string CustomerReference);
}
