using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb subscription flow against Maxio Advanced Billing:
/// plan discovery, idempotent customer provisioning, and idempotent enrollment.
/// </summary>
public class MaxioSubscriptionService
{
    /// <summary>
    /// Prefix for the Maxio customer <c>reference</c> that maps an eShopOnWeb user to
    /// their Maxio customer. The reference is unique per Maxio site (per the spec's
    /// Create Customer endpoint), which is what makes provisioning idempotent.
    /// </summary>
    public const string CustomerReferencePrefix = "eshoponweb:";

    /// <summary>
    /// Subscription states that are considered "ended". A subscription in any other
    /// state counts as an existing enrollment for idempotency purposes (see
    /// Subscription-State.yaml in the Maxio spec).
    /// </summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "trial_ended",
        "failed_to_create"
    };

    private static readonly TimeSpan ProductFamilyCacheDuration = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Payment collection method used when enrolling shoppers (Collection-Method.yaml
    /// in the Maxio spec: "automatic", "remittance", "prepaid"). The eShopOnWeb
    /// subscribe flow captures no card details, and the configured Maxio site rejects
    /// "automatic" signups whose balance has no payment method on file, so enrollments
    /// use "remittance" (invoice-based collection), which the spec supports for
    /// card-free signups and which still produces a real active subscription with a
    /// renewal schedule (current_period_ends_at / next_assessment_at).
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    /// <summary>Serializes subscribe attempts per customer reference so double-clicks cannot race.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeLocks = new();

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    /// <summary>
    /// The eShopOnWeb user name of the current caller, taken from the JWT-authenticated
    /// HttpContext. Returns null when there is no ambient request identity.
    /// </summary>
    private string? CurrentUserName =>
        SubscriptionUser.GetUserName(_httpContextAccessor.HttpContext?.User);

    /// <summary>
    /// Uses the supplied token when one is given, otherwise the request's abort token
    /// so cancelled requests stop hitting the Maxio API.
    /// </summary>
    private CancellationToken ResolveCancellationToken(CancellationToken cancellationToken) =>
        cancellationToken == default
            ? _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None
            : cancellationToken;

    /// <summary>Lists the subscribable plans (products) in the configured Maxio product family.</summary>
    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken = ResolveCancellationToken(cancellationToken);
        var products = await GetFamilyProductsAsync(cancellationToken);
        return products.Select(MapPlan).ToList();
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user and enrolls them in the
    /// requested plan. Idempotent: an existing non-ended subscription to the same plan
    /// is returned instead of creating a duplicate (both for double-clicks and replays).
    /// </summary>
    /// <param name="productHandle">Optional plan handle; when null, <paramref name="productId"/> or the first plan is used.</param>
    /// <param name="productId">Optional plan id; used only when <paramref name="productHandle"/> is null.</param>
    /// <param name="userName">
    /// The eShopOnWeb user name. When null, it is taken from the JWT-authenticated
    /// HttpContext (the normal path for the HTTP endpoints).
    /// </param>
    public async Task<SubscriptionResult> SubscribeAsync(string? productHandle, int? productId,
        string? userName = null, CancellationToken cancellationToken = default)
    {
        cancellationToken = ResolveCancellationToken(cancellationToken);

        var resolvedUserName = userName ?? CurrentUserName;
        if (string.IsNullOrWhiteSpace(resolvedUserName))
        {
            throw new UserNotFoundException("(no authenticated user)");
        }

        userName = resolvedUserName;

        var products = await GetFamilyProductsAsync(cancellationToken);
        var plan = ResolvePlan(products, productHandle, productId);

        var appUser = await _userManager.FindByNameAsync(userName)
            ?? throw new UserNotFoundException(userName);

        var customerReference = CustomerReferencePrefix + userName;

        // Serialize concurrent attempts for the same user so a double-click cannot
        // create two customers or two subscriptions (the Maxio-side checks below are
        // the second line of defense).
        var gate = SubscribeLocks.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken)
                ?? await CreateCustomerAsync(appUser, customerReference, cancellationToken);

            _logger.LogDebug("Maxio customer {CustomerId} resolved for eShopOnWeb user {UserName}.", customer.Id, userName);

            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = subscriptions
                .FirstOrDefault(s => !IsEnded(s.State) && MatchesPlan(s, plan));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "User {UserName} already has live subscription {SubscriptionId} to plan {Handle}; returning the existing subscription.",
                    userName, existing.Id, plan.Handle);
                return new SubscriptionResult(MapSubscription(existing), Created: false);
            }

            var created = await _client.CreateSubscriptionAsync(plan.Handle!, customer.Id,
                $"{customerReference}{plan.Handle}", PaymentCollectionMethod, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for user {UserName} on plan {Handle}.",
                created.Id, created.State, userName, plan.Handle);

            return new SubscriptionResult(MapSubscription(created), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lists all Maxio subscriptions for the eShopOnWeb user. Returns an empty list
    /// when the user has no Maxio customer yet (they have never subscribed).
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string? userName = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken = ResolveCancellationToken(cancellationToken);

        var resolvedUserName = userName ?? CurrentUserName;
        if (string.IsNullOrWhiteSpace(resolvedUserName))
        {
            throw new UserNotFoundException("(no authenticated user)");
        }

        var customer = await _client.GetCustomerByReferenceAsync(CustomerReferencePrefix + resolvedUserName, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapSubscription)
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioNotConfiguredException(
                "Maxio:ProductFamilyHandle is not configured; cannot resolve subscription plans (env MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        var cacheKey = $"maxio:product-family-id:{familyHandle}";
        var productFamilyId = await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ProductFamilyCacheDuration;

            var families = await _client.ListProductFamiliesAsync(cancellationToken);
            var family = families.FirstOrDefault(f =>
                    string.Equals(f.Handle, familyHandle, StringComparison.OrdinalIgnoreCase) && f.ArchivedAt is null)
                ?? throw new MaxioNotConfiguredException(
                    $"Product family '{familyHandle}' was not found (or is archived) on the configured Maxio site.");

            _logger.LogInformation("Resolved Maxio product family '{Handle}' to id {Id}.", familyHandle, family.Id);
            return family.Id;
        });

        var products = await _client.ListProductsForProductFamilyAsync(productFamilyId, cancellationToken);
        return products.Where(p => p.ArchivedAt is null).ToList();
    }

    private static MaxioProduct ResolvePlan(IReadOnlyList<MaxioProduct> products, string? productHandle, int? productId)
    {
        if (!string.IsNullOrWhiteSpace(productHandle))
        {
            return products.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new MaxioPlanNotFoundException(productHandle);
        }

        if (productId.HasValue)
        {
            return products.FirstOrDefault(p => p.Id == productId.Value)
                ?? throw new MaxioPlanNotFoundException(productId.Value.ToString(CultureInfo.InvariantCulture));
        }

        // No plan specified: default to the first plan in the family.
        return products.FirstOrDefault()
            ?? throw new MaxioPlanNotFoundException("(the configured product family contains no plans)");
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser appUser, string customerReference,
        CancellationToken cancellationToken)
    {
        var email = !string.IsNullOrWhiteSpace(appUser.Email) ? appUser.Email : appUser.UserName ?? appUser.Id;
        var (firstName, lastName) = SplitName(email);

        var customer = await _client.CreateCustomerAsync(customerReference, firstName, lastName, email, cancellationToken);

        _logger.LogInformation("Created Maxio customer {CustomerId} (reference {Reference}) for eShopOnWeb user {UserName}.",
            customer.Id, customerReference, appUser.UserName);

        return customer;
    }

    /// <summary>
    /// IdentityUser carries no name fields, so derive a reasonable first/last name
    /// from the email local part (Maxio requires non-blank first and last names).
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '-', '_', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(TitleCase)
            .Where(part => part.Length > 0)
            .ToList();

        var firstName = parts.Count > 0 ? parts[0] : "eShop";
        var lastName = parts.Count > 1 ? string.Join(" ", parts.Skip(1)) : "Subscriber";
        return (firstName, lastName);
    }

    private static string TitleCase(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

    private static bool IsEnded(string? state) =>
        state is not null && EndedStates.Contains(state);

    private static bool MatchesPlan(MaxioSubscription subscription, MaxioProduct plan) =>
        subscription.Product is not null &&
        (subscription.Product.Id == plan.Id ||
         (!string.IsNullOrWhiteSpace(subscription.Product.Handle) &&
          string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)));

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Name = product.Name,
        Handle = product.Handle,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        FormattedPrice = (product.PriceInCents / 100m).ToString("0.00", CultureInfo.InvariantCulture),
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        ProductId = subscription.Product?.Id,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt,
        ExpiresAt = subscription.ExpiresAt,
        CustomerId = subscription.Customer?.Id,
        CustomerReference = subscription.Customer?.Reference
    };
}

/// <summary>
/// Result of a subscribe operation: the subscription plus whether it was newly
/// created in this call (false when an existing live subscription was returned).
/// </summary>
public record SubscriptionResult(SubscriptionDto Subscription, bool Created);