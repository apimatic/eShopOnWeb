using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Default <see cref="IMaxioBillingService"/> implementation on top of the Maxio REST API.
///
/// Idempotency strategy:
///  - Customers: the eShopOnWeb Identity user id is used as the Maxio customer "reference".
///    Maxio enforces uniqueness of the reference, so "ensure customer" is a read-by-reference
///    followed by a create, with a re-read when the create loses a uniqueness race.
///  - Subscriptions: before creating, the customer's existing subscriptions are listed and a
///    subscription to the same plan in a non-terminal state is returned as-is.
/// </summary>
public sealed class MaxioBillingService : IMaxioBillingService
{
    /// <summary>
    /// Maxio subscription states that mean the subscription will not resume on its own
    /// (per Maxio's SubscriptionState model: end-of-life states). A subscription in any other
    /// state (active, trialing, past_due, paused, on_hold, ...) counts as an existing
    /// subscription for the same plan.
    /// </summary>
    private static readonly HashSet<string> TerminalSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    /// <summary>
    /// Payment collection method that allows subscription sign-up without a payment method on
    /// file (invoice-based collection). Verified against the Maxio sandbox.
    /// </summary>
    private const string RemittanceCollectionMethod = "remittance";

    private const string SiteCurrencyCacheKey = "maxio:site:currency";
    private static readonly TimeSpan SiteCurrencyCacheDuration = TimeSpan.FromHours(1);

    /// <summary>
    /// Per-customer gates that serialize the ensure-customer/check/create sequence within this
    /// process, so a double-clicked subscribe can never create two customers or two
    /// subscriptions. (Maxio enforces customer-reference uniqueness across processes, which
    /// the 422 re-read in <see cref="EnsureCustomerAsync"/> handles; subscription creation is
    /// not deduplicated by Maxio, hence the in-process gate. A multi-instance deployment would
    /// need a distributed lock here.)
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeLocks = new(StringComparer.Ordinal);

    private readonly MaxioHttpClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioHttpClient client,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await ResolveConfiguredProductFamilyAsync(cancellationToken);
        var products = await _client.ListProductsForFamilyAsync(family.Id, cancellationToken);
        var currency = await TryGetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .Select(product => new MaxioPlan
            {
                Id = product.Id,
                Handle = product.Handle ?? string.Empty,
                Name = product.Name ?? product.Handle ?? string.Empty,
                Description = product.Description,
                PriceInCents = product.PriceInCents ?? 0,
                Currency = currency,
                Interval = product.Interval ?? 0,
                IntervalUnit = product.IntervalUnit,
                RequireCreditCard = product.RequireCreditCard ?? false
            })
            .ToList();
    }

    public async Task<MaxioSubscribeResult> SubscribeAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CustomerReference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(request));
        }
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(request));
        }

        // Validate the plan before touching the customer, so an invalid handle never creates
        // side effects in Maxio.
        var plan = (await ListPlansAsync(cancellationToken))
            .FirstOrDefault(candidate => string.Equals(candidate.Handle, request.PlanHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new MaxioPlanNotFoundException(request.PlanHandle);
        }

        var subscribeGate = SubscribeLocks.GetOrAdd(request.CustomerReference, _ => new SemaphoreSlim(1, 1));
        await subscribeGate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(request, cancellationToken);

            var existingSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = existingSubscriptions.FirstOrDefault(subscription =>
                string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.Ordinal) &&
                (subscription.State is null || !TerminalSubscriptionStates.Contains(subscription.State)));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Customer {CustomerReference} already has subscription {SubscriptionId} (state {State}) for plan {PlanHandle}; returning it unchanged.",
                    request.CustomerReference, existing.Id, existing.State, plan.Handle);
                return new MaxioSubscribeResult(MapSubscription(existing), Created: false);
            }

            var created = await _client.CreateSubscriptionAsync(new MaxioNewSubscription
            {
                CustomerId = customer.Id,
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = RemittanceCollectionMethod
            }, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, created.State, customer.Id, plan.Handle);

            return new MaxioSubscribeResult(MapSubscription(created), Created: true);
        }
        finally
        {
            subscribeGate.Release();
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<MaxioSubscription>();
        }

        var customer = await _client.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed: no Maxio customer exists yet.
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioProductFamilyDto> ResolveConfiguredProductFamilyAsync(CancellationToken cancellationToken)
    {
        var handle = _settings.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: set Maxio:ProductFamilyHandle " +
                "(via user-secrets in Development, or Maxio__ProductFamilyHandle environment variables).");
        }

        var families = await _client.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, handle, StringComparison.Ordinal));

        if (family is null)
        {
            throw new InvalidOperationException(
                $"Product family '{handle}' (Maxio:ProductFamilyHandle) was not found on the configured Maxio site.");
        }

        return family;
    }

    private async Task<MaxioCustomerDto> EnsureCustomerAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken)
    {
        var existing = await _client.GetCustomerByReferenceAsync(request.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(new MaxioNewCustomer
            {
                Reference = request.CustomerReference,
                Email = request.Email,
                FirstName = request.FirstName,
                LastName = request.LastName,
                Description = $"eShopOnWeb user {request.CustomerReference}"
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // Maxio enforces reference uniqueness. A 422 here most likely means a concurrent
            // request created the customer first (double-click race); re-read to confirm.
            var raced = await _client.GetCustomerByReferenceAsync(request.CustomerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Maxio customer with reference {CustomerReference} was created concurrently; using the existing customer.",
                    request.CustomerReference);
                return raced;
            }
            throw;
        }
    }

    private async Task<string?> TryGetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCurrencyCacheKey, out string? cachedCurrency))
        {
            return cachedCurrency;
        }

        try
        {
            var site = await _client.GetSiteAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(site.Currency))
            {
                _cache.Set(SiteCurrencyCacheKey, site.Currency, SiteCurrencyCacheDuration);
                return site.Currency;
            }
        }
        catch (MaxioApiException ex)
        {
            // Currency is presentation metadata; don't fail plan listing over it.
            _logger.LogWarning(ex, "Could not read the Maxio site currency; plans will be listed without one.");
        }

        return null;
    }

    private static MaxioSubscription MapSubscription(MaxioSubscriptionDto dto) => new()
    {
        Id = dto.Id,
        State = dto.State ?? string.Empty,
        PlanHandle = dto.Product?.Handle,
        PlanName = dto.Product?.Name,
        PriceInCents = dto.ProductPriceInCents ?? dto.Product?.PriceInCents,
        Currency = dto.Currency,
        NextBillingDate = dto.NextAssessmentAt,
        CurrentPeriodStartedAt = dto.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = dto.CurrentPeriodEndsAt,
        CreatedAt = dto.CreatedAt,
        CancelAtEndOfPeriod = dto.CancelAtEndOfPeriod ?? false
    };
}