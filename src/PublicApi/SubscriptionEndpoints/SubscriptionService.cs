using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
    UserManager<ApplicationUser> users, BillingWrites writes)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly string _family = settings.Value.ProductFamilyHandle!;

    public Task<ApplicationUser?> ShopperAsync(ClaimsPrincipal principal) =>
        users.GetUserId(principal) != null ? users.GetUserAsync(principal) :
        principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    public async Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<PlanDto>();
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _family,
                IncludeArchived = false,
                Page = page,
                PerPage = pageSize
            }, cancellationToken: ct) ?? throw new InvalidBillingResponseException();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ArchivedAt != null || product.ProductFamily?.ArchivedAt != null
                    || string.IsNullOrWhiteSpace(product.Handle)
                    || (product.ProductFamily?.Handle is string family && family != _family))
                    continue;

                plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize)
                return plans;
        }
        throw new InvalidBillingResponseException();
    }

    public async Task<SubscriptionDto?> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (!(await PlansAsync(ct)).Any(plan => plan.Handle == handle))
            return null;

        var reference = CustomerReference(user);
        var customer = await writes.EnsureAsync(reference,
            token => FindCustomerAsync(reference, token),
            token => CreateCustomerAsync(user, reference, token), customer => customer.Id!.Value, ct);

        var id = customer.Id!.Value;
        var enrollment = "eshop-sub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}/{handle}")));
        var subscription = await writes.EnsureAsync(enrollment,
            token => FindEnrollmentAsync(id, handle, enrollment, token),
            token => CreateSubscriptionAsync(id, handle, enrollment, token), sub => sub.Id!.Value, ct);
        return ToSubscription(subscription);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer == null)
            return [];

        return (await ListAsync(customer.Id!.Value, ct)).Select(ToSubscription).ToList();
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return CheckCustomer(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        // Identity has no given/family name columns. Never accept account data from the request.
        var customer = new CreateCustomer
        {
            FirstName = "eShop",
            LastName = "Shopper",
            Email = user.Email!,
            Reference = reference
        };
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest { Customer = customer }
        }, NoRetry, ct);
        return CheckCustomer(response, reference);
    }

    private static Customer CheckCustomer(CustomerResponse? response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new InvalidBillingResponseException();

    private async Task<IReadOnlyList<Subscription>> ListAsync(int customerId, CancellationToken ct)
    {
        var responses = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw new InvalidBillingResponseException();
        var subscriptions = new List<Subscription>();
        foreach (var response in responses)
        {
            var sub = CheckSubscription(response, customerId);
            if (sub.Product?.Handle != null && (sub.Product.ProductFamily?.Handle is not string family || family == _family))
                subscriptions.Add(sub);
        }
        return subscriptions;
    }

    private async Task<Subscription?> FindEnrollmentAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var subscriptions = await ListAsync(customerId, ct);
            var match = subscriptions.FirstOrDefault(x => x.Reference == reference)
                ?? subscriptions.FirstOrDefault(x => x.Product?.Handle == handle);
            if (match == null)
            {
                if (attempt == 0)
                    return null;
                break;
            }
            if (match.Product?.Handle != handle || match.State == null)
                throw new InvalidBillingResponseException();
            if (match.State == SubscriptionState.FailedToCreate)
                throw new InvalidBillingResponseException();
            if (match.State != SubscriptionState.Pending)
                return match;

            // A signup may be visible as pending even if Maxio ultimately refuses it.
            await Task.Delay(250, ct);
        }
        throw new BillingPendingException();
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, NoRetry, ct);

        var sub = CheckSubscription(response, customerId);
        if (sub.Product?.Handle != handle || (sub.Reference != null && sub.Reference != reference)
            || sub.State == null || sub.State == SubscriptionState.Pending || sub.State == SubscriptionState.FailedToCreate)
            throw new InvalidBillingResponseException();
        return sub;
    }

    private static Subscription CheckSubscription(SubscriptionResponse? response, int customerId) =>
        response?.Subscription is { Id: > 0 } sub && (sub.Customer == null || sub.Customer.Id == customerId)
            ? sub : throw new InvalidBillingResponseException();

    private static SubscriptionDto ToSubscription(Subscription sub) =>
        new(sub.Id!.Value, ToPlan(sub.Product!, sub.ProductPriceInCents), sub.Currency,
            sub.State?.Value ?? throw new InvalidBillingResponseException(), sub.NextAssessmentAt);

    private static PlanDto ToPlan(Product product, long? subscribedPrice = null) =>
        new(product.Handle!, product.Name ?? throw new InvalidBillingResponseException(),
            subscribedPrice ?? product.PriceInCents ?? throw new InvalidBillingResponseException(),
            product.Interval ?? throw new InvalidBillingResponseException(),
            product.IntervalUnit?.Value ?? throw new InvalidBillingResponseException());
}
