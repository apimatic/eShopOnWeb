using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionService(MaxioClient client, IOptions<MaxioOptions> options)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var siteTask = client.GetSiteAsync(cancellationToken);
        var productsTask = client.ListProductsAsync(cancellationToken);
        await Task.WhenAll(siteTask, productsTask);

        var site = await siteTask;
        var products = await productsTask;
        var plans = products.Where(IsAvailable)
            .Select(product => new SubscriptionPlan(
                product.Handle!, product.Name, product.Description, product.PriceInCents,
                site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)?> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var reference = Reference("subscription", $"{customerReference}:{planHandle}");
        var existing = await client.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (ToDetails(existing, customerReference, reference), false);
        }

        var product = await client.FindProductAsync(planHandle, cancellationToken);
        if (product is null || product.Handle != planHandle || !IsAvailable(product))
        {
            return null;
        }

        var site = await client.GetSiteAsync(cancellationToken);
        var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var (subscription, created) = await CreateOrReadAsync(
            () => client.CreateSubscriptionAsync(customer.Id, planHandle, reference, collectionMethod, cancellationToken),
            () => client.FindSubscriptionAsync(reference, cancellationToken),
            cancellationToken);

        return (ToDetails(subscription, customerReference, reference), created);
    }

    public async Task<MySubscriptionsResponse> ListSubscriptionsAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var customer = await client.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        var entries = await client.ListSubscriptionsAsync(VerifyCustomer(customer, reference).Id, cancellationToken);
        var subscriptions = entries.Select(entry => ToDetails(
            entry?.Subscription ?? throw MaxioException.InvalidResponse(), reference)).ToArray();
        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var existing = await client.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return VerifyCustomer(existing, reference);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                "Add an email address to your account before subscribing.");
        }

        var (customer, _) = await CreateOrReadAsync(
            () => client.CreateCustomerAsync(user.Email, reference, cancellationToken),
            () => client.FindCustomerAsync(reference, cancellationToken),
            cancellationToken);
        return VerifyCustomer(customer, reference);
    }

    private bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle)
        && product.ArchivedAt is null
        && !product.RequireCreditCard
        && product.ProductFamily is { ArchivedAt: null } family
        && family.Handle == options.Value.ProductFamilyHandle;

    private static MaxioCustomer VerifyCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static SubscriptionDetails ToDetails(
        MaxioSubscription subscription, string customerReference, string? subscriptionReference = null)
    {
        if (subscription.Id <= 0 || subscription.Customer?.Reference != customerReference
            || (subscriptionReference is not null && subscription.Reference != subscriptionReference)
            || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse();
        }

        return new SubscriptionDetails(
            subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(ApplicationUser user) => Reference("customer", user.Id);

    private static string Reference(string type, string identity) =>
        $"eshop-{type}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()}";

    private static async Task<(T Value, bool Created)> CreateOrReadAsync<T>(
        Func<Task<T>> create, Func<Task<T?>> find, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioException exception) when (exception.ProviderStatus is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // Maxio enforces unique references. A concurrent request can still be finishing when it rejects this one.
            foreach (var delay in new[] { 0, 250, 750 })
            {
                await Task.Delay(delay, cancellationToken);
                var existing = await find();
                if (existing is not null)
                {
                    return (existing, false);
                }
            }

            throw;
        }
    }
}
