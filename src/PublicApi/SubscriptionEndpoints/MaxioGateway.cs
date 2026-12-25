using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options,
    ILogger<MaxioGateway> logger)
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<(SubscriptionPlansResponse Offers, Site Site)> GetOfferedPlansAsync(CancellationToken ct)
    {
        var site = (await ReadAsync("read site", token => client.Sites.ReadSite(cancellationToken: token), ct)).Site;
        if (site is null || string.IsNullOrWhiteSpace(site.Currency))
            throw UnusableResponse();

        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await ReadAsync("list plans", token => client.ProductFamilies.ListProductsForProductFamily(
                new() { ProductFamilyId = $"handle:{options.Value.ProductFamilyHandle}", Page = page,
                    PerPage = PageSize, IncludeArchived = false }, cancellationToken: token), ct);
            foreach (var entry in products)
            {
                if (entry?.Product is not { } product)
                    throw UnusableResponse();
                if (product is { ArchivedAt: null, RequireCreditCard: not true, PriceInCents: >= 0,
                        InitialChargeInCents: null or 0, TrialInterval: null or 0, TrialPriceInCents: null or 0,
                        Interval: > 0, Handle.Length: > 0 and <= 128, Name.Length: > 0 } &&
                    product.IntervalUnit is { } unit && unit.IsKnownValue())
                    plans.TryAdd(product.Handle, new(product.Handle, product.Name, product.PriceInCents.Value,
                        site.Currency, product.Interval.Value, unit.Value));
            }
            if (products.Count < PageSize)
                return (new(plans.Values.ToArray(), false), site);
        }
        logger.LogWarning("Maxio plan listing reached the page cap");
        return (new(plans.Values.ToArray(), true), site);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await LookupAsync("find customer", token => client.Customers.ReadCustomerByReference(
            new() { Reference = reference }, cancellationToken: token), ct);
        return response is null ? null : CustomerId(response.Customer, reference);
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var reply = await client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
            }
        }, NoRetry, cancellationToken: ct);
        return CustomerId(reply.Customer, reference);
    }

    public async Task<SubscriptionDetails?> FindSubscriptionAsync(string reference, int customerId, string plan,
        CancellationToken ct)
    {
        var response = await LookupAsync("find subscription", token => client.Subscriptions.FindSubscription(
            new() { Reference = reference }, cancellationToken: token), ct);
        return response is null ? null : ValidateEnrollment(response.Subscription, reference, customerId, plan);
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(string reference, int customerId, string plan,
        CollectionMethod method, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    Reference = reference, CustomerId = customerId, ProductHandle = plan, PaymentCollectionMethod = method
                }
            }
        }, NoRetry, cancellationToken: ct);
        return ValidateEnrollment(response.Subscription, reference, customerId, plan);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var results = await ReadAsync("list customer subscriptions", token => client.Customers.ListCustomerSubscriptions(
            new() { CustomerId = customerId }, cancellationToken: token), ct);
        return results.Select(r => r?.Subscription is { Id: > 0 } subscription &&
                (subscription.Customer?.Id is null || subscription.Customer.Id == customerId)
            ? Map(subscription) : throw UnusableResponse()).ToArray();
    }

    public static CollectionMethod PaymentMethod(Site site) => site.RelationshipInvoicingEnabled switch
    {
        true => CollectionMethod.Remittance,
        false => CollectionMethod.Invoice,
        _ when site.DefaultPaymentCollectionMethod == CollectionMethod.Remittance.Value => CollectionMethod.Remittance,
        _ when site.DefaultPaymentCollectionMethod == CollectionMethod.Invoice.Value => CollectionMethod.Invoice,
        _ => throw new BillingException(503, "Billing site does not report a supported invoice collection method.")
    };

    // Known refusals can release a claim after a confirming lookup. A subscription 422 can also
    // require follow-up (for example 3DS), so it is not proof that enrollment did not happen.
    public static bool IsDefiniteRefusal(Exception error, bool customer) => error switch
    {
        AuthSchemeException => true,
        ApiException api when api.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden or HttpStatusCode.NotFound => true,
        ApiException<CreateCustomerError> api when customer && api.Error.TryGetCustomerErrorResponseModel(out _) => true,
        _ => false
    };

    public BillingException Translate(string operation, Exception error)
    {
        var status = (error as ApiException)?.StatusCode;
        logger.LogWarning("Maxio {Operation} failed ({Failure}, HTTP {Status})", operation,
            error.GetType().Name, (int?)status);
        return error switch
        {
            BillingException billing => billing,
            SdkTimeoutException => new(504, "Billing provider did not respond in time."),
            SdkConnectionException => new(503, "Billing provider is temporarily unavailable."),
            _ when status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                new(503, "Billing provider is temporarily unavailable."),
            _ when operation == "enroll" && (int?)status == 422 => new(422, "Billing provider rejected enrollment."),
            _ => new(502, "Billing provider could not process the request.")
        };
    }

    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try { return await call(ct); }
        catch (SdkException error) { throw Translate(operation, error); }
    }

    private async Task<T?> LookupAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
        where T : class
    {
        try { return await call(ct); }
        catch (ApiException error) when (error.StatusCode == HttpStatusCode.NotFound &&
            error is not ResponseDeserializationException) { return null; }
        catch (SdkException error) { throw Translate(operation, error); }
    }

    private static int CustomerId(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer.Id.Value : throw UnusableResponse();

    private static SubscriptionDetails ValidateEnrollment(Subscription? subscription, string reference, int customerId, string plan) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Customer?.Id == customerId &&
        subscription.Product?.Handle == plan ? Map(subscription) : throw UnusableResponse();

    private static SubscriptionDetails Map(Subscription s) => new(s.Id!.Value, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.Product?.Interval, s.Product?.IntervalUnit?.Value,
        s.State?.Value, s.CurrentPeriodEndsAt);

    private static BillingException UnusableResponse() => new(502, "Billing provider returned incomplete or inconsistent data.");
}
