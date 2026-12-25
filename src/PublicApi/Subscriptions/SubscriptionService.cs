using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionGate
{
    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    public SemaphoreSlim ForUser(string userId) => _gates[(int)((uint)userId.GetHashCode() % (uint)_gates.Length)];
}

public class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioOptions _options;
    private readonly SubscriptionGate _gate;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, IOptions<MaxioOptions> options, SubscriptionGate gate)
        => (_maxio, _db, _options, _gate) = (maxio, db, options.Value, gate);

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    private string ScopeKey(ApplicationUser user, string handle)
    {
        var site = string.IsNullOrWhiteSpace(_options.BaseUrl) ? $"https://{_options.Subdomain}.chargify.com" : _options.BaseUrl;
        var scope = JsonSerializer.Serialize(new[] { site!.TrimEnd('/'), user.Id, _options.ProductFamilyHandle, handle });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    public Task<System.Collections.Generic.IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct) => _maxio.PlansAsync(ct);

    public async Task<System.Collections.Generic.IReadOnlyList<SubscriptionView>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customerId = await _maxio.FindCustomerAsync(CustomerReference(user), ct);
        return customerId == null ? Array.Empty<SubscriptionView>() : await _maxio.CustomerSubscriptionsAsync(customerId.Value, ct);
    }

    public async Task<(SubscriptionView? Subscription, bool InvalidPlan)> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var gate = _gate.ForUser(user.Id);
        await gate.WaitAsync(ct);
        try
        {
            var scopeKey = ScopeKey(user, handle);
            var attempt = await _db.SubscriptionAttempts.SingleOrDefaultAsync(x => x.ScopeKey == scopeKey, ct);
            if (attempt != null) return (await _maxio.FindSubscriptionAsync(attempt.Id, ct), false);

            var plans = await _maxio.PlansAsync(ct);
            if (!plans.Any(x => x.Handle == handle)) return (null, true);
            var customer = await _maxio.EnsureCustomerAsync(CustomerReference(user), user.Email!, ct);
            var collectionMethod = await _maxio.CollectionMethodAsync(ct);
            attempt = new SubscriptionAttempt { Id = Guid.NewGuid(), ScopeKey = scopeKey, UserId = user.Id, FamilyHandle = _options.ProductFamilyHandle, ProductHandle = handle };
            _db.SubscriptionAttempts.Add(attempt);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // The unique database index arbitrates concurrent requests across app instances.
                _db.Entry(attempt).State = EntityState.Detached;
                var winner = await _db.SubscriptionAttempts.SingleOrDefaultAsync(x => x.ScopeKey == scopeKey, ct);
                if (winner == null) throw;
                return (await _maxio.FindSubscriptionAsync(winner.Id, ct), false);
            }
            return (await _maxio.CreateSubscriptionAsync(customer, handle, attempt.Id, collectionMethod, ct), false);
        }
        finally { gate.Release(); }
    }
}
