using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// The authenticated eShopOnWeb shopper performing subscription operations.
/// </summary>
internal sealed record ShopperContext(string Username, string Email);

/// <summary>
/// Default implementation of <see cref="IMaxioSubscriptionService"/>.
///
/// Design notes:
/// - Maxio Advanced Billing is the system of record. No local database rows are
///   written for subscriptions, so the integration keeps working across app
///   restarts and regardless of the database provider.
/// - Customers are keyed by a deterministic Maxio reference ("eshop:{username}")
///   and subscriptions by "eshop:{username}:{productHandle}". Maxio enforces
///   reference uniqueness per site, which — combined with the pre-create check
///   below — makes subscribe idempotent even for concurrent double-clicks.
/// - The flow captures no payment method, so the first charge is deferred to the
///   end of the first billing period via next_billing_at. Maxio rejects
///   immediate-charge signups that have no payment method on file (422).
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string CustomerReferencePrefix = "eshop:";
    private const string DefaultCustomerLastName = "Customer";

    // Subscription states after which a plan can be subscribed to again.
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired"
    };

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager,
        IAppLogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<SubscriptionPlanList> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await GetConfiguredProductFamilyAsync(cancellationToken).ConfigureAwait(false);
        var products = await _client.ListProductsAsync(family.Id, cancellationToken).ConfigureAwait(false);

        var plans = products
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation("Loaded {PlanCount} subscription plans from Maxio product family {FamilyHandle}.", plans.Count, family.Handle);

        return new SubscriptionPlanList(family.Handle ?? _options.ProductFamilyHandle ?? string.Empty, family.Name, plans);
    }

    public async Task<SubscriptionSignupResult> SubscribeAsync(
        string username,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken = default)
    {
        var shopper = await ResolveShopperAsync(username, cancellationToken).ConfigureAwait(false);

        var family = await GetConfiguredProductFamilyAsync(cancellationToken).ConfigureAwait(false);
        var product = await ResolveProductAsync(family, planHandle, planId, cancellationToken).ConfigureAwait(false);

        var customer = await EnsureCustomerAsync(shopper, cancellationToken).ConfigureAwait(false);

        // Idempotency: never subscribe the same shopper to the same plan twice
        // while an existing subscription is still live.
        var existing = await FindExistingSubscriptionAsync(customer.Id, product, shopper.Username, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Shopper {Username} already has subscription {SubscriptionId} ({State}) for plan {PlanHandle}; returning it instead of creating a duplicate.",
                shopper.Username, existing.Id, existing.State, product.Handle);

            return new SubscriptionSignupResult(MapSubscription(existing), Created: false);
        }

        var subscriptionReference = BuildSubscriptionReference(shopper.Username, product.Handle);

        try
        {
            var created = await _client.CreateSubscriptionAsync(
                BuildSubscriptionRequest(customer.Id, product, subscriptionReference),
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} ({State}) for shopper {Username} on plan {PlanHandle}.",
                created.Id, created.State, shopper.Username, product.Handle);

            return new SubscriptionSignupResult(MapSubscription(created), Created: true);
        }
        catch (MaxioApiException exception) when (IsReferenceTakenError(exception))
        {
            // The deterministic reference is already taken. Two cases:
            //  1. A concurrent duplicate request won the race — return its subscription.
            //  2. The shopper previously subscribed and the old (canceled/expired)
            //     subscription still holds the reference — subscribe again without one.
            var raced = await FindExistingSubscriptionAsync(customer.Id, product, shopper.Username, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Concurrent subscribe detected for shopper {Username} and plan {PlanHandle}; returning existing subscription {SubscriptionId}.",
                    shopper.Username, product.Handle, raced.Id);

                return new SubscriptionSignupResult(MapSubscription(raced), Created: false);
            }

            _logger.LogInformation(
                "Subscription reference {Reference} is held by a terminal subscription for shopper {Username}; creating a new subscription without a reference.",
                subscriptionReference, shopper.Username);

            var recreated = await _client.CreateSubscriptionAsync(
                BuildSubscriptionRequest(customer.Id, product, reference: null),
                cancellationToken).ConfigureAwait(false);

            return new SubscriptionSignupResult(MapSubscription(recreated), Created: true);
        }
    }

    public async Task<MySubscriptions> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        var shopper = await ResolveShopperAsync(username, cancellationToken).ConfigureAwait(false);

        var customer = await _client.FindCustomerByReferenceAsync(BuildCustomerReference(shopper.Username), cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            // The shopper has never subscribed — there is no Maxio customer yet.
            return new MySubscriptions(CustomerReference: null, CustomerEmail: null, Array.Empty<UserSubscription>());
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);

        var mapped = subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();

        return new MySubscriptions(customer.Reference, customer.Email, mapped);
    }

    /// <summary>
    /// Maps the JWT user name to the shopper context used for Maxio lookups.
    /// The email comes from the eShopOnWeb identity store; when the account is
    /// no longer resolvable, the user name (which is an email address in the
    /// seeded catalog) is used as the fallback.
    /// </summary>
    private async Task<ShopperContext> ResolveShopperAsync(string username, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("The authenticated user name is required.", nameof(username));
        }

        var applicationUser = await _userManager.FindByNameAsync(username).ConfigureAwait(false);
        var email = applicationUser?.Email ?? applicationUser?.UserName ?? username;

        return new ShopperContext(username, email);
    }

    private async Task<MaxioProductFamily> GetConfiguredProductFamilyAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException(
                $"The Maxio integration is not configured. Set '{MaxioOptions.ConfigurationSectionName}:ProductFamilyHandle' (e.g. via .NET user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable).");
        }

        var family = await _client.FindProductFamilyByHandleAsync(familyHandle, cancellationToken).ConfigureAwait(false);
        if (family is null)
        {
            throw new MaxioConfigurationException(
                $"Product family '{familyHandle}' was not found on the configured Maxio site. Check '{MaxioOptions.ConfigurationSectionName}:ProductFamilyHandle' and '{MaxioOptions.ConfigurationSectionName}:Subdomain'.");
        }

        return family;
    }

    private async Task<MaxioProduct> ResolveProductAsync(
        MaxioProductFamily family,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            var products = await _client.ListProductsAsync(family.Id, cancellationToken).ConfigureAwait(false);
            var match = products.FirstOrDefault(product =>
                string.Equals(product.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

            if (match is null || match.ArchivedAt is not null)
            {
                throw new SubscriptionPlanNotFoundException(
                    $"Subscription plan '{planHandle}' was not found in product family '{family.Handle}'.");
            }

            return match;
        }

        if (planId is int id)
        {
            var product = await _client.GetProductAsync(id, cancellationToken).ConfigureAwait(false);
            if (product is null)
            {
                throw new SubscriptionPlanNotFoundException($"Subscription plan with id {id} was not found.");
            }

            if (product.ArchivedAt is not null)
            {
                throw new SubscriptionPlanNotFoundException($"Subscription plan '{product.Handle}' is archived and cannot be subscribed to.");
            }

            var belongsToFamily = product.ProductFamily is not null
                ? product.ProductFamily.Id == family.Id
                : (await _client.ListProductsAsync(family.Id, cancellationToken).ConfigureAwait(false)).Any(candidate => candidate.Id == id);

            if (!belongsToFamily)
            {
                throw new SubscriptionPlanNotFoundException(
                    $"Subscription plan with id {id} does not belong to product family '{family.Handle}'.");
            }

            return product;
        }

        throw new ArgumentException("Either a plan handle or a plan id must be provided to subscribe.", nameof(planHandle));
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ShopperContext shopper, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(shopper.Username);

        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _client.CreateCustomerAsync(new MaxioCustomerRequest
            {
                FirstName = DeriveFirstName(shopper),
                // Maxio requires a last name (or company) on every customer.
                LastName = DefaultCustomerLastName,
                Email = shopper.Email,
                Reference = reference
            }, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId} with reference {Reference}.", customer.Id, reference);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            // Lost a race with a concurrent signup: Maxio references are unique
            // per site, so the duplicate-create failure means the customer now exists.
            var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                throw;
            }

            _logger.LogInformation("Maxio customer with reference {Reference} was created concurrently; reusing customer {CustomerId}.", reference, existing.Id);
            customer = existing;
        }

        return customer;
    }

    private async Task<MaxioSubscription?> FindExistingSubscriptionAsync(
        int customerId,
        MaxioProduct product,
        string username,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken).ConfigureAwait(false);

        var existing = subscriptions.FirstOrDefault(subscription =>
            subscription.Product?.Id == product.Id && !IsTerminalState(subscription.State));

        if (existing is not null)
        {
            return existing;
        }

        // Safety net: the deterministic subscription reference pins this
        // shopper + plan combination even if the list response is surprising.
        var reference = BuildSubscriptionReference(username, product.Handle);
        var byReference = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (byReference is not null && !IsTerminalState(byReference.State))
        {
            return byReference;
        }

        return null;
    }

    private static MaxioSubscriptionRequest BuildSubscriptionRequest(int customerId, MaxioProduct product, string? reference)
    {
        return new MaxioSubscriptionRequest
        {
            CustomerId = customerId,
            ProductId = product.Id,
            Reference = reference,
            // No payment method is captured by this flow. Deferring the first
            // charge to the end of the first billing period lets Maxio create
            // the subscription without collecting payment at signup.
            NextBillingAt = ComputeFirstBillingDate(product)
        };
    }

    private static DateTimeOffset ComputeFirstBillingDate(MaxioProduct product)
    {
        var interval = product.Interval is int value && value > 0 ? value : 1;
        var unit = (product.IntervalUnit ?? "month").Trim().ToLowerInvariant();

        return unit switch
        {
            "year" => DateTimeOffset.UtcNow.AddYears(interval),
            "week" => DateTimeOffset.UtcNow.AddDays(7 * interval),
            "day" => DateTimeOffset.UtcNow.AddDays(interval),
            _ => DateTimeOffset.UtcNow.AddMonths(interval)
        };
    }

    private static string BuildCustomerReference(string username) => $"{CustomerReferencePrefix}{username}";

    private static string BuildSubscriptionReference(string username, string? productHandle)
        => productHandle is null
            ? BuildCustomerReference(username)
            : $"{CustomerReferencePrefix}{username}:{productHandle}";

    private static string DeriveFirstName(ShopperContext shopper)
    {
        var email = shopper.Email ?? string.Empty;
        var firstName = email.Contains('@')
            ? email.Split('@')[0]
            : (string.IsNullOrWhiteSpace(shopper.Username) ? string.Empty : shopper.Username);

        return string.IsNullOrWhiteSpace(firstName) ? DefaultCustomerLastName : firstName;
    }

    private static bool IsTerminalState(string? state) =>
        state is not null && TerminalStates.Contains(state);

    private static bool IsReferenceTakenError(MaxioApiException exception) =>
        exception.StatusCode == 422 &&
        exception.Errors.Any(error => error.Contains("must be unique", StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new(
        product.Id,
        product.Handle ?? string.Empty,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit,
        product.Taxable);

    private UserSubscription MapSubscription(MaxioSubscription subscription)
    {
        if (subscription.Product is null)
        {
            throw new MaxioApiException(502, new[] { $"Maxio subscription {subscription.Id} did not include its product." });
        }

        return new UserSubscription(
            subscription.Id,
            subscription.State ?? "unknown",
            subscription.Reference,
            subscription.CreatedAt,
            subscription.NextAssessmentAt,
            MapPlan(subscription.Product));
    }
}