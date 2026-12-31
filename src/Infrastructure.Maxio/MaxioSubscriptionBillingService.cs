using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(12);

    /// <summary>Covers everything but the writes, which have their own limits (see <see cref="MaxioGateway"/>).</summary>
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private const string SiteCacheKey = "maxio-site";
    private const string CustomerLastName = "Customer";
    private const int MaxResubscribeRounds = 3;

    private readonly MaxioGateway _gateway;
    private readonly ClaimedWriter _writer;
    private readonly IBillingClaimStore _claims;
    private readonly IUserEmailLookup _emails;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioGateway gateway,
        ClaimedWriter writer,
        IBillingClaimStore claims,
        IUserEmailLookup emails,
        IMemoryCache cache,
        TimeProvider timeProvider,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _gateway = gateway;
        _writer = writer;
        _claims = claims;
        _emails = emails;
        _cache = cache;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken = default) =>
        WithinAsync(ReadBudget, cancellationToken, async token =>
        {
            var list = await _gateway.ListPlansAsync(token);
            var site = await TryGetSiteAsync(token);
            return list with { Plans = list.Plans.Select(p => p with { Currency = site?.Currency }).ToList() };
        });

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        return WithinAsync(SubscribeBudget, cancellationToken, async token =>
        {
            await EnsureSubscribableAsync(planHandle, token);
            var site = await TryGetSiteAsync(token);

            var customerReference = CustomerReference(userName);
            var customer = await EnsureCustomerAsync(userName, customerReference, token);
            if (customer is null)
            {
                return new SubscribeResult(SubscribeOutcome.Processing, null);
            }

            var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, token);
            var current = subscriptions
                .Where(s => s.Details.IsLive && s.Details.PlanHandle == planHandle)
                .MaxBy(s => s.Details.CreatedAt);
            if (current is not null)
            {
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, WithCurrency(current.Details, site));
            }

            // Numbered, because an ended subscription keeps its reference. Derived from what Maxio holds, so
            // that concurrent requests, and requests after a restart, arrive at the same reference.
            var prefix = $"{customerReference}:{planHandle}:";
            var number = NextNumber(subscriptions, prefix);

            for (var round = 0; round < MaxResubscribeRounds; round++, number++)
            {
                var reference = prefix + number.ToString(CultureInfo.InvariantCulture);
                var result = await _writer.RunAsync(
                    BillingClaimKind.Subscription,
                    customerReference,
                    reference,
                    planHandle,
                    find: findToken => FindOwnSubscriptionAsync(reference, customer, customerReference, findToken),
                    create: () => _gateway.CreateSubscriptionAsync(reference, customer.Id, planHandle, site?.CollectionMethodWithoutCard),
                    token);

                switch (result.Outcome)
                {
                    case ClaimedWriteOutcome.Processing:
                        return new SubscribeResult(SubscribeOutcome.Processing, null);

                    case ClaimedWriteOutcome.Created:
                        _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}.", result.Value!.Details.Id, planHandle);
                        return new SubscribeResult(SubscribeOutcome.Created, WithCurrency(result.Value.Details, site));

                    case ClaimedWriteOutcome.AlreadyExists when result.Value!.Details.IsLive:
                        return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, WithCurrency(result.Value.Details, site));
                }

                // The reference belongs to a subscription that has ended since the list was read: use the next one.
            }

            return new SubscribeResult(SubscribeOutcome.Processing, null);
        });
    }

    public Task<UserSubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        return WithinAsync(ReadBudget, cancellationToken, async token =>
        {
            var customerReference = CustomerReference(userName);

            // Claims first: one that is completed while Maxio is read must not be missing from both.
            var openClaims = await _claims.ListOpenAsync(customerReference, token);
            var customer = await _gateway.FindCustomerAsync(customerReference, token);
            var subscriptions = customer is null
                ? Array.Empty<MaxioSubscription>()
                : await _gateway.ListSubscriptionsAsync(customer.Id, token);
            var site = subscriptions.Count == 0 ? null : await TryGetSiteAsync(token);

            var pending = await SettleAsync(openClaims, customer, subscriptions);

            return new UserSubscriptionList(
                subscriptions
                    .Select(s => WithCurrency(s.Details, site))
                    .OrderByDescending(s => s.IsLive)
                    .ThenByDescending(s => s.CreatedAt)
                    .ToList(),
                pending);
        });
    }

    /// <summary>Only plans this application offers can be subscribed to, whatever else exists on the site.</summary>
    private async Task EnsureSubscribableAsync(string planHandle, CancellationToken cancellationToken)
    {
        var list = await _gateway.ListPlansAsync(cancellationToken);
        var plan = list.Plans.FirstOrDefault(p => p.Handle == planHandle);
        if (plan is null)
        {
            throw list.Truncated
                ? new BillingProviderException(BillingFailure.Unavailable, "The plan could not be checked.")
                : new SubscriptionPlanNotFoundException(planHandle);
        }
        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionNotAllowedException($"The plan '{planHandle}' requires a payment method, which cannot be provided here.");
        }
    }

    /// <summary>Returns null while it is unknown whether the customer was created.</summary>
    private async Task<MaxioCustomer?> EnsureCustomerAsync(string userName, string customerReference, CancellationToken cancellationToken)
    {
        var existing = await _gateway.FindCustomerAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = await _emails.GetEmailAsync(userName.Trim()) ?? userName.Trim();
        var at = email.IndexOf('@');
        if (at <= 0 || at == email.Length - 1)
        {
            throw new SubscriptionNotAllowedException("An email address is needed to subscribe. Add one to your account first.");
        }

        var result = await _writer.RunAsync(
            BillingClaimKind.Customer,
            customerReference,
            customerReference,
            planHandle: null,
            find: token => _gateway.FindCustomerAsync(customerReference, token),
            // The shop knows no names, and Maxio requires both.
            create: () => _gateway.CreateCustomerAsync(customerReference, email, firstName: email[..at], CustomerLastName),
            cancellationToken);
        return result.Value;
    }

    private async Task<MaxioSubscription?> FindOwnSubscriptionAsync(string reference, MaxioCustomer customer, string customerReference, CancellationToken cancellationToken)
    {
        var subscription = await _gateway.FindSubscriptionAsync(reference, cancellationToken);
        if (subscription is { CustomerId: { } ownerId } && ownerId != customer.Id && subscription.CustomerReference != customerReference)
        {
            _logger.LogError("Subscription {SubscriptionId} carries a reference of another customer.", subscription.Details.Id);
            throw new BillingProviderException(BillingFailure.Unavailable, "The subscription could not be confirmed.");
        }
        return subscription;
    }

    /// <summary>Closes the claims whose outcome Maxio now shows. Returns the plans that are still unconfirmed.</summary>
    private async Task<IReadOnlyList<string>> SettleAsync(
        IReadOnlyList<BillingClaim> openClaims, MaxioCustomer? customer, IReadOnlyList<MaxioSubscription> subscriptions)
    {
        var pending = new List<string>();
        foreach (var claim in openClaims)
        {
            var exists = claim.Kind == BillingClaimKind.Customer
                ? customer is not null
                : subscriptions.Any(s => s.Reference == claim.Reference);

            if (exists)
            {
                await _claims.TrySetStatusAsync(claim, BillingClaimStatus.Completed);
            }
            else if (ClaimedWriter.IsAbandoned(claim, _timeProvider.GetUtcNow()))
            {
                await _claims.TryReleaseAsync(claim);
            }
            else if (claim.PlanHandle is not null)
            {
                pending.Add(claim.PlanHandle);
            }
        }
        return pending;
    }

    /// <summary>Currency and collection method are worth having, but not worth failing a request over.</summary>
    private async Task<MaxioSite?> TryGetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? cached))
        {
            return cached;
        }
        try
        {
            var site = await _gateway.ReadSiteAsync(cancellationToken);
            return _cache.Set(SiteCacheKey, site, SiteCacheDuration);
        }
        catch (BillingProviderException)
        {
            return null; // Logged by the gateway.
        }
    }

    private static async Task<T> WithinAsync<T>(TimeSpan budget, CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        try
        {
            return await work(deadline.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(BillingFailure.Unavailable, "Billing took too long to answer.", ex);
        }
    }

    /// <summary>
    /// The user name, because it is the shop's buyer id and survives a rebuilt user database. Lower case,
    /// because the token carries it the way the user typed it at login.
    /// </summary>
    private static string CustomerReference(string userName) => userName.Trim().ToLowerInvariant();

    private static int NextNumber(IEnumerable<MaxioSubscription> subscriptions, string prefix) =>
        1 + subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();

    private static UserSubscription WithCurrency(UserSubscription subscription, MaxioSite? site) =>
        subscription.Currency is null ? subscription with { Currency = site?.Currency } : subscription;
}
