using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanView>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscriptionResult> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Serializes subscribe operations for one user/plan inside this process. Maxio's
/// uniqueness tokens and reference lookups remain the cross-process guard.
/// </summary>
public sealed class SubscriptionGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    public SemaphoreSlim For(string userId, string planHandle) =>
        _gates.GetOrAdd($"{userId}:{planHandle}", _ => new SemaphoreSlim(1, 1));
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const string Remittance = "remittance";
    private const string EShopReferencePrefix = "eshop:";

    private readonly IMaxioClient _maxio;
    private readonly IOptions<MaxioSettings> _options;
    private readonly SubscriptionGate _gate;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IOptions<MaxioSettings> options,
        SubscriptionGate gate,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options;
        _gate = gate;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanView>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxio.ListProductsInFamilyAsync(
            RequireFamilyHandle(), cancellationToken);

        // Only plans this integration can actually enroll without collecting a payment
        // method are offered, and archived catalog entries are never advertised.
        return products
            .Where(p => p.ArchivedAt is null && !p.RequireCreditCard && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(ToPlanView)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        string userId,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        var gate = _gate.For(userId, planHandle);
        await gate.WaitAsync(cancellationToken);

        try
        {
            var plan = await GetSubscribablePlanAsync(planHandle, cancellationToken);
            var handle = plan.Handle!;
            var subscriptionReference = BuildSubscriptionReference(userId, handle);

            // An earlier request for the same user/plan wins: no second customer or
            // subscription is ever created on a double-click or retry.
            var existing = await SafeFindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation(
                    "Subscription {SubscriptionId} already exists for user {UserId} and plan {PlanHandle}; returning it.",
                    existing.Id, userId, handle);
                return new SubscriptionResult(ToView(existing), Created: false);
            }

            var customer = await EnsureCustomerAsync(userId, email, cancellationToken);
            var create = new MaxioSubscriptionCreate
            {
                ProductHandle = handle,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = Remittance
            };

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(
                    create, BuildUniquenessToken(userId, handle), cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // A concurrent request, or a token spent by a failed attempt. Either way,
                // ask Maxio (the system of record) what actually happened before retrying.
                var raced = await SafeFindSubscriptionAsync(subscriptionReference, cancellationToken);
                if (raced is not null)
                {
                    _logger.LogInformation(
                        "Concurrent subscribe for user {UserId} and plan {PlanHandle} resolved to {SubscriptionId}.",
                        userId, handle, raced.Id);
                    return new SubscriptionResult(ToView(raced), Created: false);
                }

                created = await _maxio.CreateSubscriptionAsync(
                    create, Guid.NewGuid().ToString("N"), cancellationToken);
            }

            return new SubscriptionResult(ToView(created), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var customer = await SafeFindCustomerAsync(BuildCustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionView>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToView).ToList();
    }

    private async Task<MaxioProduct> GetSubscribablePlanAsync(string handle, CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsInFamilyAsync(RequireFamilyHandle(), cancellationToken);
        var plan = products.FirstOrDefault(p =>
            string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));

        if (plan is null || plan.ArchivedAt is not null)
        {
            throw new SubscriptionPlanNotFoundException(handle);
        }

        if (plan.RequireCreditCard)
        {
            throw new SubscriptionPlanUnavailableException(handle, "a payment method is required");
        }

        return plan;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userId, string email, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var existing = await SafeFindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveName(email);
        var create = new MaxioCustomerCreate
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = reference
        };

        try
        {
            return await _maxio.CreateCustomerAsync(create, Guid.NewGuid().ToString("N"), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // The customer can only be created once for a reference; recover by reading it back.
            var raced = await SafeFindCustomerAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> SafeFindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);

    private async Task<MaxioSubscription?> SafeFindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken);

    private string RequireFamilyHandle()
    {
        var handle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it with user-secrets or MAXIO_DEFAULT_PRODUCT_FAMILY.");
        }

        return handle;
    }

    private static string BuildCustomerReference(string userId) => $"{EShopReferencePrefix}{userId}";

    private static string BuildSubscriptionReference(string userId, string planHandle) =>
        $"{EShopReferencePrefix}{userId}:{planHandle}";

    // Stable for a short window so a double-click shares Maxio's duplicate-prevention
    // token; a SHA-256 hash keeps the token inside Maxio's 255-character limit.
    private static string BuildUniquenessToken(string userId, string planHandle)
    {
        var material = $"{EShopReferencePrefix}{userId}:{planHandle}:{DateTimeOffset.UtcNow:yyyyMMddHHmm}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return $"eshop-subscribe-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email?.Split('@', 2)[0];
        return (string.IsNullOrWhiteSpace(localPart) ? "Subscriber" : localPart.Trim(), "Subscriber");
    }

    private static SubscriptionPlanView ToPlanView(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit ?? "month"
    };

    private static SubscriptionView ToView(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        PlanHandle = subscription.Product?.Handle ?? ParsePlanHandle(subscription.Reference),
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents,
        State = subscription.State ?? string.Empty,
        NextBillingDate = subscription.NextAssessmentAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? string.Empty,
        CreatedAt = subscription.CreatedAt
    };

    private static string ParsePlanHandle(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return string.Empty;
        }

        var parts = reference.Split(':', 3);
        return parts.Length == 3 ? parts[2] : string.Empty;
    }
}
