using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Billing;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
/// Maxio is the billing system of record; this app holds no local subscription state.
///
/// Identity mapping: the authenticated shopper's username (their account name, which in
/// this app is their email address) is used as the Maxio customer "reference". The
/// reference is unique per Maxio site, which makes customer creation idempotent even
/// under concurrent double-clicks (Maxio rejects duplicate references with 422).
///
/// Idempotency note: subscribe calls for the same shopper are serialized in-process
/// (per-user semaphore) so a double-click returns the existing subscription instead of
/// racing to create a second one. For multi-instance deployments, Maxio's reference
/// uniqueness still protects customers; subscription-level cross-instance idempotency
/// would require Maxio duplicate-prevention support on subscription creation.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionBillingService
{
    // Subscription states after which re-subscribing to the same plan creates a new
    // subscription instead of returning the existing one (Maxio "end of life" states).
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "trial_ended", "failed_to_create"
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    private readonly MaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager,
        IAppLogger<MaxioSubscriptionService> logger)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured; cannot list subscription plans " +
                "(see src/PublicApi/README.md for the expected configuration keys).");
        }

        var products = await _apiClient
            .ListFamilyProductsAsync($"handle:{familyHandle}", cancellationToken)
            .ConfigureAwait(false);

        return products
            .OrderBy(p => p.PriceInCents)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(ClaimsPrincipal user, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A plan handle is required to subscribe.", nameof(productHandle));
        }

        var username = GetUsername(user);
        var lockKey = username.ToLowerInvariant();
        var userLock = UserLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var customer = await EnsureCustomerAsync(username, cancellationToken).ConfigureAwait(false);

            var existing = (await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(s => IsLive(s) &&
                                 string.Equals(s.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                _logger.LogInformation(
                    "Shopper '{Username}' already has subscription {SubscriptionId} to plan '{ProductHandle}'; returning existing subscription.",
                    username, existing.Id, productHandle);
                return new SubscriptionResult { Subscription = MapSubscription(existing), WasCreated = false };
            }

            var created = await _apiClient
                .CreateSubscriptionAsync(customer.Id, productHandle, _options.PaymentCollectionMethod, cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Created subscription {SubscriptionId} (state '{State}') for shopper '{Username}' on plan '{ProductHandle}'.",
                created.Id, created.State, username, productHandle);

            return new SubscriptionResult { Subscription = MapSubscription(created), WasCreated = true };
        }
        finally
        {
            userLock.Release();
            // Note: lock entries are intentionally not evicted. Evicting a semaphore
            // that a waiting request still holds a reference to would reintroduce the
            // very race this serialization prevents; the dictionary is bounded by the
            // number of distinct usernames seen by this process.
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var username = GetUsername(user);

        // Read-only: never create a billing customer as a side effect of listing.
        var customer = await _apiClient.LookupCustomerAsync(username, cancellationToken).ConfigureAwait(false);
        if (customer == null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _apiClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt)
            .Select(MapSubscription)
            .ToList();
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the shopper, keyed by their username as
    /// reference. Idempotent: an existing customer is returned as-is; a create that
    /// loses a race (Maxio 422 on duplicate reference) reconciles by re-looking up.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(string username, CancellationToken cancellationToken)
    {
        var existing = await _apiClient.LookupCustomerAsync(username, cancellationToken).ConfigureAwait(false);
        if (existing != null)
        {
            return existing;
        }

        var email = await ResolveEmailAsync(username, cancellationToken).ConfigureAwait(false);
        var (firstName, lastName) = DeriveNameParts(username);

        try
        {
            return await _apiClient.CreateCustomerAsync(username, email, firstName, lastName, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity &&
                                           ex.Errors.Any(e => e.Contains("unique", StringComparison.OrdinalIgnoreCase)))
        {
            // Another request created the customer between our lookup and create — reconcile.
            _logger.LogInformation("Maxio customer with reference '{Reference}' was created concurrently; re-looking up.", username);
            return await _apiClient.LookupCustomerAsync(username, cancellationToken).ConfigureAwait(false)
                   ?? throw ex;
        }
    }

    private async Task<string> ResolveEmailAsync(string username, CancellationToken cancellationToken)
    {
        try
        {
            var applicationUser = await _userManager.FindByNameAsync(username).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(applicationUser?.Email))
            {
                return applicationUser.Email;
            }
        }
        catch (Exception ex)
        {
            // Identity store problems shouldn't block billing; fall back to the username.
            _logger.LogWarning("Could not resolve email for user '{Username}' from the identity store; falling back to the username. Reason: {Reason}", username, ex.Message);
        }
        return username;
    }

    /// <summary>
    /// The identity token carries only the username (email address in this app); Maxio
    /// requires a first and last name on customers. Derive reasonable name parts from
    /// the local part and domain of the username.
    /// </summary>
    private static (string FirstName, string LastName) DeriveNameParts(string username)
    {
        var at = username.IndexOf('@');
        var localPart = at > 0 ? username[..at] : username;
        var domainPart = at > 0 ? username[(at + 1)..] : string.Empty;
        var domainLabel = domainPart.Length > 0 ? domainPart.Split('.')[0] : string.Empty;

        var firstName = Capitalize(localPart);
        var lastName = domainLabel.Length > 0 ? Capitalize(domainLabel) : "Subscriber";
        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string GetUsername(ClaimsPrincipal user)
    {
        var username = user.FindFirst(ClaimTypes.Name)?.Value
                       ?? user.FindFirst("unique_name")?.Value
                       ?? user.Identity?.Name;

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new UnauthorizedAccessException("The authenticated user's name could not be determined from the token.");
        }

        return username;
    }

    private static bool IsLive(MaxioSubscription subscription) =>
        !string.IsNullOrEmpty(subscription.State) && !TerminalStates.Contains(subscription.State);

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        Taxable = product.Taxable
    };

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionInfo
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            ProductHandle = product?.Handle,
            ProductName = product?.Name,
            PriceInCents = priceInCents,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            NextBillingAt = subscription.NextAssessmentAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            CustomerId = subscription.Customer?.Id ?? 0
        };
    }
}