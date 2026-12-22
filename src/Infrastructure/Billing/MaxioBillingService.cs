using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Orchestrates Maxio (Billing API) subscription billing for eShopOnWeb shoppers:
/// lists plans from the configured product family, ensures one Maxio customer per
/// eShopOnWeb user (keyed by user id as the customer reference), and subscribes
/// users idempotently.
/// </summary>
public class MaxioBillingService : IMaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10; // Safety cap: 2000 records per listing.

    // Per-user serialization so a double-clicked subscribe button cannot race itself
    // into creating two customers or two subscriptions.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    // Maxio "End of Life" states (per the Billing API subscription state reference).
    // A subscription in one of these states does not block a new signup.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended",
        "on_hold"
    };

    private readonly MaxioApiClient _apiClient;
    private readonly MaxioSiteDirectory _siteDirectory;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioApiClient apiClient,
        MaxioSiteDirectory siteDirectory,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _siteDirectory = siteDirectory;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = _options.Value;
        options.EnsureBillingConfigured();

        var familyHandle = options.ProductFamilyHandle!;
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json" +
                       $"?per_page={PageSize}&page={page}";
            var items = await _apiClient.GetListAsync<MaxioProductItem>(path, cancellationToken);
            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan
                {
                    Id = product.Id,
                    Handle = product.Handle,
                    Name = product.Name ?? product.Handle ?? $"Plan {product.Id}",
                    Description = product.Description,
                    PriceInCents = product.PriceInCents,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit ?? string.Empty,
                    InitialChargeInCents = product.InitialChargeInCents,
                    RequireCreditCard = product.RequireCreditCard,
                    Taxable = product.Taxable
                });
            }

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        string userId,
        string userName,
        string? email,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required to subscribe.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle (plan) is required to subscribe.", nameof(productHandle));
        }

        _options.Value.EnsureBillingConfigured();

        var gate = UserLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userId, userName, email, cancellationToken);

            var reference = BuildSubscriptionReference(userId, productHandle);
            var lookupPath = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";

            var existing = await _apiClient.GetAsync<MaxioSubscriptionResponse>(lookupPath, cancellationToken);
            if (existing?.Subscription is { } existingSubscription && !IsEnded(existingSubscription.State))
            {
                _logger.LogInformation(
                    "Shopper {UserId} is already subscribed to plan '{PlanHandle}' (subscription {SubscriptionId}, state {State}); returning existing subscription.",
                    userId, productHandle, existingSubscription.Id, existingSubscription.State);
                return new SubscribeOutcome(MapSubscription(existingSubscription), created: false);
            }

            // If a previous subscription for this user/plan was canceled or otherwise
            // ended, the deterministic reference is taken; use a unique one so the
            // billing system does not reject the new signup.
            var newReference = existing is null
                ? reference
                : $"{reference}-{DateTime.UtcNow:yyyyMMddHHmmssfff}";

            // Subscriptions in this flow capture no card at signup, so they are created
            // with the site's invoice-style payment collection method ("remittance" on
            // Relationship Invoicing sites, "invoice" on legacy Statements sites).
            var paymentCollectionMethod = await _siteDirectory.GetSubscriptionPaymentCollectionMethodAsync(cancellationToken);

            MaxioSubscriptionDto created;
            try
            {
                var body = new
                {
                    subscription = new
                    {
                        product_handle = productHandle,
                        customer_id = customer.Id,
                        reference = newReference,
                        payment_collection_method = paymentCollectionMethod
                    }
                };

                created = (await _apiClient.PostAsync<MaxioSubscriptionResponse>("subscriptions.json", body, cancellationToken))?.Subscription
                    ?? throw new InvalidOperationException("The billing system did not return the created subscription.");
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Lost a race with a concurrent signup for the same shopper (or a
                // duplicate reference): re-read and return what now exists, if anything.
                var raced = await _apiClient.GetAsync<MaxioSubscriptionResponse>(lookupPath, cancellationToken);
                if (raced?.Subscription is { } racedSubscription && !IsEnded(racedSubscription.State))
                {
                    return new SubscribeOutcome(MapSubscription(racedSubscription), created: false);
                }

                throw;
            }

            _logger.LogInformation(
                "Shopper {UserId} subscribed to plan '{PlanHandle}' (subscription {SubscriptionId}).",
                userId, productHandle, created.Id);

            return new SubscribeOutcome(MapSubscription(created), created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required to list subscriptions.", nameof(userId));
        }

        _options.Value.EnsureBillingConfigured();

        var customer = await FindCustomerAsync(userId, cancellationToken);
        if (customer is null)
        {
            // The shopper has never subscribed; that is not an error.
            return Array.Empty<Subscription>();
        }

        var subscriptions = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"customers/{customer.Id}/subscriptions.json?per_page={PageSize}&page={page}";
            var items = await _apiClient.GetListAsync<MaxioSubscriptionItem>(path, cancellationToken);
            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Subscription is not null)
                {
                    subscriptions.Add(MapSubscription(item.Subscription));
                }
            }

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    /// <summary>
    /// Looks up the Maxio customer for the eShopOnWeb user by reference (the user id),
    /// creating the customer on first use. Maxio enforces reference uniqueness, so a
    /// duplicate-reference rejection is resolved by re-reading the customer.
    /// </summary>
    private async Task<MaxioCustomerDto> EnsureCustomerAsync(
        string userId,
        string userName,
        string? email,
        CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(userId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveNameParts(userName, email);
        var customerEmail = !string.IsNullOrWhiteSpace(email) ? email : userName;

        try
        {
            var body = new
            {
                customer = new
                {
                    first_name = firstName,
                    last_name = lastName,
                    email = customerEmail,
                    reference = userId
                }
            };

            var created = (await _apiClient.PostAsync<MaxioCustomerResponse>("customers.json", body, cancellationToken))?.Customer;
            if (created is null)
            {
                throw new InvalidOperationException("The billing system did not return the created customer.");
            }

            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.", created.Id, userId);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent request may have created the same customer; Maxio only
            // allows one customer per reference value.
            var raced = await FindCustomerAsync(userId, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioCustomerDto?> FindCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        var lookupPath = $"customers/lookup.json?reference={Uri.EscapeDataString(userId)}";
        var response = await _apiClient.GetAsync<MaxioCustomerResponse>(lookupPath, cancellationToken);
        return response?.Customer;
    }

    private static string BuildSubscriptionReference(string userId, string productHandle)
        => $"{userId}:{productHandle}";

    private static bool IsEnded(string? state)
        => state is not null && EndedStates.Contains(state);

    /// <summary>
    /// eShopOnWeb identities carry no separate first/last name, so derive deterministic,
    /// non-empty name parts from the account email (or user name): the local part becomes
    /// the first name and the domain (without TLD) the last name.
    /// </summary>
    private static (string FirstName, string LastName) DeriveNameParts(string userName, string? email)
    {
        var account = !string.IsNullOrWhiteSpace(email) ? email : userName;
        var parts = account.Split('@', 2);
        var firstName = parts[0];
        var lastName = parts.Length > 1 ? parts[1].Split('.')[0] : "User";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        if (string.IsNullOrWhiteSpace(lastName))
        {
            lastName = "User";
        }

        return (firstName, lastName);
    }

    private static Subscription MapSubscription(MaxioSubscriptionDto dto) => new()
    {
        Id = dto.Id,
        Reference = dto.Reference,
        State = dto.State ?? "unknown",
        PlanId = dto.Product?.Id,
        PlanHandle = dto.Product?.Handle,
        PlanName = dto.Product?.Name,
        PriceInCents = dto.ProductPriceInCents,
        CurrentPeriodEndsAt = dto.CurrentPeriodEndsAt,
        NextAssessmentAt = dto.NextAssessmentAt,
        CreatedAt = dto.CreatedAt,
        ActivatedAt = dto.ActivatedAt,
        CancelAtEndOfPeriod = dto.CancelAtEndOfPeriod
    };
}