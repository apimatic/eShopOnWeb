using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSubscriptions(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> settings,
    BillingClaimStore claims,
    ILogger<MaxioSubscriptions> logger)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly MaxioSettings _settings = settings.Value;

    public async Task<List<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct) ?? throw BillingException.InvalidResponse();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw BillingException.InvalidResponse();
                if (product.ProductFamily is { ArchivedAt: null } family &&
                    family.Handle == _settings.ProductFamilyHandle && product.ArchivedAt == null &&
                    product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(ToPlan(product));
                }
            }

            if (products.Count < pageSize)
                return plans;
        }

        throw new BillingException(502, "The billing catalog exceeded the page limit. No partial list was returned.");
    }

    public async Task<List<SubscriptionDetails>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        return customer == null ? [] : await ListAsync(customer.Id!.Value, ct);
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A productHandle is required.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "An account email address is required for billing.");

        var plans = await PlansAsync(ct);
        if (!plans.Any(plan => plan.Handle == handle))
            throw new BillingException(400, "Select a plan from the current subscription catalog.");

        var reference = CustomerReference(user);
        var (customer, _) = await CreateOnceAsync("customer", reference,
            token => FindCustomerAsync(reference, token),
            token => CreateCustomerAsync(user, reference, token),
            value => value.Id!.Value, ct);
        var customerId = customer.Id!.Value;

        var enrollmentReference = "eshop-" + Hash(reference + ":" + handle);
        return await CreateOnceAsync("subscription", enrollmentReference,
            async token => (await ListAsync(customerId, token)).FirstOrDefault(s => s.Plan.Handle == handle),
            token => EnrollAsync(customerId, handle, enrollmentReference, token),
            subscription => subscription.Id, ct);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return VerifiedCustomer(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Customer VerifiedCustomer(CustomerResponse? response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw BillingException.InvalidResponse();

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var names = user.Email!.Split('@')[0].Split(new[] { '.', '_', '-' }, 2, StringSplitOptions.RemoveEmptyEntries);
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = names.FirstOrDefault() ?? "eShop",
                    LastName = names.ElementAtOrDefault(1) ?? "Shopper",
                    Email = user.Email,
                    Reference = reference
                }
            }
        }, WriteOptions, ct);
        return VerifiedCustomer(response, reference);
    }

    private async Task<List<SubscriptionDetails>> ListAsync(int customerId, CancellationToken ct)
    {
        var items = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw BillingException.InvalidResponse();

        var subscriptions = new List<SubscriptionDetails>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw BillingException.InvalidResponse();
            // Maxio also supports productless subscriptions outside this plan catalog.
            if (subscription.Product == null)
                continue;

            subscriptions.Add(ToDetails(subscription, customerId));
        }
        return subscriptions;
    }

    private async Task<SubscriptionDetails> EnrollAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    // Bill by invoice. This flow does not collect a payment profile.
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, WriteOptions, ct);

        if (response?.Subscription?.Product?.Handle != handle)
            throw BillingException.InvalidResponse();

        return ToDetails(response.Subscription, customerId);
    }

    private static SubscriptionDetails ToDetails(Subscription subscription, int customerId)
    {
        if (subscription.Id is not > 0 || subscription.State == null || subscription.Product == null ||
            (subscription.Customer?.Id is int owner && owner != customerId))
            throw BillingException.InvalidResponse();

        return new SubscriptionDetails(subscription.Id.Value, ToPlan(subscription.Product), subscription.State.Value,
            subscription.NextAssessmentAt ?? (subscription.State == SubscriptionState.Active
                ? subscription.CurrentPeriodEndsAt : null), subscription.Currency);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw BillingException.InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit.Value);
    }

    private async Task<(T Result, bool Created)> CreateOnceAsync<T>(string operation, string reference,
        Func<CancellationToken, Task<T?>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int> providerId, CancellationToken ct) where T : class
    {
        if (await lookup(ct) is { } existing)
            return (existing, false);

        var key = Hash($"{_settings.BaseUrl ?? _settings.Subdomain}:{operation}:{reference}");
        var claim = await claims.TryClaimAsync(key, ct);
        if (claim == null)
        {
            if (await lookup(ct) is { } concurrent)
                return (concurrent, false);
            throw new BillingException(409, "Billing is still confirming this request. Check my-subscriptions.");
        }

        T result;
        try
        {
            result = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            // The POST might have succeeded even if the caller disconnected. Never replay it here.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var status = (int?)(ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing {Operation} write needs reconciliation ({Failure}, HTTP {Status})",
                operation, ex.GetType().Name, status);

            var refused = status is >= 400 and < 500 and not 408 || ex is AuthSchemeException;
            if (refused)
                await claims.ReleaseAsync(claim, recovery.Token);

            if (refused && status is not (409 or 422))
                throw;

            if (await lookup(recovery.Token) is not { } recovered)
            {
                if (refused)
                    throw;
                throw new BillingException(503, "Billing could not confirm the request yet. Check my-subscriptions.");
            }

            if (!refused)
                await claims.CompleteAsync(claim, providerId(recovered), recovery.Token);
            return (recovered, false);
        }

        await claims.CompleteAsync(claim, providerId(result), ct);
        return (result, true);
    }
}
