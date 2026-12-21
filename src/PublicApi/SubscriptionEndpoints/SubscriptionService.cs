using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the subscribe flow. Maxio is the system of record: identity mapping uses
/// stable customer/subscription references, so no local database table is needed and
/// idempotency survives application restarts and in-memory-database resets.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan PlansCacheLifetime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeLocks = new();
    private const string ReferencePrefix = "eshoponweb";

    private readonly IMaxioClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _userManager = userManager;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:plans:{_options.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlanDto>? cached) && cached is not null)
        {
            return cached;
        }

        var products = await _maxio.ListProductsAsync(cancellationToken);
        var plans = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = string.IsNullOrWhiteSpace(p.Name) ? p.Handle! : p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
                PricePointName = p.PricePointName,
                RequiresPaymentMethod = p.RequireCreditCard
            })
            .OrderBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cache.Set(cacheKey, plans, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = PlansCacheLifetime
        });

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(userName);
        var plan = await ResolvePlanAsync(planHandle, cancellationToken);

        var subscriptionReference = SubscriptionReference(user, plan.Handle);

        // Serialize simultaneous submits for the same user+plan within this process.
        // Maxio's unique customer reference and duplicate-token handling cover retries
        // arriving at other instances.
        var gate = SubscribeLocks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Idempotency: Maxio itself is checked first, so repeated clicks (even across
            // restarts) return the existing subscription instead of enrolling twice.
            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Returning existing subscription {SubscriptionId} for an existing reference",
                    existing.Id);
                return new SubscribeResult(ToDto(existing, plan), Created: false);
            }

            var customer = await GetOrCreateCustomerAsync(user, cancellationToken);

            var request = new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscriptionPayload
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference
                },
                UniquenessToken = Guid.NewGuid().ToString("D")
            };

            try
            {
                var created = await _maxio.CreateSubscriptionAsync(request, cancellationToken);
                return new SubscribeResult(ToDto(created, plan), Created: true);
            }
            catch (MaxioApiException ex) when (IsDuplicate(ex.StatusCode))
            {
                // Another request may have won the race. Re-read Maxio rather than
                // reporting a failure or creating a second subscription.
                var raced = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (raced is not null)
                {
                    return new SubscribeResult(ToDto(raced, plan), Created: false);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(userName);
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(user), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Where(s => string.Equals(s.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle,
                StringComparison.OrdinalIgnoreCase))
            .Select(s => ToDto(s, fallbackPlan: null))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<ApplicationUser> FindUserAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionUserNotFoundException("The request has no authenticated user identity.");
        }

        return await _userManager.FindByNameAsync(userName)
               ?? throw new SubscriptionUserNotFoundException("The authenticated user no longer exists.");
    }

    private async Task<SubscriptionPlanDto> ResolvePlanAsync(string? planHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        if (plans.Count == 0)
        {
            throw new PlanNotFoundException("No active subscription plans are available in the configured product family.");
        }

        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            var selected = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            return selected ?? throw new PlanNotFoundException($"Unknown subscription plan '{planHandle}'.");
        }

        // "Pro" is the premium tier in the seeded catalog; picking the highest-priced
        // active plan keeps the default catalog-driven rather than hard-coded.
        return plans
            .OrderByDescending(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private async Task<MaxioCustomerWire> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionUserNotFoundException("The authenticated user has no email address for Maxio.");
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomerPayload
            {
                FirstName = Truncate(email.Split('@')[0], 50),
                LastName = "Subscriber",
                Email = email,
                Reference = reference,
                Organization = "eShopOnWeb"
            },
            UniquenessToken = Guid.NewGuid().ToString("D")
        };

        try
        {
            return await _maxio.CreateCustomerAsync(request, cancellationToken);
        }
        catch (MaxioApiException ex) when (IsDuplicate(ex.StatusCode))
        {
            // A concurrent request may have created the customer with this reference.
            var raced = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static bool IsDuplicate(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    // UserName is unique in Identity and is re-seeded identically when the in-memory
    // database is used, so the mapping remains stable across process restarts.
    private static string IdentityKey(ApplicationUser user) =>
        (user.NormalizedUserName ?? user.UserName ?? user.Email ?? user.Id).ToLowerInvariant();

    private static string CustomerReference(ApplicationUser user) => $"{ReferencePrefix}:{IdentityKey(user)}";

    private static string SubscriptionReference(ApplicationUser user, string planHandle) =>
        $"{ReferencePrefix}:{IdentityKey(user)}:{planHandle}";

    private static SubscriptionDto ToDto(MaxioSubscriptionWire subscription, SubscriptionPlanDto? fallbackPlan)
    {
        var planHandle = subscription.Product?.Handle ?? fallbackPlan?.Handle ?? string.Empty;
        var planName = subscription.Product?.Name ?? fallbackPlan?.Name ?? string.Empty;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = planHandle,
            PlanName = planName,
            PriceInCents = subscription.ProductPriceInCents,
            State = subscription.State,
            NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
