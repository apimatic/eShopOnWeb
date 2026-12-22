using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Default <see cref="ISubscriptionService"/> implementation.
///
/// Identity mapping: each eShopOnWeb user maps to one Maxio customer whose reference is
/// "eshop-user-{identityUserId}", and each user+plan pair maps to one Maxio subscription
/// whose reference is "eshop-sub-{identityUserId}-{planHandle}". Because Maxio enforces
/// reference uniqueness, a double-clicked or retried Subscribe never creates a second
/// customer or subscription: the flow looks the reference up first and treats a lost
/// create race (HTTP 422) as success by re-reading the resource.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    public const string CustomerReferencePrefix = "eshop-user-";
    public const string SubscriptionReferencePrefix = "eshop-sub-";

    private const int HttpStatusUnprocessableEntity = 422;

    private readonly IMaxioBillingClient _maxio;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient maxio,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio ?? throw new ArgumentNullException(nameof(maxio));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamily = RequireProductFamilyHandle();

        var products = await _maxio.ListProductsAsync(productFamily, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(CancellationToken cancellationToken = default)
    {
        var productFamily = RequireProductFamilyHandle();

        var components = await _maxio.ListComponentsAsync(productFamily, cancellationToken);

        return components.Where(component => !component.Archived).ToList();
    }

    public async Task<SubscriptionOutcome> SubscribeAsync(
        string userName,
        string? planHandle,
        IReadOnlyList<SubscriptionComponentSelection>? components,
        CancellationToken cancellationToken = default)
    {
        var user = await ResolveUserAsync(userName, cancellationToken);
        var customer = await _maxio.EnsureCustomerAsync(BuildCustomerDraft(user), cancellationToken);

        var productFamily = RequireProductFamilyHandle();
        var resolvedPlanHandle = await ResolvePlanHandleAsync(planHandle, productFamily, cancellationToken);
        var componentAllocations = await ResolveComponentAllocationsAsync(productFamily, components, cancellationToken);

        var subscriptionReference = $"{SubscriptionReferencePrefix}{user.Id}-{resolvedPlanHandle}";

        // Idempotency: return the existing subscription for this user+plan, if any.
        var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Subscription {SubscriptionReference} already exists (Maxio id {SubscriptionId}); returning the existing subscription.",
                subscriptionReference, existing.Id);

            return new SubscriptionOutcome { Created = false, Subscription = existing };
        }

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(new MaxioSubscriptionDraft
            {
                ProductHandle = resolvedPlanHandle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                Components = componentAllocations,
            }, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionReference} (Maxio id {SubscriptionId}, state {State}) for customer {CustomerId}.",
                subscriptionReference, created.Id, created.State, customer.Id);

            return new SubscriptionOutcome { Created = true, Subscription = created };
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusUnprocessableEntity)
        {
            // Lost a race with a concurrent subscribe carrying the same deterministic reference.
            _logger.LogDebug(
                "Subscription creation for {SubscriptionReference} was rejected (422); re-reading the subscription.",
                subscriptionReference);

            var raced = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (raced is not null)
            {
                return new SubscriptionOutcome { Created = false, Subscription = raced };
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var user = await ResolveUserAsync(userName, cancellationToken);

        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReferencePrefix + user.Id, cancellationToken);
        if (customer is null)
        {
            // The user has never enrolled; reading subscriptions must not create anything.
            return Array.Empty<MaxioSubscription>();
        }

        return await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    private async Task<ApplicationUser> ResolveUserAsync(string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionUserNotFoundException("The access token does not contain a user name claim.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new SubscriptionUserNotFoundException($"The user '{userName}' from the access token was not found.");
        }

        return user;
    }

    private static MaxioCustomerDraft BuildCustomerDraft(ApplicationUser user)
    {
        var userName = user.UserName ?? user.Email ?? "eshop-user";
        var (firstName, lastName) = DeriveName(userName);
        var email = user.Email ?? (user.UserName?.Contains('@') == true ? user.UserName : null);

        return new MaxioCustomerDraft
        {
            Reference = CustomerReferencePrefix + user.Id,
            Email = email,
            FirstName = firstName,
            LastName = lastName,
            Organization = "eShopOnWeb",
        };
    }

    /// <summary>
    /// Maxio requires non-blank first and last names. eShopOnWeb identities only carry a
    /// user name (typically an email address), so the name is derived from its local part:
    /// split on '.', '_', '-' or ' ' — the first segment is the first name, the remainder
    /// the last name, or "Subscriber" when there is no remainder.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(string userName)
    {
        var localPart = userName.Contains('@') ? userName.Split('@')[0] : userName;
        var parts = localPart.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? string.Join(" ", parts[1..]) : "Subscriber";

        return (firstName, lastName);
    }

    private async Task<string> ResolvePlanHandleAsync(string? requestedPlanHandle, string productFamily, CancellationToken cancellationToken)
    {
        var planHandle = requestedPlanHandle?.Trim();
        if (!string.IsNullOrEmpty(planHandle))
        {
            return planHandle;
        }

        planHandle = _options.DefaultProductHandle?.Trim();
        if (!string.IsNullOrEmpty(planHandle))
        {
            return planHandle;
        }

        // No explicit plan and no configured default: accept the request only when the
        // family contains exactly one plan, so "subscribe" is unambiguous.
        var plans = (await _maxio.ListProductsAsync(productFamily, cancellationToken))
            .Where(product => product.ArchivedAt is null)
            .ToList();

        if (plans.Count == 1)
        {
            return plans[0].Handle
                ?? throw new SubscriptionValidationException([$"The only plan in product family '{productFamily}' has no handle."]);
        }

        throw new SubscriptionValidationException(plans.Count == 0
            ? [$"No plan handle was supplied and product family '{productFamily}' has no available plans. Pass planHandle in the request or set Maxio:DefaultProductHandle."]
            : [$"planHandle is required: product family '{productFamily}' has {plans.Count} plans ({string.Join(", ", plans.Select(plan => plan.Handle))}). Pass planHandle in the request or set Maxio:DefaultProductHandle."]);
    }

    private async Task<IReadOnlyList<MaxioComponentAllocation>?> ResolveComponentAllocationsAsync(
        string productFamily,
        IReadOnlyList<SubscriptionComponentSelection>? components,
        CancellationToken cancellationToken)
    {
        if (components is null || components.Count == 0)
        {
            return null;
        }

        var familyComponents = await _maxio.ListComponentsAsync(productFamily, cancellationToken);
        var allocations = new List<MaxioComponentAllocation>();

        foreach (var requested in components)
        {
            var handle = requested.Handle?.Trim();
            if (string.IsNullOrEmpty(handle))
            {
                throw new SubscriptionValidationException(["Each component requires a handle."]);
            }

            var component = familyComponents.FirstOrDefault(candidate =>
                !candidate.Archived && string.Equals(candidate.Handle, handle, StringComparison.OrdinalIgnoreCase));

            if (component is null)
            {
                var available = string.Join(", ", familyComponents.Where(candidate => !candidate.Archived).Select(candidate => candidate.Handle));
                throw new SubscriptionValidationException(
                    [$"Unknown component handle '{handle}'. Available components in product family '{productFamily}': {available}."]);
            }

            if (allocations.Any(allocation => allocation.ComponentId == component.Id))
            {
                continue; // Duplicate request for the same component; keep the first allocation.
            }

            allocations.Add(component.Kind switch
            {
                "metered_component" => new MaxioComponentAllocation
                {
                    ComponentId = component.Id,
                    UnitBalance = RequirePositiveQuantity(requested, handle),
                },
                "quantity_based_component" => new MaxioComponentAllocation
                {
                    ComponentId = component.Id,
                    AllocatedQuantity = RequirePositiveQuantity(requested, handle),
                },
                "on_off_component" => new MaxioComponentAllocation
                {
                    ComponentId = component.Id,
                    Enabled = true,
                },
                _ => throw new SubscriptionValidationException(
                    [$"Component '{handle}' has unsupported kind '{component.Kind ?? "(unknown)"}'."]),
            });
        }

        return allocations;
    }

    private static decimal RequirePositiveQuantity(SubscriptionComponentSelection requested, string handle)
    {
        if (requested.Quantity is null or <= 0)
        {
            throw new SubscriptionValidationException(
                [$"Component '{handle}' requires a positive quantity at signup."]);
        }

        return requested.Quantity.Value;
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured; it identifies which product family (plan catalog) the subscriptions are drawn from.");
        }

        return _options.ProductFamilyHandle.Trim();
    }
}