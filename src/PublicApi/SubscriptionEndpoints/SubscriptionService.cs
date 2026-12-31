using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<IResult> ListPlansAsync(CancellationToken ct);
    Task<IResult> ListMineAsync(ClaimsPrincipal principal, CancellationToken ct);
    Task<IResult> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct);
}

internal sealed class SubscriptionService(MaxioBilling billing, BillingWrites writes, MaxioSettings settings,
    UserManager<ApplicationUser> users) : ISubscriptionService
{
    private sealed record BillingCustomer(int Id);

    public async Task<IResult> ListPlansAsync(CancellationToken ct) =>
        Results.Ok(new SubscriptionPlansResponse(await billing.ListPlansAsync(ct)));

    public async Task<IResult> ListMineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null)
            return Results.Unauthorized();

        var customerId = await billing.FindCustomerAsync(CustomerReference(user), ct);
        var subscriptions = customerId.HasValue
            ? await billing.ListSubscriptionsAsync(customerId.Value, ct)
            : Array.Empty<ShopperSubscription>();
        return Results.Ok(new MySubscriptionsResponse(subscriptions));
    }

    public async Task<IResult> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "An account email is required to subscribe.");

        var handle = request.ProductHandle;
        if (string.IsNullOrWhiteSpace(handle) || !(await billing.ListPlansAsync(ct)).Any(p => p.Handle == handle))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["productHandle"] = new[] { "Choose an available plan." } });

        var reference = CustomerReference(user);
        var customer = await writes.EnsureAsync<BillingCustomer>(ClaimKey(reference),
            async token => await billing.FindCustomerAsync(reference, token) is int id ? new(id) : null,
            async token => new(await billing.CreateCustomerAsync(reference, user.Email, token)),
            c => c.Id, ct);

        var key = ClaimKey(reference, handle);
        var subscription = await writes.EnsureAsync<ShopperSubscription>(key,
            async token => (await billing.ListSubscriptionsAsync(customer.Id, token))
                .FirstOrDefault(s => s.Plan.Handle == handle),
            token => billing.CreateSubscriptionAsync(customer.Id, handle, key, token),
            s => s.Id, ct);

        // A concurrent read can observe Maxio's transient creation state before dates are assigned.
        for (var attempt = 0; attempt < 3 && subscription.State == SubscriptionState.Pending.Value; attempt++)
        {
            await Task.Delay(300, ct);
            subscription = (await billing.ListSubscriptionsAsync(customer.Id, ct))
                .FirstOrDefault(s => s.Id == subscription.Id) ?? subscription;
        }

        return Results.Ok(new SubscribeResponse(request.CorrelationId(), subscription));
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-{user.Id}";

    private string ClaimKey(string reference, string? handle = null)
    {
        var site = string.IsNullOrWhiteSpace(settings.BaseUrl) ? settings.Subdomain : settings.BaseUrl;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{site}\n{reference}\n{handle}")));
    }
}
