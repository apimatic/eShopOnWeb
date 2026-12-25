using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record Enrollment(ShopperSubscription? Subscription, bool IsNew);

internal sealed class SubscriptionBilling(MaxioGateway gateway, BillingClaimStore claims, MaxioSettings settings, ILogger<SubscriptionBilling> log)
{
    public async Task<BillingList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct) =>
        await gateway.GetOffersAsync(await gateway.ReadSiteAsync(ct), ct);

    public async Task<Enrollment> EnrollAsync(ApplicationUser shopper, string plan, CancellationToken ct)
    {
        var site = await gateway.ReadSiteAsync(ct);
        var offers = await gateway.GetOffersAsync(site, ct);
        if (offers.IsTruncated) throw new BillingFailure(503, "The complete subscription catalog is temporarily unavailable.");
        if (!offers.Items.Any(p => p.Handle == plan)) throw new BillingFailure(400, "Select an available subscription plan.");
        var collection = MaxioGateway.ManualCollection(site);

        var customerReference = CustomerReference(shopper.Id);
        var customerId = await EnsureCustomerAsync(shopper, customerReference, ct);
        if (customerId is null) return new(null, false);

        var reference = SubscriptionReference(customerReference, plan);
        var found = await gateway.FindSubscriptionAsync(reference, customerId.Value, plan, ct);
        if (found is not null) return new(found, false);

        var claim = NewClaim(reference, customerReference, customerId, plan);
        if (!await claims.TryInsertAsync(claim, ct))
            return new(await TryResolveAsync(() => FindEnrollmentAsync(claim, ct)), false);

        // The insert commits the may-have-sent state. No later code path can re-send this POST on a miss.
        ShopperSubscription subscription;
        try
        {
            subscription = await gateway.CreateSubscriptionAsync(reference, customerReference, customerId.Value, plan, collection, ct);
        }
        catch (BillingFailure failure)
        {
            var recovered = await TryResolveAsync(() => FindEnrollmentAsync(claim, ct));
            if (recovered is not null)
            {
                await claims.ConfirmAsync(claim, recovered.Id, ct);
                return new(recovered, true);
            }
            if (failure.DefinitelyRejected)
            {
                await claims.ReleaseAsync(claim, ct);
                throw;
            }
            return new(null, false);
        }

        await claims.ConfirmAsync(claim, subscription.Id, ct);
        return new(subscription, true);
    }

    public async Task<BillingList<ShopperSubscription>> GetAccountAsync(string userId, CancellationToken ct)
    {
        await gateway.ReadSiteAsync(ct);
        var reference = CustomerReference(userId);
        var customerId = await gateway.FindCustomerAsync(reference, ct);
        if (customerId is null) return new([], false);
        var page = await gateway.ListSubscriptionsAsync(customerId.Value, ct);
        var owned = page.Items
            .Where(s => s.Product?.Handle is { } handle && s.Reference == SubscriptionReference(reference, handle))
            .Select(s => MaxioGateway.VerifySubscription(s, s.Reference!, customerId.Value, s.Product!.Handle!))
            .ToArray();
        if (owned.Select(s => s.PlanHandle).Distinct(StringComparer.Ordinal).Count() != owned.Length)
            throw BillingFailure.InvalidProviderResponse();
        return new(owned, page.IsTruncated);
    }

    private async Task<int?> EnsureCustomerAsync(ApplicationUser shopper, string reference, CancellationToken ct)
    {
        var found = await gateway.FindCustomerAsync(reference, ct);
        if (found is not null) return found;
        if (string.IsNullOrWhiteSpace(shopper.Email)) throw new BillingFailure(400, "Add an email address to your account before subscribing.");
        var claim = NewClaim(reference, reference, null, null);
        if (!await claims.TryInsertAsync(claim, ct))
            return await TryResolveAsync(() => gateway.FindCustomerAsync(reference, ct));
        int id;
        try
        {
            id = await gateway.CreateCustomerAsync(reference, shopper.Email, ct);
        }
        catch (BillingFailure failure)
        {
            var recovered = await TryResolveAsync(() => gateway.FindCustomerAsync(reference, ct));
            if (recovered is not null)
            {
                await claims.ConfirmAsync(claim, recovered.Value, ct);
                return recovered;
            }
            if (failure.DefinitelyRejected)
            {
                await claims.ReleaseAsync(claim, ct);
                throw;
            }
            return null;
        }
        await claims.ConfirmAsync(claim, id, ct);
        return id;
    }

    internal async Task ReconcileOneAsync(CancellationToken ct)
    {
        var claim = await claims.OldestPendingAsync(DateTimeOffset.UtcNow.AddSeconds(-30), ct);
        if (claim is null) return;
        await claims.RecordCheckAsync(claim, ct);
        await gateway.ReadSiteAsync(ct);
        var id = claim.PlanHandle is null
            ? await gateway.FindCustomerAsync(claim.CustomerReference, ct)
            : (await FindEnrollmentAsync(claim, ct))?.Id;
        if (id is { } found) await claims.ConfirmAsync(claim, found, ct);
    }

    private async Task<ShopperSubscription?> FindEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        var customerId = claim.CustomerId!.Value;
        var match = await gateway.FindSubscriptionAsync(claim.Reference, customerId, claim.PlanHandle!, ct);
        if (match is not null) return match;
        var account = await gateway.ListSubscriptionsAsync(customerId, ct);
        var matches = account.Items.Where(s => s.Reference == claim.Reference).Take(2).ToArray();
        if (matches.Length > 1) throw BillingFailure.InvalidProviderResponse();
        return !account.IsTruncated && matches.Length == 1
            ? MaxioGateway.VerifySubscription(matches[0], claim.Reference, customerId, claim.PlanHandle!) : null;
    }

    private async Task<T?> TryResolveAsync<T>(Func<Task<T?>> find)
    {
        try { return await find(); }
        catch (BillingFailure ex)
        {
            log.LogWarning("Billing reconciliation remains pending ({Status})", ex.Status);
            return default;
        }
    }

    private BillingClaim NewClaim(string reference, string customerReference, int? customerId, string? plan) => new()
    {
        Reference = reference, Site = settings.SiteKey, CustomerReference = customerReference, CustomerId = customerId,
        PlanHandle = plan, LastCheckedAt = DateTimeOffset.UtcNow
    };

    private string CustomerReference(string userId) => "eshop-c1-" + BillingConfiguration.Digest($"{settings.SiteKey}:{userId}");
    private static string SubscriptionReference(string customerReference, string plan) =>
        "eshop-s1-" + BillingConfiguration.Digest($"{customerReference}:{plan}");
}

internal sealed class BillingReconciler(IServiceScopeFactory scopes, Microsoft.Extensions.Configuration.IConfiguration configuration,
    ILogger<BillingReconciler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!BillingConfiguration.IsEnabled(configuration)) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await scope.ServiceProvider.GetRequiredService<SubscriptionBilling>().ReconcileOneAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning("Billing reconciliation will resume on a future pass ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
