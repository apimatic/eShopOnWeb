using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string SiteCacheKey = "maxio-site";
    private const string CustomerLastName = "eShopOnWeb"; // Maxio requires one and the shop does not ask for it
    private const int MaxSubscribeRounds = 3;
    private const int MaxClaimsPerSweep = 100;

    private readonly MaxioGateway _maxio;
    private readonly ClaimedWriter _writer;
    private readonly BillingClaimStore _claims;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMemoryCache _cache;
    private readonly BillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioGateway maxio,
        ClaimedWriter writer,
        BillingClaimStore claims,
        UserManager<ApplicationUser> userManager,
        IMemoryCache cache,
        BillingTimings timings,
        TimeProvider clock,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _writer = writer;
        _claims = claims;
        _userManager = userManager;
        _cache = cache;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var site = ReadSiteOrNullAsync(cancellationToken);
        var page = await ReadAsync(_maxio.ListPlansAsync, cancellationToken);
        return new SubscriptionPlanList(page.Plans, (await site)?.Currency, page.IsPartial);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var shopper = await FindShopperAsync(userName);

        return await ReadAsync<IReadOnlyList<ShopperSubscription>>(async token =>
        {
            var customer = await _maxio.FindCustomerAsync(shopper.Reference, token);
            if (customer is null)
            {
                return [];
            }

            var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, token);
            return subscriptions.OrderByDescending(s => s.Id).ToList();
        }, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingError.InvalidRequest, "planHandle is required.");
        }

        var shopper = await FindShopperAsync(userName);

        // Independent reads run side by side; nothing is written before the plan has been checked.
        var siteRead = ReadSiteOrNullAsync(cancellationToken);
        var (plans, existingCustomer) = await ReadAsync(async token =>
        {
            var plansRead = _maxio.ListPlansAsync(token);
            var customerRead = _maxio.FindCustomerAsync(shopper.Reference, token);
            await Task.WhenAll(plansRead, customerRead);
            return (await plansRead, await customerRead);
        }, cancellationToken);
        var site = await siteRead;

        var plan = PickOfferedPlan(plans, planHandle.Trim());
        var customer = existingCustomer ?? await CreateCustomerAsync(shopper, cancellationToken);

        var lastEndedId = 0;
        for (var round = 0; round < MaxSubscribeRounds; round++)
        {
            // Maxio is asked first: it also knows subscriptions from before a restart or from its own UI.
            var samePlan = await ListSettledAsync(customer, plan, cancellationToken);
            if (samePlan is null)
            {
                return new SubscribeResult(SubscribeOutcome.AwaitingConfirmation, null);
            }

            var held = samePlan.Where(s => !s.HasEnded).MaxBy(s => s.Id);
            if (held is not null)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, held);
            }

            lastEndedId = samePlan.Select(s => s.Id).Append(lastEndedId).Max();
            var reference = BillingReferences.ForSubscription(customer.Reference, plan.Handle, lastEndedId);

            var result = await _writer.ExecuteAsync(new ClaimedWrite<ShopperSubscription>(
                BillingReferences.SubscriptionKind,
                reference,
                Find: token => _maxio.FindSubscriptionAsync(reference, token),
                Create: () => _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, site),
                IdOf: s => s.Id), cancellationToken);

            if (result.Record is null)
            {
                return new SubscribeResult(SubscribeOutcome.AwaitingConfirmation, null);
            }

            if (result.CreatedHere)
            {
                return new SubscribeResult(SubscribeOutcome.Created, result.Record);
            }

            if (!result.Record.HasEnded)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, result.Record);
            }

            // The list above did not show this ended subscription yet. Subscribing again comes after it.
            lastEndedId = Math.Max(lastEndedId, result.Record.Id);
        }

        throw new SubscriptionBillingException(SubscriptionBillingError.TryAgainLater,
            "The subscription could not be processed right now. Please try again shortly.");
    }

    public async Task<int> SettleOpenClaimsAsync(CancellationToken cancellationToken = default)
    {
        var settled = 0;
        var open = await _claims.ListOpenAsync(_clock.GetUtcNow() - _timings.ClaimGrace, MaxClaimsPerSweep, cancellationToken);

        foreach (var claim in open.Where(_claims.IsForConfiguredSite))
        {
            try
            {
                if (await _writer.SettleAsync(claim, token => FindProviderIdAsync(claim, token), cancellationToken))
                {
                    settled++;
                    _logger.LogInformation("Settled the open claim for {Kind} {Reference}", claim.Kind, claim.Reference);
                }
            }
            catch (SubscriptionBillingException)
            {
                // Already logged. The claim stays open for the next sweep.
            }
        }

        return settled;
    }

    /// <summary>
    /// The shopper's subscriptions to one plan, once Maxio is not busy creating one of them.
    /// Null when that takes too long.
    /// </summary>
    private async Task<IReadOnlyList<ShopperSubscription>?> ListSettledAsync(MaxioCustomer customer,
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var waitUntil = _clock.GetUtcNow() + _timings.OwnerWait;
        while (true)
        {
            var samePlan = (await ReadAsync(token => _maxio.ListSubscriptionsAsync(customer.Id, token), cancellationToken))
                .Where(s => s.PlanHandle == plan.Handle)
                .ToList();

            if (!samePlan.Any(s => s.IsBeingCreated))
            {
                return samePlan;
            }

            if (_clock.GetUtcNow() >= waitUntil)
            {
                return null;
            }

            await Task.Delay(_timings.SettlePollInterval, _clock, cancellationToken);
        }
    }

    private Task<int?> FindProviderIdAsync(BillingClaim claim, CancellationToken cancellationToken) =>
        ReadAsync(async token => claim.Kind == BillingReferences.CustomerKind
            ? (await _maxio.FindCustomerAsync(claim.Reference, token))?.Id
            : (await _maxio.FindSubscriptionAsync(claim.Reference, token))?.Id, cancellationToken);

    /// <summary>A plan can only be subscribed to if the plan list offers it.</summary>
    private static SubscriptionPlan PickOfferedPlan(MaxioPlanPage page, string planHandle)
    {
        var plan = page.Plans.FirstOrDefault(p => p.Handle == planHandle);

        if (plan is null)
        {
            throw page.IsPartial
                ? new SubscriptionBillingException(SubscriptionBillingError.TryAgainLater,
                    "The plan could not be checked right now. Please try again shortly.")
                : new SubscriptionBillingException(SubscriptionBillingError.InvalidRequest,
                    "There is no such subscription plan. See GET /api/subscription-plans for the plans on offer.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionBillingException(SubscriptionBillingError.Rejected,
                "This plan requires a payment method, which cannot be provided here.");
        }

        return plan;
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var result = await _writer.ExecuteAsync(new ClaimedWrite<MaxioCustomer>(
            BillingReferences.CustomerKind,
            shopper.Reference,
            Find: token => _maxio.FindCustomerAsync(shopper.Reference, token),
            Create: () => _maxio.CreateCustomerAsync(shopper.Reference, shopper.FirstName, CustomerLastName, shopper.Email),
            IdOf: c => c.Id)
        {
            ProviderRefusesDuplicates = true
        }, cancellationToken);

        // Without a confirmed customer no subscription has been sent, so there is nothing to confirm later.
        return result.Record ?? throw new SubscriptionBillingException(SubscriptionBillingError.TryAgainLater,
            "Your billing account is still being set up. Please try again shortly.");
    }

    private async Task<Shopper> FindShopperAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new SubscriptionBillingException(SubscriptionBillingError.UnknownShopper, "The user no longer exists.");
        }

        // The token holds the name as it was typed at login; only the normalized one identifies the shopper.
        var normalizedName = user.NormalizedUserName ?? _userManager.NormalizeName(user.UserName)!;
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email;
        return new Shopper(BillingReferences.ForCustomer(normalizedName), email, email.Split('@')[0]);
    }

    /// <summary>Everything can go on without it, so a failure here is not a failure of the request.</summary>
    private async Task<MaxioSite?> ReadSiteOrNullAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? cached))
        {
            return cached;
        }

        try
        {
            var site = await ReadBudget.RunAsync(_timings.OptionalReadBudget, _clock, _maxio.ReadSiteAsync, cancellationToken);
            return _cache.Set(SiteCacheKey, site, _timings.SiteCache);
        }
        catch (SubscriptionBillingException)
        {
            return null;
        }
    }

    private Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> reads, CancellationToken cancellationToken) =>
        ReadBudget.RunAsync(_timings.ReadBudget, _clock, reads, cancellationToken);

    private sealed record Shopper(string Reference, string Email, string FirstName);
}
