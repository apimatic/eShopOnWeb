using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userKey, string email, string? requestedPlanHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userKey, CancellationToken ct);
}

/// <summary>
/// Orchestrates the catalog read, the app-owned claims and the Maxio writes. Maxio remains the
/// system of record; the claim rows only serialise calls that a double-click could repeat.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);
    private static readonly char[] KeySeparator = { '\u001f' };

    private readonly IMaxioGateway _gateway;
    private readonly CatalogContext _context;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioGateway gateway,
        CatalogContext context,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _context = context;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallBudget);
        return await GetPlansCoreAsync(timeout.Token);
    }

    private async Task<PlanCatalog> GetPlansCoreAsync(CancellationToken ct)
    {
        var families = await _gateway.ListProductFamiliesAsync(ct);
        var familyHandle = _options.ProductFamilyHandle;
        if (!families.Any(f => string.Equals(f.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioServiceException("The configured Maxio product family is not available.",
                HttpStatusCode.BadGateway);
        }

        var (products, productsTruncated) = await _gateway.ListProductsAsync(familyHandle, ct);
        var plans = new List<SubscriptionPlanDto>();
        var anyPricePointsTruncated = false;

        foreach (var response in products)
        {
            var product = response.Product;
            if (string.IsNullOrWhiteSpace(product.Handle))
            {
                continue;
            }

            var (pricePoints, pricePointsTruncated) = await _gateway.ListPricePointsAsync(product.Handle, ct);
            anyPricePointsTruncated |= pricePointsTruncated;

            var pricePoint = SelectPricePoint(product, pricePoints);
            if (pricePoint is null)
            {
                continue;
            }

            _logger.LogInformation(
                "Maxio plan {Handle}: price={PriceInCents}, initialCharge={InitialChargeInCents}, pointInitialCharge={PointInitialChargeInCents}, requireCard={RequireCreditCard}, trial={TrialInterval}, pointType={PointType}",
                product.Handle, product.PriceInCents, product.InitialChargeInCents,
                pricePoint.InitialChargeInCents, product.RequireCreditCard, product.TrialInterval,
                pricePoint.Type?.Value);

            var priceInCents = pricePoint.PriceInCents ?? product.PriceInCents ?? 0;
            plans.Add(new SubscriptionPlanDto
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                PriceInCents = priceInCents,
                Price = priceInCents / 100m,
                Interval = pricePoint.Interval ?? product.Interval ?? 1,
                IntervalUnit = pricePoint.IntervalUnit?.Value ?? product.IntervalUnit?.Value ?? "month",
                PricePointHandle = pricePoint.Handle ?? string.Empty,
                InitialChargeInCents = pricePoint.InitialChargeInCents ?? product.InitialChargeInCents ?? 0,
                RequireCreditCard = product.RequireCreditCard
            });
        }

        // Catalog-agnostic default: the highest-priced plan in the configured family.
        // On the seeded catalog this is eshop-pro, with no hard-coded handle or numeric id.
        var defaultPlan = plans
            .OrderByDescending(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .FirstOrDefault();
        if (defaultPlan is not null)
        {
            defaultPlan.IsDefault = true;
        }

        return new PlanCatalog(plans, productsTruncated || anyPricePointsTruncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userKey, string email, string? requestedPlanHandle, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallBudget);

        var catalog = await GetPlansCoreAsync(timeout.Token);
        var plan = string.IsNullOrWhiteSpace(requestedPlanHandle)
            ? catalog.Plans.FirstOrDefault(p => p.IsDefault)
            : catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, requestedPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new MaxioServiceException("The requested subscription plan is not available.", callerError: true);
        }

        var claimKey = BuildClaimKey(userKey, plan.Handle);
        var (subscriptionClaim, subscriptionClaimCreated) = await ClaimSubscriptionAsync(claimKey, userKey, plan.Handle, timeout.Token);

        if (!subscriptionClaimCreated && subscriptionClaim.Status == SubscriptionClaimStatus.Confirmed &&
            subscriptionClaim.MaxioSubscriptionId > 0)
        {
            _logger.LogInformation("Subscription replay for {UserKey} and {PlanHandle}", userKey, plan.Handle);
            var replay = await _gateway.ReadSubscriptionAsync(subscriptionClaim.MaxioSubscriptionId, timeout.Token);
            return ToDto(replay.Subscription);
        }

        if (!subscriptionClaimCreated)
        {
            // A second request for the same (user, plan) owns this claim. Reconcile what Maxio
            // already holds instead of sending a second create.
            var existingSubscription = await _gateway.FindSubscriptionAsync(claimKey, timeout.Token);
            if (existingSubscription?.Subscription is not null)
            {
                _logger.LogWarning("Reconciled a duplicate subscription request for {Reference}", claimKey);
                if (existingSubscription.Subscription.Id is int existingId)
                {
                    subscriptionClaim.Complete(existingId);
                    await SaveAsync(timeout.Token);
                }
                return ToDto(existingSubscription.Subscription);
            }

            throw new MaxioServiceException("A subscription request for this plan is already in progress.",
                HttpStatusCode.Conflict, callerError: true);
        }

        if (subscriptionClaimCreated)
        {
            // The local claim store is only a serialiser. If this process restarted (or the
            // app database was reset), reconcile against the provider's durable reference
            // before sending a create that would otherwise be a second subscription.
            var durable = await _gateway.FindSubscriptionAsync(claimKey, timeout.Token);
            if (durable?.Subscription is not null)
            {
                _logger.LogWarning("Recovered an existing subscription for {Reference}", claimKey);
                if (durable.Subscription.Id is int durableId)
                {
                    subscriptionClaim.Complete(durableId);
                    await SaveAsync(timeout.Token);
                }
                return ToDto(durable.Subscription);
            }
        }

        try
        {
            var customerId = await EnsureCustomerAsync(userKey, email, timeout.Token);
            var reference = claimKey;
            MaxioAdvancedBilling.Models.SubscriptionResponse created;

            try
            {
                created = await _gateway.CreateSubscriptionAsync(
                    plan.Handle, plan.PricePointHandle, customerId, reference, timeout.Token);
            }
            catch (MaxioServiceException ex) when (ex.OutcomeUnknown)
            {
                // The connection may have died after Maxio acted. Settle it before reporting anything.
                var found = await _gateway.FindSubscriptionAsync(reference, timeout.Token);
                if (found?.Subscription is not null)
                {
                    _logger.LogWarning("Reconciled an ambiguous subscription create for {Reference}", reference);
                    subscriptionClaim.Complete(found.Subscription.Id ?? 0);
                    await SaveAsync(timeout.Token);
                    return ToDto(found.Subscription);
                }

                subscriptionClaim.MarkUnknown();
                await SaveAsync(timeout.Token);
                throw new MaxioServiceException(
                    "The subscription outcome could not be confirmed; retry with the same plan.",
                    ex.StatusCode, ex, outcomeUnknown: true);
            }

            var subscriptionId = created.Subscription?.Id
                ?? throw new MaxioServiceException("Maxio did not return a subscription id.", HttpStatusCode.BadGateway);
            subscriptionClaim.Complete(subscriptionId);
            await SaveAsync(timeout.Token);

            var confirmed = await _gateway.ReadSubscriptionAsync(subscriptionId, timeout.Token);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} in state {State}",
                subscriptionId, confirmed.Subscription?.State?.ToString());
            return ToDto(confirmed.Subscription);
        }
        catch (MaxioServiceException)
        {
            if (subscriptionClaimCreated)
            {
                await ReleaseClaimAsync(subscriptionClaim, timeout.Token);
            }
            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallBudget);

        var customer = await _gateway.FindCustomerAsync(userKey, timeout.Token);
        if (customer?.Customer?.Id is not int customerId)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customerId, timeout.Token);
        return subscriptions.Select(s => ToDto(s.Subscription)).ToList();
    }

    private async Task<int> EnsureCustomerAsync(string userKey, string email, CancellationToken ct)
    {
        var existingClaim = await _context.MaxioCustomerClaims.FindAsync(new object?[] { userKey }, ct);
        if (existingClaim is { Status: SubscriptionClaimStatus.Confirmed } && existingClaim.MaxioCustomerId > 0)
        {
            return existingClaim.MaxioCustomerId;
        }

        if (existingClaim is { Status: SubscriptionClaimStatus.Pending })
        {
            throw new MaxioServiceException("A Maxio customer is already being created for this user.",
                HttpStatusCode.Conflict, callerError: true);
        }

        var claim = existingClaim ?? new MaxioCustomerClaim(userKey, DateTimeOffset.UtcNow);
        var createdByUs = existingClaim is null;
        if (createdByUs)
        {
            _context.MaxioCustomerClaims.Add(claim);
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another request took the claim. The customer either exists in Maxio or is being created.
                _context.Entry(claim).State = EntityState.Detached;
                throw new MaxioServiceException("A Maxio customer is already being created for this user.",
                    HttpStatusCode.Conflict, callerError: true);
            }
        }

        try
        {
            var customer = await _gateway.FindCustomerAsync(userKey, ct);
            if (customer?.Customer?.Id is int knownId)
            {
                claim.Complete(knownId);
                await SaveAsync(ct);
                return knownId;
            }

            MaxioAdvancedBilling.Models.CustomerResponse created;
            try
            {
                created = await _gateway.CreateCustomerAsync(userKey, email, ct);
            }
            catch (MaxioServiceException ex) when (ex.OutcomeUnknown)
            {
                var reconciled = await _gateway.FindCustomerAsync(userKey, ct);
                if (reconciled?.Customer?.Id is int reconciledId)
                {
                    _logger.LogWarning("Reconciled an ambiguous customer create for {UserKey}", userKey);
                    claim.Complete(reconciledId);
                    await SaveAsync(ct);
                    return reconciledId;
                }

                claim.MarkUnknown();
                await SaveAsync(ct);
                throw new MaxioServiceException("The Maxio customer outcome could not be confirmed.",
                    ex.StatusCode, ex, outcomeUnknown: true);
            }

            var customerId = created.Customer?.Id
                ?? throw new MaxioServiceException("Maxio did not return a customer id.", HttpStatusCode.BadGateway);
            claim.Complete(customerId);
            await SaveAsync(ct);
            return customerId;
        }
        catch (MaxioServiceException)
        {
            if (createdByUs)
            {
                await ReleaseClaimAsync(claim, ct);
            }
            throw;
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool Created)> ClaimSubscriptionAsync(
        string claimKey, string userKey, string planHandle, CancellationToken ct)
    {
        var existing = await _context.MaxioSubscriptionClaims.FindAsync(new object?[] { claimKey }, ct);
        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = new MaxioSubscriptionClaim(claimKey, userKey, planHandle, DateTimeOffset.UtcNow);
        _context.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _context.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (DbUpdateException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            var winner = await _context.MaxioSubscriptionClaims.FindAsync(new object?[] { claimKey }, ct);
            return (winner ?? claim, false);
        }
    }

    private async Task ReleaseClaimAsync<T>(T claim, CancellationToken ct) where T : class
    {
        try
        {
            if (_context.Entry(claim).State != EntityState.Detached)
            {
                _context.Remove(claim);
                await _context.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not release a Maxio claim row after a rejected provider call.");
        }
    }

    private async Task SaveAsync(CancellationToken ct) => await _context.SaveChangesAsync(ct);

    private static string BuildClaimKey(string userKey, string planHandle) =>
        userKey + new string(KeySeparator) + planHandle;

    private static ProductPricePoint? SelectPricePoint(Product product, IReadOnlyList<ProductPricePoint> pricePoints)
    {
        if (pricePoints.Count == 0)
        {
            return null;
        }

        var byHandle = pricePoints.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(product.ProductPricePointHandle) &&
            string.Equals(p.Handle, product.ProductPricePointHandle, StringComparison.OrdinalIgnoreCase));
        if (byHandle is not null)
        {
            return byHandle;
        }

        var defaultPoint = pricePoints.FirstOrDefault(p =>
            string.Equals(p.Type?.Value, PricePointType.Default.Value, StringComparison.OrdinalIgnoreCase));
        return defaultPoint ?? pricePoints.FirstOrDefault(p => p.ArchivedAt is null) ?? pricePoints[0];
    }

    private static SubscriptionDto ToDto(Subscription? subscription) =>
        new()
        {
            Id = subscription?.Id ?? 0,
            PlanHandle = subscription?.Product?.Handle ?? string.Empty,
            PlanName = subscription?.Product?.Name ?? string.Empty,
            State = subscription?.State?.ToString() ?? string.Empty,
            ProductPriceInCents = subscription?.ProductPriceInCents ?? 0,
            Price = (subscription?.ProductPriceInCents ?? 0) / 100m,
            NextBillingAt = subscription?.CurrentPeriodEndsAt,
            Reference = subscription?.Reference ?? string.Empty
        };
}
