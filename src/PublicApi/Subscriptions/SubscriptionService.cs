using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string message) : base(message)
    {
    }
}

public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(ClaimsPrincipal principal, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}

/// <summary>
/// Orchestrates the subscribe flow with Maxio as the system of record. Maxio's customer
/// <c>reference</c> is the durable userId-to-customer mapping; no local database table is
/// needed, so the integration also works with eShopOnWeb's in-memory database.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshoponweb:user:";
    private const string SubscriptionReferencePrefix = "eshoponweb:sub:";

    // Serializes the read-check-create sequence for a shopper inside this process.
    // Cross-process safety comes from Maxio's uniqueness_token duplicate prevention.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ShopperLocks = new(StringComparer.Ordinal);

    private readonly IMaxioClient _maxio;
    private readonly IShopperResolver _shopperResolver;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IShopperResolver shopperResolver,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _shopperResolver = shopperResolver;
        _options = options.Value;
        _logger = logger;
        _options.Validate();
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(_options.ProductFamilyHandle!, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(SubscriptionMapper.ToPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(ClaimsPrincipal principal, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new PlanNotFoundException("A plan handle is required.");
        }

        var shopper = await _shopperResolver.ResolveAsync(principal, cancellationToken);
        var shopperLock = ShopperLocks.GetOrAdd(shopper.UserId, _ => new SemaphoreSlim(1, 1));
        await shopperLock.WaitAsync(cancellationToken);

        try
        {
            var products = await _maxio.ListProductsAsync(_options.ProductFamilyHandle!, cancellationToken);
            var plan = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase) && p.ArchivedAt is null)
                ?? throw new PlanNotFoundException($"Plan '{planHandle}' is not available in the configured product family.");

            var customer = await EnsureCustomerAsync(shopper, cancellationToken);
            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id!, cancellationToken);
            var current = subscriptions.Where(s => !SubscriptionMapper.IsTerminal(s.State)).ToList();

            if (current.Count > 0)
            {
                var samePlan = current.FirstOrDefault(s =>
                    string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));

                if (samePlan is not null)
                {
                    _logger.LogInformation("Shopper {UserId} already subscribes to {Plan}; returning existing subscription",
                        shopper.UserId, plan.Handle);
                    return new SubscribeResult(SubscriptionMapper.ToSubscription(samePlan), created: false);
                }

                throw new SubscriptionConflictException("You already have an active subscription to a different plan.");
            }

            var bucket = SubscriptionIdempotency.AttemptBucket(DateTimeOffset.UtcNow);
            var reference = $"{SubscriptionReferencePrefix}{shopper.UserId}:{plan.Handle}:{bucket}";
            var (created, wasNewlyCreated) = await CreateSubscriptionWithInvoiceCollectionAsync(
                shopper.UserId, plan.Handle!, customer.Id!, reference, cancellationToken);

            // Maxio is the system of record: confirm final state/price/date from a read-back.
            var confirmed = await _maxio.GetSubscriptionAsync(created.Id!, cancellationToken) ?? created;
            _logger.LogInformation("Shopper {UserId} subscribed to {Plan} (subscription {SubscriptionId})",
                shopper.UserId, plan.Handle, confirmed.Id);

            return new SubscribeResult(SubscriptionMapper.ToSubscription(confirmed), created: wasNewlyCreated);
        }
        finally
        {
            shopperLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var shopper = await _shopperResolver.ResolveAsync(principal, cancellationToken);
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(shopper.UserId), cancellationToken);

        if (customer?.Id is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(s => !SubscriptionMapper.IsTerminal(s.State))
            .ThenByDescending(s => s.CreatedAt, StringComparer.Ordinal)
            .Select(SubscriptionMapper.ToSubscription)
            .ToList();
    }

    private async Task<(MaxioSubscription Subscription, bool Created)> CreateSubscriptionWithInvoiceCollectionAsync(
        string userId,
        string planHandle,
        string customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        // Relationship Invoicing sites use "remittance"; legacy Statements sites use
        // "invoice". Both avoid collecting a card during signup. Each variant gets its
        // own uniqueness token so a failed attempt cannot block the fallback.
        var methods = new[] { "remittance", "invoice" };

        for (var index = 0; index < methods.Length; index++)
        {
            var method = methods[index];
            var token = SubscriptionIdempotency.CreateToken($"{reference}|{customerId}|{method}");

            try
            {
                return (await _maxio.CreateSubscriptionAsync(planHandle, customerId, reference, method, token, cancellationToken), true);
            }
            catch (MaxioApiException ex) when (ex.IsDuplicate)
            {
                // The first submission may have succeeded. Reconcile by reading, never by retrying.
                _logger.LogWarning("Duplicate subscription submission for shopper {UserId}; reconciling", userId);
                var reconciled = await _maxio.FindSubscriptionByReferenceAsync(reference, cancellationToken)
                    ?? (await _maxio.ListCustomerSubscriptionsAsync(customerId, cancellationToken))
                        .FirstOrDefault(s => string.Equals(s.Reference, reference, StringComparison.Ordinal))
                    ?? throw new SubscriptionConflictException(
                        "The subscription request was already submitted. Please check My Subscriptions before retrying.");
                return (reconciled, false);
            }
            catch (MaxioApiException ex) when (index == 0 && ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                _logger.LogInformation("Maxio rejected {Method} collection; trying the legacy invoice method", method);
            }
        }

        throw new SubscriptionConflictException("The billing provider could not enroll this plan without a payment method.");
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(shopper.UserId);
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // ApplicationUser has no given/family name fields, so derive a display name from email.
        var firstName = shopper.Email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        try
        {
            return await _maxio.CreateCustomerAsync(
                new MaxioCustomerCreate(firstName, "Customer", shopper.Email, reference),
                Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate)
        {
            // Two requests may race between lookup and create. Maxio allows exactly one
            // customer per reference, so re-read the winner instead of creating another.
            return await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new SubscriptionConflictException(
                    "The Maxio customer could not be reconciled. Please retry subscribing.");
        }
    }

    private static string CustomerReference(string userId) => $"{CustomerReferencePrefix}{userId}";
}
