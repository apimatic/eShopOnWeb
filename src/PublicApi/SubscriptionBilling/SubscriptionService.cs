using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Orchestrates the subscribe flow against Maxio. Maxio remains the system of record:
/// references are the only mapping stored by eShopOnWeb, so no database migration is needed.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-onweb:";
    private const string SubscriptionReferencePrefix = "eshop-sub:";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly IMaxioApiClient _client;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly string _familyHandle;

    public SubscriptionService(
        IMaxioApiClient client,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _cache = cache;
        _logger = logger;
        _familyHandle = settings.Value.ProductFamilyHandle;
    }

    public async Task<SubscriptionCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:plans:{_familyHandle}";
        if (_cache.TryGetValue(cacheKey, out SubscriptionCatalog? cached) && cached is not null)
        {
            return Clone(cached);
        }

        // Fetch both in parallel: the site supplies the presentation currency and the
        // payment-collection mode used for card-less subscriptions.
        var productsTask = _client.ListProductsAsync(cancellationToken);
        var siteTask = _client.GetSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var site = siteTask.Result;
        var currency = site?.Currency;
        // Documented enum values: remittance for Relationship Invoicing sites, invoice for
        // legacy Statements sites. "automatic" would require a payment profile on file.
        var paymentCollectionMethod = site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";

        var catalog = new SubscriptionCatalog
        {
            Currency = currency,
            Plans = productsTask.Result
                .Where(product => product.ArchivedAt is null && !product.RequireCreditCard)
                .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
                .Where(product => product.ProductFamily is null ||
                                  product.ProductFamily.Handle is null ||
                                  string.Equals(product.ProductFamily.Handle, _familyHandle, StringComparison.OrdinalIgnoreCase))
                .OrderBy(product => product.PriceInCents)
                .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
                .Select(product => new SubscriptionPlanDto
                {
                    Handle = product.Handle!,
                    Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
                    Description = product.Description,
                    PriceInCents = product.PriceInCents,
                    Price = product.PriceInCents / 100m,
                    Currency = currency,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit ?? string.Empty,
                    PaymentCollectionMethod = paymentCollectionMethod
                })
                .ToList()
        };

        _cache.Set(cacheKey, catalog, CatalogCacheDuration);
        return Clone(catalog);
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(plan));
        }

        var customerReference = CustomerReference(user.Id);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);

        var customerSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var prefix = SubscriptionPrefix(user.Id, plan.Handle);
        var matching = customerSubscriptions
            .Where(subscription => IsOwnSubscription(subscription, prefix))
            .OrderBy(subscription => subscription.Id)
            .ToList();

        var active = matching.FirstOrDefault(subscription => !IsTerminal(subscription.State));
        if (active is not null)
        {
            return new SubscriptionResult
            {
                Subscription = MapSubscription(active, plan.Name, plan.Currency),
                AlreadySubscribed = true
            };
        }

        var attempt = matching.Count + 1;
        var reference = attempt == 1 ? prefix : $"{prefix}:{attempt}";

        // Maxio's uniqueness_token rejects an identical request repeated within 60 minutes.
        // Here it is derived from the deterministic subscription identity, so two concurrent
        // clicks share it and the second cannot create a duplicate subscription.
        var request = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionAttributes
            {
                CustomerId = customer.Id,
                ProductHandle = plan.Handle,
                Reference = reference,
                PaymentCollectionMethod = string.IsNullOrWhiteSpace(plan.PaymentCollectionMethod)
                    ? "remittance"
                    : plan.PaymentCollectionMethod
            },
            UniquenessToken = CreateUniquenessToken(reference)
        };

        try
        {
            var created = await _client.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} ({State}) for eShopOnWeb user {UserId} on plan {PlanHandle}",
                created.Id, created.State, user.Id, plan.Handle);
            return new SubscriptionResult
            {
                Subscription = MapSubscription(created, plan.Name, plan.Currency),
                AlreadySubscribed = false
            };
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // The request was already accepted (duplicate uniqueness token). Recover by
            // reading the subscription rather than reporting a failure to the shopper.
            var existing = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation(
                    "Recovered duplicate subscribe request for eShopOnWeb user {UserId} on plan {PlanHandle}",
                    user.Id, plan.Handle);
                return new SubscriptionResult
                {
                    Subscription = MapSubscription(existing, plan.Name, plan.Currency),
                    AlreadySubscribed = true
                };
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        var customer = await _client.FindCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            // The customer is already resolved by the eShopOnWeb reference. Some Maxio
            // list responses omit subscription.reference, so fall back to family membership.
            .Where(subscription => (subscription.Reference is not null &&
                                    subscription.Reference.StartsWith(SubscriptionReferencePrefix, StringComparison.Ordinal)) ||
                                   (subscription.Reference is null && BelongsToFamily(subscription, _familyHandle)))
            .OrderByDescending(subscription => subscription.Id)
            .Select(subscription => MapSubscription(subscription, null, catalog.Currency))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user,
        string reference,
        CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName ?? string.Empty : user.Email;
        var firstName = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        var request = new CreateCustomerRequest
        {
            Customer = new CreateCustomerAttributes
            {
                FirstName = firstName.Length > 50 ? firstName[..50] : firstName,
                LastName = "Subscriber",
                Email = email,
                Reference = reference
            }
        };

        try
        {
            return await _client.CreateCustomerAsync(request, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // Concurrent requests with the same reference: Maxio permits only one customer
            // per reference value, so the loser reads back the customer that was created.
            var created = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (created is not null)
            {
                return created;
            }

            throw;
        }
    }

    private static bool IsOwnSubscription(MaxioSubscription subscription, string prefix) =>
        subscription.Reference is not null &&
        (string.Equals(subscription.Reference, prefix, StringComparison.Ordinal) ||
         subscription.Reference.StartsWith(prefix + ":", StringComparison.Ordinal));

    private static bool IsTerminal(string state) => TerminalStates.Contains(state ?? string.Empty);

    private static bool BelongsToFamily(MaxioSubscription subscription, string familyHandle) =>
        subscription.Product?.ProductFamily?.Handle is { } handle &&
        string.Equals(handle, familyHandle, StringComparison.OrdinalIgnoreCase);

    private static string CustomerReference(string userId) => $"{CustomerReferencePrefix}{userId}";

    private static string SubscriptionPrefix(string userId, string planHandle) =>
        $"{SubscriptionReferencePrefix}{userId}:{planHandle}";

    private static string CreateUniquenessToken(string reference)
    {
        // UUID-shaped value derived from the request identity and the current hour. The same
        // logical request in the same hour gets the same token (and is rejected as a
        // duplicate by Maxio); a later, genuinely new subscription gets a different one.
        var hour = DateTimeOffset.UtcNow;
        var bucket = new DateTimeOffset(hour.Year, hour.Month, hour.Day, hour.Hour, 0, 0, TimeSpan.Zero);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}|{bucket:o}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString();
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, string? fallbackPlanName, string? currency)
    {
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            Reference = subscription.Reference ?? string.Empty,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name ?? fallbackPlanName,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = currency,
            NextBillingAt = subscription.NextBillingAt ?? subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt
        };
    }

    private static SubscriptionCatalog Clone(SubscriptionCatalog source) => new()
    {
        Currency = source.Currency,
        Plans = source.Plans.Select(plan => new SubscriptionPlanDto
        {
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Currency = plan.Currency,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            PaymentCollectionMethod = plan.PaymentCollectionMethod
        }).ToList()
    };
}
