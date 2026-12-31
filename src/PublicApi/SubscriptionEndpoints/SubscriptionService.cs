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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService(
    MaxioAdvancedBillingClient client, MaxioSettings settings,
    UserManager<ApplicationUser> users, BillingWrites writes)
{
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        const int pageLimit = 50;
        var plans = new List<PlanDto>();
        for (var page = 1; page <= pageLimit; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                    IncludeArchived = false,
                    Page = page,
                    PerPage = pageSize
                }, cancellationToken: ct);

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle) && InFamily(product))
                    plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize)
                return new ListPlansResponse { Plans = plans };
        }
        return new ListPlansResponse { Plans = plans, IsTruncated = true };
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await GetUserAsync(principal);
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        var subscriptions = customer is null ? [] : await ListAsync(customer.Id!.Value, ct);
        if (customer is not null)
            await ConfirmPendingAsync(customer, subscriptions, ct);
        return new MySubscriptionsResponse { Subscriptions = subscriptions.Select(ToSubscription).ToList() };
    }

    public async Task<SubscribeResponse> SubscribeAsync(ClaimsPrincipal principal, string handle, CancellationToken ct)
    {
        var user = await GetUserAsync(principal);
        var catalog = await ListPlansAsync(ct);
        if (!catalog.Plans.Any(plan => plan.Handle == handle))
        {
            if (catalog.IsTruncated)
                throw new InvalidBillingResponseException();
            throw new PlanUnavailableException();
        }

        var reference = CustomerReference(user);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            (customer, _) = await writes.CreateOnceAsync(ClaimKey(reference),
                token => CreateCustomerAsync(user, reference, token),
                token => FindCustomerAsync(reference, token), c => c.Id!.Value, ct);
        }

        var customerId = customer.Id!.Value;
        var subscriptions = await ListAsync(customerId, ct);
        await ConfirmPendingAsync(customer, subscriptions, ct);
        var existing = subscriptions.FirstOrDefault(s => s.Product!.Handle == handle);
        if (existing is not null)
            return new SubscribeResponse { Subscription = ToSubscription(existing) };

        var subscriptionRef = "eshop-" + Hash(reference + ":" + handle)[..32];
        var result = await writes.CreateOnceAsync(ClaimKey(subscriptionRef),
            token => CreateSubscriptionAsync(customerId, handle, subscriptionRef, token),
            async token => (await ListAsync(customerId, token))
                .FirstOrDefault(s => s.Reference == subscriptionRef && s.Product!.Handle == handle),
            s => s.Id!.Value, ct);

        return new SubscribeResponse { Subscription = ToSubscription(result.Value), Created = result.Created };
    }

    private async Task<ApplicationUser> GetUserAsync(ClaimsPrincipal principal)
    {
        // Older eShop tokens carry only the name. Never fall back from an invalid ID.
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier) is { } id
            ? await users.FindByIdAsync(id)
            : principal.Identity?.Name is { } name ? await users.FindByNameAsync(name) : null;
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new UnauthorizedAccessException();
        return user;
    }

    private Task ConfirmPendingAsync(Customer customer, List<Subscription> subscriptions, CancellationToken ct)
    {
        var confirmed = new Dictionary<string, int> { [ClaimKey(customer.Reference!)] = customer.Id!.Value };
        foreach (var subscription in subscriptions)
        {
            if (subscription is { Reference: not null, Id: > 0 })
                confirmed[ClaimKey(subscription.Reference)] = subscription.Id.Value;
        }
        return writes.ConfirmPendingAsync(confirmed, ct);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string ClaimKey(string reference) =>
        Hash((string.IsNullOrWhiteSpace(settings.BaseUrl) ? settings.Subdomain : settings.BaseUrl) + ":" + reference);

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference,
                    Email = user.Email!,
                    FirstName = "eShop",
                    LastName = "Shopper"
                }
            }
        }, SingleAttempt, ct);
        return VerifyCustomer(response.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new InvalidBillingResponseException();

    private async Task<List<Subscription>> ListAsync(int customerId, CancellationToken ct)
    {
        var responses = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in responses)
        {
            var subscription = item?.Subscription ?? throw new InvalidBillingResponseException();
            if (subscription.Customer?.Id is int owner && owner != customerId)
                throw new InvalidBillingResponseException();
            if (subscription.Product is { } product && InFamily(product))
                subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, SingleAttempt, ct);

        var subscription = response.Subscription;
        if (subscription?.Product?.Handle != handle || !InFamily(subscription.Product) ||
            subscription.Customer?.Id is int id && id != customerId ||
            subscription.Reference is not null && subscription.Reference != reference)
            throw new InvalidBillingResponseException();
        _ = ToSubscription(subscription);
        return subscription;
    }

    private bool InFamily(Product product) =>
        product.ProductFamily?.Handle is not { } family || family == settings.ProductFamilyHandle;

    private static PlanDto ToPlan(Product product) =>
        product is { Handle: not null, Name: not null, PriceInCents: >= 0, Interval: > 0, IntervalUnit: not null }
            ? new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value)
            : throw new InvalidBillingResponseException();

    private static SubscriptionDto ToSubscription(Subscription subscription) =>
        subscription is { Id: > 0, State: not null, Product: not null }
            ? new(subscription.Id.Value, ToPlan(subscription.Product), subscription.State.Value,
                subscription.NextAssessmentAt, subscription.Currency)
            : throw new InvalidBillingResponseException();
}

internal sealed class PlanUnavailableException : Exception;
