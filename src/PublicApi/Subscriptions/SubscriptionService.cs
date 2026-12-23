using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService(MaxioBilling billing, BillingClaimStore claims,
    IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
{
    public Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken token) => billing.PlansAsync(token);

    public async Task<IReadOnlyList<ShopperSubscription>> MineAsync(ApplicationUser user, CancellationToken token)
    {
        var reference = CustomerReference(user);
        var customer = await billing.FindCustomerAsync(reference, token);
        if (customer == null)
            return [];

        var items = await billing.SubscriptionsAsync(customer.Id, token);
        return items.Select(MaxioBilling.ToSubscription).ToList();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken token)
    {
        var plans = await PlansAsync(token);
        if (!plans.Any(p => p.Handle == handle))
            throw new PlanUnavailableException();

        var customerReference = CustomerReference(user);
        var id = await EnsureCustomerAsync(customerReference, user.Email!, token);
        var reference = "sub-" + Hash(customerReference + ":" + handle);

        async Task<ShopperSubscription?> FindAsync(CancellationToken ct)
        {
            var items = await billing.SubscriptionsAsync(id, ct);
            var match = items.FirstOrDefault(s => s.Reference == reference && s.Product?.Handle == handle)
                ?? items.FirstOrDefault(s => s.Product?.Handle == handle);
            return match == null ? null : MaxioBilling.ToSubscription(match);
        }

        var existing = await FindAsync(token);
        if (existing != null)
        {
            await claims.CompleteAsync(reference, existing.Id, token);
            return (existing, false);
        }

        return await CreateOnceAsync(reference, id,
            ct => billing.CreateSubscriptionAsync(id, handle, reference, ct),
            FindAsync, subscription => subscription.Id, token);
    }

    private async Task<int> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var customer = await billing.FindCustomerAsync(reference, token);
        if (customer != null)
        {
            await claims.CompleteAsync(reference, customer.Id, token);
            return customer.Id;
        }

        var result = await CreateOnceAsync(reference, null,
            ct => billing.CreateCustomerAsync(reference, email, ct),
            ct => billing.FindCustomerAsync(reference, ct), c => c.Id, token);
        return result.Value.Id;
    }

    // The insert commits before HTTP. Never hold a database transaction across a network call.
    private async Task<(T Value, bool Created)> CreateOnceAsync<T>(string reference, int? customerId,
        Func<CancellationToken, Task<T>> create, Func<CancellationToken, Task<T?>> read,
        Func<T, int> getId, CancellationToken token) where T : class
    {
        if (!await claims.TryClaimAsync(reference, settings.Value.SiteKey, customerId, token))
        {
            var duplicate = await read(token);
            if (duplicate == null)
                throw new BillingPendingException();
            return (duplicate, false);
        }

        T value;
        try
        {
            value = await create(token);
        }
        catch (Exception ex) when (ex is SdkException or InvalidDataException or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var refused = ex is AuthSchemeException ||
                ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                    and not HttpStatusCode.RequestTimeout };
            if (refused)
                await claims.ReleaseAsync(reference, recovery.Token);

            if (refused && ex is not ApiException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity })
                throw;

            // The caller may have disconnected after Maxio committed. Use an independent token.
            try
            {
                var found = await read(recovery.Token);
                if (found != null)
                {
                    if (!refused)
                        await claims.CompleteAsync(reference, getId(found), recovery.Token);
                    return (found, false);
                }
            }
            catch (Exception failure) when (failure is SdkException or InvalidDataException or OperationCanceledException)
            {
                logger.LogWarning("Billing reconciliation unavailable ({Kind})", failure.GetType().Name);
            }
            if (refused)
                throw;

            logger.LogError("Unconfirmed billing write {Reference} ({Kind})", reference, ex.GetType().Name);
            throw new BillingPendingException();
        }

        await claims.CompleteAsync(reference, getId(value), token);
        return (value, true);
    }

    private string CustomerReference(ApplicationUser user)
    {
        var site = settings.Value;
        return "eshop-" + Hash(site.Site + ":" + user.Id);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed class PlanUnavailableException : Exception;
internal sealed class BillingPendingException : Exception;
