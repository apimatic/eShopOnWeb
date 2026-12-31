using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService
{
    private readonly MaxioClient _client;

    internal SubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<ListSubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var productsTask = _client.ListProductsAsync(cancellationToken);
        var siteTask = _client.ReadSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var site = await siteTask;
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw MaxioException.Gateway();
        }

        var products = await productsTask;
        return new ListSubscriptionPlansResponse(products.Where(IsAvailable).Select(item =>
        {
            var product = item.Product;
            return new SubscriptionPlan(product.Handle, product.Name, product.Description, product.PriceInCents,
                site.Currency, product.Interval, product.IntervalUnit);
        }).ToArray());
    }

    public async Task<ListMySubscriptionsResponse> ListMineAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return new ListMySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        CheckCustomer(customer, reference);
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return new ListMySubscriptionsResponse(subscriptions.Select(item => ToDetails(item.Subscription, reference)).ToArray());
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)?> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        // A stable reference makes signup safe to replay across concurrent requests and API instances.
        var identity = SHA256.HashData(Encoding.UTF8.GetBytes($"{user.Id}\0{planHandle}"));
        var subscriptionReference = $"eshop-sub-{Convert.ToHexString(identity).ToLowerInvariant()}";
        var existing = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmSignupAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
        }

        var products = await _client.ListProductsAsync(cancellationToken);
        var plan = products.FirstOrDefault(item => IsAvailable(item) && item.Product.Handle == planHandle)?.Product;
        if (plan is null)
        {
            return null;
        }

        var site = await _client.ReadSiteAsync(cancellationToken);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var signup = new MaxioCreateSubscription(plan.Handle, customer.Id, subscriptionReference, collectionMethod);
        var created = await _client.CreateSubscriptionAsync(signup, cancellationToken);
        if (created is not null)
        {
            return (await ConfirmSignupAsync(created, customerReference, subscriptionReference, cancellationToken), true);
        }

        // A concurrent signup can win the unique-reference check after our initial lookup.
        existing = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        return existing is null
            ? throw MaxioException.SignupRejected()
            : (await ConfirmSignupAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
    }

    private async Task<SubscriptionDetails> ConfirmSignupAsync(MaxioSubscription subscription, string customerReference,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        CheckCustomer(subscription.Customer, customerReference);
        if (subscription.State == "pending")
        {
            // Maxio can expose the unique reference before the first signup finishes.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350), deadline.Token);
                    subscription = await _client.FindSubscriptionAsync(subscriptionReference, deadline.Token) ?? subscription;
                } while (subscription.State == "pending");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw MaxioException.SignupPending();
            }
        }

        return subscription.State == "failed_to_create"
            ? throw MaxioException.SignupRejected()
            : ToDetails(subscription, customerReference);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            // Identity stores an email address. Maxio also requires first and last names.
            customer = await _client.CreateCustomerAsync(new MaxioCreateCustomer("eShop", "Shopper", user.Email!, reference),
                cancellationToken);
            customer ??= await _client.FindCustomerAsync(reference, cancellationToken);
        }

        CheckCustomer(customer, reference);
        return customer!;
    }

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static bool IsAvailable(MaxioProductResponse item) => item.Product is
    {
        ArchivedAt: null,
        RequireCreditCard: false,
        Handle.Length: > 0,
        Name.Length: > 0,
        Interval: > 0,
        IntervalUnit.Length: > 0
    };

    private static void CheckCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer is null || customer.Id <= 0 || customer.Reference != reference)
        {
            throw MaxioException.Gateway();
        }
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string customerReference)
    {
        if (subscription is null || subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.Gateway();
        }

        CheckCustomer(subscription.Customer, customerReference);
        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
