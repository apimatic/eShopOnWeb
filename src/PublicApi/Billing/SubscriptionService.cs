using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionService
{
    Task<PlanList> PlansAsync(CancellationToken ct);
    Task<SubscriptionList> MineAsync(ClaimsPrincipal principal, CancellationToken ct);
    Task<SubscriptionDetails> SubscribeAsync(ClaimsPrincipal principal, string? productHandle, CancellationToken ct);
}

internal sealed class SubscriptionService(MaxioBilling billing, BillingWrites writes, UserManager<ApplicationUser> users)
    : ISubscriptionService
{
    private sealed record Customer(int Id);

    public Task<PlanList> PlansAsync(CancellationToken ct) => billing.PlansAsync(ct);

    public async Task<SubscriptionList> MineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await UserAsync(principal);
        var id = await billing.CustomerAsync(user.Id, ct);
        return id.HasValue ? await billing.SubscriptionsAsync(id.Value, ct) : new SubscriptionList([]);
    }

    public async Task<SubscriptionDetails> SubscribeAsync(ClaimsPrincipal principal, string? productHandle,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
            throw new BillingException(400, "A productHandle is required.");

        var user = await UserAsync(principal);
        var catalog = await billing.PlansAsync(ct);
        var plan = catalog.Plans.SingleOrDefault(p => p.ProductHandle == productHandle);
        if (plan == null)
            throw catalog.IsTruncated ? new BillingException(503, "The plan catalog is incomplete.")
                : new BillingException(400, "This plan is unavailable.");

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "An account email is required for billing.");

        var customer = await writes.EnsureAsync<Customer>(writes.Claim(user.Id),
            async token => await billing.CustomerAsync(user.Id, token) is int id ? new Customer(id) : null,
            async token => new Customer(await billing.CreateCustomerAsync(user, token)),
            c => c.Id, ct);

        var claim = writes.Claim(user.Id, plan.ProductHandle, customer.Id);
        return await writes.EnsureAsync<SubscriptionDetails>(claim,
            async token => (await billing.SubscriptionsAsync(customer.Id, token)).Subscriptions
                .FirstOrDefault(s => s.Plan.ProductHandle == plan.ProductHandle),
            token => billing.CreateSubscriptionAsync(customer.Id, plan.ProductHandle, claim.Id, token),
            s => s.Id, ct);
    }

    private async Task<ApplicationUser> UserAsync(ClaimsPrincipal principal) =>
        await users.GetUserAsync(principal) ?? throw new BillingException(401, "Sign in again to access billing.");
}
