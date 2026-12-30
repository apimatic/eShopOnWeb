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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling
{
    private const int ProductPageSize = 200;
    private const int MaxProductPages = 20;
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaims _claims;
    private readonly MaxioSettings _settings;
    private readonly bool _requireTestSite;
    private readonly ILogger<SubscriptionBilling> _logger;

    internal SubscriptionBilling(MaxioAdvancedBillingClient client, BillingClaims claims, MaxioSettings settings,
        IHostEnvironment environment, ILogger<SubscriptionBilling> logger)
    {
        _client = client;
        _claims = claims;
        _settings = settings;
        _requireTestSite = environment.IsDevelopment();
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = ReadBudget(cancellationToken);
        var site = await ReadSiteAsync(budget.Token);
        var plans = await ListOfferedPlansAsync(site.Currency, budget.Token);
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<(SubscriptionDto? Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = ReadBudget(cancellationToken);
        var site = await ReadSiteAsync(budget.Token);
        var plans = await ListOfferedPlansAsync(site.Currency, budget.Token);
        var plan = plans.FirstOrDefault(item => string.Equals(item.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new BillingException(StatusCodes.Status404NotFound, "This subscription plan is unavailable.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        var prefix = CustomerPrefix(user.Id);
        var customerReference = prefix + "customer";
        var (customer, _) = await CreateOnceAsync(site.Id, customerReference, "CreateCustomer",
            token => FindCustomerAsync(customerReference, token),
            token => CreateCustomerAsync(customerReference, user.Email, token),
            customer => customer.Id!.Value,
            budget.Token);
        if (customer is null)
        {
            return (null, false);
        }

        var customerId = customer.Id!.Value;
        var subscriptionReference = prefix + "plan-" + ReferenceHash(plan.Handle);
        var (subscription, created) = await CreateOnceAsync(site.Id, subscriptionReference, "CreateSubscription",
            token => FindSubscriptionAsync(subscriptionReference, customerId, token),
            token => CreateSubscriptionAsync(subscriptionReference, customerId, plan.Handle, token),
            subscription => subscription.Id!.Value,
            budget.Token);
        return (subscription is null ? null : ToDto(subscription), created);
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(string userId, CancellationToken cancellationToken)
    {
        using var budget = ReadBudget(cancellationToken);
        var site = await ReadSiteAsync(budget.Token);
        var prefix = CustomerPrefix(userId);
        var customerReference = prefix + "customer";
        var customer = await FindCustomerAsync(customerReference, budget.Token);
        if (customer is null)
        {
            return new MySubscriptionsResponse([]);
        }

        var customerId = customer.Id!.Value;
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: budget.Token);

        var results = new List<SubscriptionDto>();
        var found = new Dictionary<string, int> { [customerReference] = customerId };
        foreach (var entry in response)
        {
            var subscription = ValidateSubscription(entry?.Subscription, customerId);
            results.Add(ToDto(subscription));
            if (subscription.Reference is { } reference && reference.StartsWith(prefix + "plan-", StringComparison.Ordinal))
            {
                found[reference] = subscription.Id!.Value;
            }
        }

        await _claims.ReconcileAsync(site.Id, prefix, found, budget.Token);
        return new MySubscriptionsResponse(results);
    }

    private async Task<(int Id, string Currency)> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        if (_requireTestSite && response.Site.Test != true)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Development billing requires a Maxio test site.");
        }

        if (response.Site.Id is not > 0 || string.IsNullOrWhiteSpace(response.Site.Currency))
        {
            throw BillingException.InvalidUpstreamResponse();
        }

        return (response.Site.Id.Value, response.Site.Currency);
    }

    private async Task<List<SubscriptionPlanDto>> ListOfferedPlansAsync(string currency, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest
            {
                Page = page,
                PerPage = ProductPageSize,
                IncludeArchived = false
            }, cancellationToken: cancellationToken);

            foreach (var item in items)
            {
                var product = item?.Product ?? throw BillingException.InvalidUpstreamResponse();
                if (product.ProductFamily?.Handle != _settings.ProductFamilyHandle ||
                    product.ArchivedAt is not null || product.RequireCreditCard != false ||
                    product.RequireBillingAddress == true || product.RequireShippingAddress == true)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit is null)
                {
                    throw BillingException.InvalidUpstreamResponse();
                }

                plans.Add(new SubscriptionPlanDto(product.Handle, product.Name, product.Description,
                    product.PriceInCents.Value, currency, product.Interval.Value, product.IntervalUnit.Value));
            }

            if (items.Count < ProductPageSize)
            {
                return plans;
            }
        }

        _logger.LogWarning("Maxio product list exceeded the configured page limit.");
        throw new BillingException(StatusCodes.Status502BadGateway, "The subscription plan catalog is too large to load.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" }
            }
        }, WriteOnce, cancellationToken);
        return ValidateCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ValidateSubscription(response.Subscription, customerId, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(string reference, int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    Reference = reference,
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOnce, cancellationToken);
        return ValidateSubscription(response.Subscription, customerId, reference);
    }

    private async Task<(T? Value, bool Created)> CreateOnceAsync<T>(int siteId, string reference, string operation,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create, Func<T, int> getId,
        CancellationToken cancellationToken) where T : class
    {
        var existing = await find(cancellationToken);
        if (existing is not null)
        {
            await _claims.RecordExistingAsync(siteId, reference, getId(existing), cancellationToken);
            return (existing, false);
        }

        var (claim, completed) = await _claims.TryClaimAsync(siteId, reference, cancellationToken);
        if (claim is null)
        {
            existing = await find(cancellationToken);
            if (existing is not null)
            {
                await _claims.RecordExistingAsync(siteId, reference, getId(existing), cancellationToken);
            }
            else if (completed)
            {
                throw new BillingException(StatusCodes.Status409Conflict, "Maxio no longer returns the existing billing record.");
            }

            return (existing, false);
        }

        // Once the write is claimed, finish or reconcile it even if the shopper disconnects.
        using var writeBudget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        T value;
        try
        {
            value = await create(writeBudget.Token);
        }
        catch (Exception exception) when (exception is SdkException or OperationCanceledException or BillingException)
        {
            var status = (exception as ApiException)?.StatusCode;
            _logger.LogWarning("Maxio {Operation} did not confirm its result. HTTP status {Status}.",
                operation, (int?)status);
            using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (exception is AuthSchemeException ||
                (int?)status is 400 or 401 or 403 or 404 or 425 or 429)
            {
                await _claims.ReleaseAsync(claim, recoveryBudget.Token);
                throw;
            }

            try
            {
                existing = await find(recoveryBudget.Token);
            }
            catch (Exception recoveryFailure) when (recoveryFailure is SdkException or OperationCanceledException or BillingException)
            {
                _logger.LogWarning("Maxio {Operation} could not be reconciled. The write claim remains pending.", operation);
                return (null, false);
            }

            if (existing is not null)
            {
                await _claims.CompleteAsync(claim, getId(existing), recoveryBudget.Token);
                return (existing, false);
            }

            if (status == HttpStatusCode.UnprocessableEntity)
            {
                await _claims.ReleaseAsync(claim, recoveryBudget.Token);
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Maxio could not accept this enrollment.");
            }

            return (null, false);
        }

        using var completionBudget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await _claims.CompleteAsync(claim, getId(value), completionBudget.Token);
        return (value, true);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference
            ? customer
            : throw BillingException.InvalidUpstreamResponse();

    private static Subscription ValidateSubscription(Subscription? subscription, int customerId, string? reference = null)
    {
        if (subscription?.Id is not > 0 || subscription.Customer?.Id != customerId ||
            (reference is not null && subscription.Reference != reference))
        {
            throw BillingException.InvalidUpstreamResponse();
        }

        return subscription;
    }

    private static SubscriptionDto ToDto(Subscription subscription) => new(subscription.Id!.Value,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        subscription.Currency, subscription.State?.Value, subscription.NextAssessmentAt);

    private static string CustomerPrefix(string userId) => $"eshop-{ReferenceHash(userId)}-";

    private static string ReferenceHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static CancellationTokenSource ReadBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        return budget;
    }
}
