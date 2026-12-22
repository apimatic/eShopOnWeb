using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="IMaxioSubscriptionService"/>.
///
/// Idempotency strategy (protects against double-clicks and retries):
///  - Customers are looked up by a deterministic "reference" derived from the eShopOnWeb
///    user name before being created (GET /customers/lookup.json). If a concurrent create
///    loses a reference-uniqueness race (422), the lookup is retried.
///  - Subscriptions are only created when the customer has no live subscription to the
///    requested plan already (checked via GET /customers/{id}/subscriptions.json).
///  - A per-customer semaphore serializes the ensure-customer/ensure-subscription flow
///    within this process.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user-";
    private static readonly HashSet<string> TerminatedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "cancelled",
        "expired",
        "purged"
    };

    private readonly MaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _customerLocks = new();

    public MaxioSubscriptionService(MaxioApiClient apiClient, IOptions<MaxioOptions> options)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        var path = $"/product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var response = await _apiClient.GetAsync<List<MaxioProductWrapperWire>>(path, cancellationToken).ConfigureAwait(false);

        var plans = response
            .Where(wrapper => wrapper.Product is not null)
            .Select(wrapper => wrapper.Product!)
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return plans;
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("User name is required to identify the Maxio customer.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A plan handle is required to subscribe.", nameof(productHandle));
        }

        var reference = BuildCustomerReference(userName);
        var semaphore = _customerLocks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var customer = await EnsureCustomerAsync(reference, userName, cancellationToken).ConfigureAwait(false);
            var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);

            var existing = subscriptions
                .Where(subscription => !IsTerminated(subscription))
                .FirstOrDefault(subscription =>
                    string.Equals(subscription.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                // Already subscribed (or a concurrent request created it first) — return it.
                return MapSubscription(existing);
            }

            var body = new MaxioCreateSubscriptionBody
            {
                Subscription =
                {
                    CustomerId = customer.Id,
                    ProductHandle = productHandle,
                    PaymentCollectionMethod = string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
                        ? MaxioOptions.DefaultPaymentCollectionMethod
                        : _options.PaymentCollectionMethod
                }
            };

            var created = await _apiClient
                .PostAsync<MaxioSubscriptionWrapperWire>("/subscriptions.json", body, cancellationToken)
                .ConfigureAwait(false);

            if (created.Subscription is null)
            {
                throw new MaxioApiException(500, Array.Empty<string>(), "Maxio returned a subscription response without a subscription object.");
            }

            return MapSubscription(created.Subscription);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("User name is required to identify the Maxio customer.", nameof(userName));
        }

        var reference = BuildCustomerReference(userName);

        // Read-only path: never create a customer implicitly. A user who has never
        // subscribed simply has no Maxio customer yet.
        var customer = await _apiClient
            .GetOrNullAsync<MaxioCustomerWrapperWire>($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken)
            .ConfigureAwait(false);

        if (customer?.Customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await GetCustomerSubscriptionsAsync(customer.Customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapSubscription)
            .ToList();
    }

    private async Task<MaxioCustomerWire> EnsureCustomerAsync(string reference, string userName, CancellationToken cancellationToken)
    {
        var existing = await _apiClient
            .GetOrNullAsync<MaxioCustomerWrapperWire>($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken)
            .ConfigureAwait(false);

        if (existing?.Customer is not null)
        {
            return existing.Customer;
        }

        var email = userName; // eShopOnWeb user names are e-mail addresses.
        var body = new MaxioCreateCustomerBody
        {
            Customer =
            {
                Email = email,
                FirstName = DeriveFirstName(email),
                LastName = "User",
                Reference = reference
            }
        };

        try
        {
            var created = await _apiClient
                .PostAsync<MaxioCustomerWrapperWire>("/customers.json", body, cancellationToken)
                .ConfigureAwait(false);

            if (created.Customer is null)
            {
                throw new MaxioApiException(500, Array.Empty<string>(), "Maxio returned a customer response without a customer object.");
            }

            return created.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // Lost a race creating the same reference — the customer exists; fetch it.
            var raced = await _apiClient
                .GetOrNullAsync<MaxioCustomerWrapperWire>($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken)
                .ConfigureAwait(false);

            if (raced?.Customer is not null)
            {
                return raced.Customer;
            }

            throw;
        }
    }

    private async Task<List<MaxioSubscriptionWire>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await _apiClient
            .GetAsync<List<MaxioSubscriptionWrapperWire>>($"/customers/{customerId}/subscriptions.json", cancellationToken)
            .ConfigureAwait(false);

        return response
            .Where(wrapper => wrapper.Subscription is not null)
            .Select(wrapper => wrapper.Subscription!)
            .ToList();
    }

    private static string BuildCustomerReference(string userName) =>
        CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    private static string DeriveFirstName(string email)
    {
        var at = email.IndexOf('@');
        var localPart = at > 0 ? email[..at] : email;
        return string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
    }

    private static bool IsTerminated(MaxioSubscriptionWire subscription) =>
        subscription.State is not null && TerminatedStates.Contains(subscription.State);

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"{MaxioOptions.SectionName}:ProductFamilyHandle is not configured. Set it via user-secrets or the Maxio__ProductFamilyHandle environment variable.");
        }

        return _options.ProductFamilyHandle!;
    }

    private static SubscriptionPlanDto MapPlan(MaxioProductWire product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable
    };

    private static SubscriptionDto MapSubscription(MaxioSubscriptionWire subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        ProductPriceInCents = subscription.ProductPriceInCents,
        CurrentBillingAmountInCents = subscription.CurrentBillingAmountInCents,
        Currency = subscription.Currency,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        TrialStartedAt = subscription.TrialStartedAt,
        TrialEndedAt = subscription.TrialEndedAt,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        CreatedAt = subscription.CreatedAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        Plan = subscription.Product is null ? null : MapPlan(subscription.Product),
        CustomerEmail = subscription.Customer?.Email,
        CustomerId = subscription.Customer?.Id
    };
}