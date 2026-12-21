using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Orchestrates the subscribe flow against Maxio. The Maxio customer and subscription
/// references are deterministic functions of the eShopOnWeb user id and plan handle, which
/// makes repeated clicks (including concurrent ones) converge on a single billing record.
/// </summary>
internal sealed class SubscriptionService : ISubscriptionService
{
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create"
    };

    private readonly IMaxioClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _customerLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscriptionLocks = new(StringComparer.Ordinal);

    public SubscriptionService(
        IMaxioClient maxio,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsInFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);

        return products
            .Where(product => product.Handle is not null && string.IsNullOrWhiteSpace(product.ArchivedAt))
            .Select(product => new SubscriptionPlanDto
            {
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit,
                PricePointName = product.PricePointName,
                InitialChargeInCents = product.InitialChargeInCents,
                TrialPriceInCents = product.TrialPriceInCents
            })
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string planHandle, CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal);
        var requestedHandle = planHandle.Trim();

        // Validate the plan against the live catalog before creating any Maxio records.
        var products = await _maxio.ListProductsInFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);
        var plan = products.FirstOrDefault(product =>
            string.Equals(product.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(product.ArchivedAt));

        if (plan?.Handle is null)
        {
            throw new SubscriptionValidationException(
                $"Subscription plan '{requestedHandle}' is not available in the configured product family.");
        }

        var subscriptionReference = SubscriptionReference(user.Id, plan.Handle);
        var gate = _subscriptionLocks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            // A previous request (possibly on another instance) may already have enrolled them.
            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {Reference} already exists; returning it without enrolling again", subscriptionReference);
                return Map(existing);
            }

            var customer = await GetOrCreateCustomerAsync(user, cancellationToken);

            // Adopt a live subscription to this plan that was created outside this API, rather
            // than charging the shopper twice for the same plan.
            var customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var liveSubscription = customerSubscriptions.FirstOrDefault(subscription =>
                IsSamePlan(subscription, plan) && !IsTerminal(subscription.State));

            if (liveSubscription is not null)
            {
                _logger.LogInformation("Customer {CustomerId} already has a live subscription to {PlanHandle}", customer.Id, plan.Handle);
                return Map(liveSubscription);
            }

            try
            {
                var created = await _maxio.CreateSubscriptionAsync(new MaxioCreateSubscription
                {
                    CustomerId = customer.Id,
                    ProductHandle = plan.Handle,
                    Reference = subscriptionReference
                }, cancellationToken);

                _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}", created.Id, customer.Id);
                return Map(created);
            }
            catch (MaxioApiException exception) when (IsWriteConflict(exception.StatusCode))
            {
                // A concurrent request on another instance may have won the race. Maxio
                // enforces reference uniqueness, so read back rather than report a failure.
                var raced = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (raced is not null)
                {
                    return Map(raced);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal);
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);

        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(Map).ToList();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var gate = _customerLocks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var (firstName, lastName) = DeriveName(user);
            var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName ?? $"{user.Id}@localhost" : user.Email;

            try
            {
                var created = await _maxio.CreateCustomerAsync(new MaxioCreateCustomer
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = email,
                    Reference = reference
                }, cancellationToken);

                _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}", created.Id, user.Id);
                return created;
            }
            catch (MaxioApiException exception) when (IsWriteConflict(exception.StatusCode))
            {
                // Maxio allows exactly one customer per reference. If two instances raced,
                // the losing request reads the winner's customer instead of creating a second.
                var raced = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
                if (raced is not null)
                {
                    return raced;
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var userName = principal.Identity?.Name;

        ApplicationUser? user = null;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            user = await _userManager.FindByIdAsync(userId);
        }

        if (user is null && !string.IsNullOrWhiteSpace(userName))
        {
            user = await _userManager.FindByNameAsync(userName);
        }

        return user ?? throw new SubscriptionAuthorizationException("The authenticated user could not be resolved.");
    }

    private static string CustomerReference(string userId) => $"eshoponweb:customer:{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshoponweb:subscription:{userId}:{planHandle}";

    private static bool IsWriteConflict(HttpStatusCode status) =>
        status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest or HttpStatusCode.Conflict;

    private static bool IsTerminal(string? state) =>
        state is not null && TerminalStates.Contains(state);

    private static bool IsSamePlan(MaxioSubscription subscription, MaxioProduct plan)
    {
        var product = subscription.Product;
        if (product is null)
        {
            return false;
        }

        return string.Equals(product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
            || (plan.Id != 0 && product.Id == plan.Id);
    }

    private static (string First, string Last) DeriveName(ApplicationUser user)
    {
        var localPart = (user.Email ?? user.UserName ?? "customer").Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        string Normalize(string value) =>
            string.IsNullOrWhiteSpace(value) ? string.Empty : char.ToUpperInvariant(value[0]) + value[1..];

        return (Normalize(parts.FirstOrDefault() ?? "eshop"), parts.Length > 1 ? Normalize(parts[1]) : "Customer");
    }

    private static SubscriptionDto Map(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = priceInCents,
            ProductPriceInCents = subscription.ProductPriceInCents,
            NextBillingDate = ParseDate(subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt),
            NextAssessmentAt = ParseDate(subscription.NextAssessmentAt),
            ActivatedAt = ParseDate(subscription.ActivatedAt),
            CanceledAt = ParseDate(subscription.CanceledAt),
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id ?? 0
        };
    }

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}
