using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBillingService
{
    private static readonly int[] PendingEnrollmentDelaysMs = { 250, 500, 1000 };
    private readonly MaxioClient _maxio;

    public SubscriptionBillingService(MaxioClient maxio)
    {
        _maxio = maxio;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var site = await _maxio.ReadSiteAsync(cancellationToken);
        var plans = products.Where(product => product.ArchivedAt == null)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .Select(product => new SubscriptionPlan(product.Handle, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit, product.RequireCreditCard))
            .ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<MySubscriptionsResponse> ListForUserAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer == null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(ToDetails).ToArray());
    }

    public async Task<(SubscriptionDetails? Subscription, bool Created, string? Rejection)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var referenceBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference}\n{planHandle}"));
        var reference = $"eshop-subscription-{Convert.ToHexString(referenceBytes).ToLowerInvariant()}";

        var existing = await FindEnrollmentAsync(reference, customerReference, cancellationToken);
        if (existing != null)
        {
            return (ToDetails(existing), false, null);
        }

        var products = await _maxio.ListProductsAsync(cancellationToken);
        var plan = products.FirstOrDefault(product => product.Handle == planHandle && product.ArchivedAt == null);
        if (plan == null)
        {
            return (null, false, null);
        }

        if (plan.RequireCreditCard)
        {
            return (null, false, "This plan requires a payment method.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return (null, false, "Your account needs an email address before subscribing.");
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        // Maxio's automatic collection attempts to charge at signup, even for card-optional products.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var customer = await EnsureCustomerAsync(user.Email, customerReference, cancellationToken);

        try
        {
            var created = await _maxio.CreateSubscriptionAsync(
                new MaxioCreateSubscription(customer.Id, plan.Handle, reference, collectionMethod), cancellationToken);
            if (created.Customer.Id != customer.Id || created.Reference != reference)
            {
                throw MaxioException.InvalidResponse("createSubscription");
            }

            if (created.State == "pending")
            {
                created = await FindEnrollmentAsync(reference, customerReference, cancellationToken) ?? created;
            }

            return (ToDetails(created), true, null);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // A competing signup can win after the first lookup. Resolve it using the same reference.
            existing = await FindEnrollmentAsync(reference, customerReference, cancellationToken);
            if (existing == null)
            {
                throw;
            }

            return (ToDetails(existing), false, null);
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string email, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        try
        {
            // The Identity model stores email but has no first and last name fields.
            return await _maxio.CreateCustomerAsync(
                new MaxioCreateCustomer(email.Split('@', 2)[0], "eShopOnWeb", email, reference), cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
            if (existing == null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<MaxioSubscription?> FindEnrollmentAsync(
        string reference, string customerReference, CancellationToken cancellationToken)
    {
        var subscription = await ReadEnrollmentAsync();
        // A competing signup can be visible while Maxio is still activating it.
        foreach (var delay in PendingEnrollmentDelaysMs)
        {
            if (subscription?.State != "pending")
            {
                break;
            }

            await Task.Delay(delay, cancellationToken);
            subscription = await ReadEnrollmentAsync() ?? subscription;
        }

        return subscription;

        async Task<MaxioSubscription?> ReadEnrollmentAsync()
        {
            var result = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (result != null && (result.Reference != reference || result.Customer.Reference != customerReference))
            {
                throw MaxioException.InvalidResponse("findSubscription");
            }

            return result;
        }
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
}
