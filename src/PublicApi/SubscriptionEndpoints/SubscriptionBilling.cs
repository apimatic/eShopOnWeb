using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioClient maxio, AppIdentityDbContext db, ILogger<SubscriptionBilling> logger) : ISubscriptionBilling
{
    // Keep same-process double clicks on the replay path, including with EF's InMemory provider.
    // The database primary key (not these locks) arbitrates creates across SQL-backed replicas.
    private static readonly SemaphoreSlim[] SignupLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<SubscriptionPlanDto[]> ListPlansAsync(CancellationToken ct)
    {
        var productsTask = maxio.ListProductsAsync(ct);
        var siteTask = maxio.ReadSiteAsync(ct);
        await Task.WhenAll(productsTask, siteTask);
        var currency = (await siteTask).Currency;
        if (string.IsNullOrWhiteSpace(currency))
            throw new MaxioException(502, "Maxio did not supply the catalog currency.");

        return (await productsTask).Where(IsAvailable)
            .Select(x => new SubscriptionPlanDto(x.Handle!, x.Name, x.Description, x.PriceInCents,
                currency, x.Interval, x.IntervalUnit)).ToArray();
    }

    public async Task<SubscriptionDto[]> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), ct);
        if (customer is null)
            return [];

        return (await maxio.ListSubscriptionsAsync(customer.Id, ct))
            .Select(ToDto).ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = "eshop:sub:" + Fingerprint(customerReference, planHandle);
        var key = Fingerprint(maxio.ApiBaseAddress.AbsoluteUri.TrimEnd('/'), subscriptionReference);
        var gate = SignupLocks[key.GetHashCode(StringComparison.Ordinal) & (SignupLocks.Length - 1)];
        await gate.WaitAsync(ct);
        try
        {
            var customer = await maxio.FindCustomerAsync(customerReference, ct);
            if (customer is not null && await FindSignupAsync(customer.Id, subscriptionReference, ct) is { } existing)
                return (ToDto(existing), false);

            if (await db.SubscriptionSignups.AnyAsync(x => x.Key == key, ct))
                throw Pending();

            // Never accept a caller-supplied Maxio customer, price or arbitrary product.
            var products = await maxio.ListProductsAsync(ct);
            if (!products.Any(x => IsAvailable(x) && x.Handle == planHandle))
                throw new MaxioException(404, "That plan is not available for subscription.");

            // The cardless flow uses manual collection; Maxio uses different enum values
            // for Relationship Invoicing and legacy Statements Architecture.
            var site = await maxio.ReadSiteAsync(ct);
            var collection = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

            if (customer is null)
            {
                if (string.IsNullOrWhiteSpace(user.Email))
                    throw new MaxioException(422, "An account email is required to subscribe.");
                customer = await EnsureCustomerAsync(customerReference, user.Email, ct);
            }

            if (!await TryReserveAsync(key, ct))
            {
                var concurrent = await FindSignupAsync(customer.Id, subscriptionReference, ct);
                return concurrent is not null ? (ToDto(concurrent), false) : throw Pending();
            }

            // A disconnected caller should not interrupt an already reserved signup. The client
            // timeout still bounds the write. Keep the reservation even on timeout or rejection:
            // Maxio does not promise idempotent subscription creation or read-after-write visibility.
            try
            {
                var subscription = await maxio.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference, collection, CancellationToken.None);
                return (ToDto(subscription), true);
            }
            catch (MaxioException ex)
            {
                logger.LogWarning("Kept signup reservation {SignupKey} for Maxio subscription reference {SubscriptionReference} after HTTP {StatusCode}.",
                    key, subscriptionReference, ex.StatusCode);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> TryReserveAsync(string key, CancellationToken ct)
    {
        var reservation = db.SubscriptionSignups.Add(new SubscriptionSignup { Key = key, ReservedAt = DateTimeOffset.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            reservation.State = EntityState.Detached;
            if (await db.SubscriptionSignups.AnyAsync(x => x.Key == key, ct))
                return false;

            logger.LogWarning("Could not persist the write reservation for a Maxio signup.");
            throw new MaxioException(503, "Could not reserve the subscription signup.");
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        try
        {
            return await maxio.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException ex) when (ex.StatusCode == 422)
        {
            // Another instance may have just created the same unique customer reference.
            var customer = await maxio.FindCustomerAsync(reference, ct);
            if (customer is not null)
                return customer;
            throw;
        }
    }

    private async Task<MaxioSubscription?> FindSignupAsync(long customerId, string reference, CancellationToken ct) =>
        (await maxio.ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(x => x.Reference == reference);

    private static bool IsAvailable(MaxioProduct x) =>
        !string.IsNullOrWhiteSpace(x.Handle) && x.ArchivedAt is null && !x.RequireCreditCard;

    private static SubscriptionDto ToDto(MaxioSubscription x) => new(x.Id, x.Product?.Handle, x.Product?.Name,
        x.ProductPriceInCents, x.Currency, x.State, x.NextAssessmentAt);

    private static string CustomerReference(string userId) => $"eshop:customer:{userId}";

    private static string Fingerprint(string first, string second) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{first.Length}:{first}{second}"))).ToLowerInvariant();

    private static MaxioException Pending() => new(409,
        "A signup was already submitted or is in progress. Check your subscriptions before trying again.");
}
