using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
    UserManager<ApplicationUser> users, BillingWrites writes)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly string _family = settings.Value.ProductFamilyHandle;

    public async Task<ListPlansResponse> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 25; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = $"handle:{_family}",
                IncludeArchived = false,
                Page = page,
                PerPage = pageSize
            }, cancellationToken: ct) ?? throw BillingProblem.InvalidResponse();

            foreach (var response in products)
            {
                var product = response?.Product ?? throw BillingProblem.InvalidResponse();
                if (product.ArchivedAt != null || product.RequireCreditCard == true ||
                    string.IsNullOrWhiteSpace(product.Handle) ||
                    (product.ProductFamily?.Handle is { } family && family != _family))
                    continue;
                plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize)
                return new(plans);
        }
        throw new BillingProblem(502, "The billing catalog exceeded the page limit.");
    }

    public async Task<(SubscriptionDetails Value, bool Created)> SubscribeAsync(
        ClaimsPrincipal principal, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingProblem(400, "A productHandle is required.");

        var user = await ShopperAsync(principal);
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingProblem(400, "Your account needs an email address.");

        var plans = await PlansAsync(ct);
        if (!plans.Plans.Any(p => p.Handle == handle))
            throw new BillingProblem(400, "Select a productHandle from the available plans.");

        var reference = CustomerReference(user);
        var (customer, _) = await writes.EnsureAsync(user.Id, null,
            token => FindCustomerAsync(reference, token),
            (_, token) => CreateCustomerAsync(user.Email, reference, token),
            c => c.Id!.Value, ct);

        var customerId = customer.Id!.Value;
        var (subscription, created) = await writes.EnsureAsync(user.Id, handle,
            async token => (await ListAsync(customerId, token)).FirstOrDefault(s => s.Plan.Handle == handle),
            (key, token) => CreateSubscriptionAsync(customerId, handle, key, token),
            s => s.Id, ct);

        // A simultaneous request can see a subscription before its first assessment is scheduled.
        for (var attempt = 0; attempt < 3 && subscription.State == SubscriptionState.Pending.Value; attempt++)
        {
            await Task.Delay(300 << attempt, ct);
            var refreshed = await ListAsync(customerId, ct);
            subscription = refreshed.FirstOrDefault(s => s.Id == subscription.Id) ?? subscription;
        }
        return (subscription, created);
    }

    public async Task<MySubscriptionsResponse> MineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await ShopperAsync(principal);
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        return new(customer == null ? [] : await ListAsync(customer.Id!.Value, ct));
    }

    private async Task<ApplicationUser> ShopperAsync(ClaimsPrincipal principal) =>
        await users.GetUserAsync(principal) ?? throw new BillingProblem(401, "Sign in again.");

    private static string CustomerReference(ApplicationUser user) => $"eshop-{user.Id}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference },
                cancellationToken: ct);
            return VerifyCustomer(response?.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer : throw BillingProblem.InvalidResponse();

    private async Task<Customer> CreateCustomerAsync(string email, string reference, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference,
                    Email = email,
                    // ApplicationUser has no given or family name fields.
                    FirstName = "eShop",
                    LastName = "Shopper"
                }
            }
        }, WriteOptions, ct);
        return VerifyCustomer(response?.Customer, reference);
    }

    private async Task<IReadOnlyList<SubscriptionDetails>> ListAsync(int customerId, CancellationToken ct)
    {
        var responses = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId },
            cancellationToken: ct) ?? throw BillingProblem.InvalidResponse();
        var result = new List<SubscriptionDetails>();
        foreach (var response in responses)
        {
            var sub = response?.Subscription ?? throw BillingProblem.InvalidResponse();
            // Component-only subscriptions have no product. A product missing its family
            // cannot safely be classified as unrelated to an enrollment.
            if (sub.Product == null)
                continue;
            if (string.IsNullOrWhiteSpace(sub.Product.ProductFamily?.Handle))
                throw BillingProblem.InvalidResponse();
            if (sub.Product.ProductFamily.Handle != _family)
                continue;
            result.Add(ToDetails(sub, customerId));
        }
        return result;
    }

    private async Task<SubscriptionDetails> CreateSubscriptionAsync(int customerId, string handle, string key,
        CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    Reference = key,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        var sub = response?.Subscription;
        if (sub?.Product?.Handle != handle || sub.Product.ProductFamily?.Handle != _family)
            throw BillingProblem.InvalidResponse();
        return ToDetails(sub, customerId);
    }

    private static SubscriptionDetails ToDetails(Subscription sub, int customerId)
    {
        if (sub.Id is not > 0 || sub.State == null || sub.Product == null || sub.Customer?.Id != customerId)
            throw BillingProblem.InvalidResponse();
        return new(sub.Id.Value, ToPlan(sub.Product), sub.Currency, sub.State.Value,
            sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is null || product.Interval is not > 0 || product.IntervalUnit == null)
            throw BillingProblem.InvalidResponse();
        return new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value,
            product.IntervalUnit.Value);
    }
}
