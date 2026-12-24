using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound memory use while serializing double-clicks locally. The DB key, not
    // these locks, protects the charge across processes. No DB lock spans HTTP.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;
    private readonly AppIdentityDbContext _db;

    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioClient client, AppIdentityDbContext db, ILogger<MaxioBilling> logger)
    {
        _logger = logger;
        _client = client;
        _db = db;
    }

    public async Task<SubscriptionCatalog> ListPlansAsync(CancellationToken ct) => (await _client.GetCatalogAsync(ct)).Catalog;

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), ct);
        return customer == null ? Array.Empty<ShopperSubscription>() : await _client.ListSubscriptionsAsync(customer, ct);
    }

    public async Task<SignupResult> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            var (catalog, collectionMethod) = await _client.GetCatalogAsync(ct);
            if (!catalog.Plans.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingError.InvalidPlan);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, ct);
            var existing = (await _client.ListSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == productHandle);
            if (existing != null) return new SignupResult(existing, false);

            var key = Encoding.UTF8.GetBytes($"{_client.Site}\n{customer.Reference}\n{productHandle}");
            var signup = new SubscriptionSignup
            {
                Reference = Convert.ToHexString(SHA256.HashData(key)),
                StartedAt = DateTimeOffset.UtcNow
            };
            await ReserveAsync(signup, ct);
            try
            {
                // Once reserved, finish the bounded POST even if the browser disconnects.
                var subscription = await _client.CreateSubscriptionAsync(customer, productHandle, signup.Reference,
                    collectionMethod, CancellationToken.None);
                return new SignupResult(subscription, true);
            }
            catch (BillingException ex) when (ex.RequestDeclined)
            {
                // Only an explicit rejection is safe to retry. A timeout,
                // disconnect or malformed response may follow a successful charge.
                _db.Remove(signup);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Maxio signup {Reference} needs reconciliation after {Error}", signup.Reference, ex.Error);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer != null) return customer;
        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            // Maxio enforces unique customer references. Another host may have won.
            customer = await _client.FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task ReserveAsync(SubscriptionSignup signup, CancellationToken ct)
    {
        var signups = _db.Set<SubscriptionSignup>();
        if (await signups.AnyAsync(s => s.Reference == signup.Reference, ct))
        {
            _logger.LogWarning("Maxio signup {Reference} not yet confirmed", signup.Reference);
            throw new BillingException(BillingError.SignupPending);
        }

        signups.Add(signup);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            if (await signups.AnyAsync(s => s.Reference == signup.Reference, ct))
                throw new BillingException(BillingError.SignupPending);
            throw new BillingException(BillingError.Unavailable);
        }
    }
}
