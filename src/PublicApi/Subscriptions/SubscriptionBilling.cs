using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var products = await maxio.ListProductsAsync(ct);
        var currency = (await maxio.ReadSiteAsync(ct)).Currency;
        if (string.IsNullOrWhiteSpace(currency)) throw MaxioException.InvalidResponse();

        return new(products.Where(IsAvailable).OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new SubscriptionPlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents!.Value,
                currency, p.Interval!.Value, p.IntervalUnit!)).ToArray());
    }

    public async Task<(BillingSubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var handle = request.ProductHandle?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 255)
            throw new BillingRequestException(400, "A valid productHandle is required.");

        var customerReference = CustomerReference(user);
        // Maxio enforces unique references across the site. A stable reference protects retries
        // after an uncertain write, and across separate processes, without a local mapping table.
        var subscriptionReference = $"eshop-sub-{Digest($"{customerReference}:{handle}")}";
        var previous = await maxio.FindSubscriptionAsync(subscriptionReference, ct);
        if (previous is not null)
            return (await ConfirmSignupAsync(previous, subscriptionReference, customerReference, ct), false);

        var product = await maxio.ReadProductAsync(handle, ct);
        if (product is null || product.Handle != handle || !IsAvailable(product))
            throw new BillingRequestException(404, "The selected subscription plan is not available.");

        var customer = await EnsureCustomerAsync(user, request, customerReference, ct);
        try
        {
            // A paid signup with no card needs invoice collection, not automatic collection.
            var created = await maxio.CreateSubscriptionAsync(new(customer.Id, handle, subscriptionReference, "remittance"), ct);
            return (await ConfirmSignupAsync(created, subscriptionReference, customerReference, ct, customer.Id), true);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio also uses 422 for other validation errors. Only resolve it as a retry if
            // we can find the exact subscription we intended to create and verify ownership.
            var winner = await maxio.FindSubscriptionAsync(subscriptionReference, ct);
            if (winner is null) throw;
            return (await ConfirmSignupAsync(winner, subscriptionReference, customerReference, ct, customer.Id), false);
        }
    }

    private async Task<BillingSubscriptionDto> ConfirmSignupAsync(MaxioSubscription subscription, string reference,
        string customerReference, CancellationToken ct, long? customerId = null)
    {
        var result = VerifySubscription(subscription, reference, customerReference, customerId);
        // A concurrent lookup can see Maxio's internal pending state during signup. Allow it
        // a short window to settle, but return the real provider state if it hasn't finished.
        for (var attempt = 0; attempt < 3 && result.State == "pending"; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150 << attempt), ct);
            var refreshed = await maxio.FindSubscriptionAsync(reference, ct);
            if (refreshed is not null)
            {
                if (refreshed.Id != subscription.Id) throw MaxioException.InvalidResponse();
                result = VerifySubscription(refreshed, reference, customerReference, customerId);
            }
        }
        return result;
    }

    public async Task<MySubscriptionsResponse> ListMySubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null) return new(Array.Empty<BillingSubscriptionDto>());
        VerifyCustomer(customer, reference);

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        var results = new List<BillingSubscriptionDto>(subscriptions.Length);
        foreach (var entry in subscriptions)
        {
            var subscription = entry?.Subscription ?? throw MaxioException.InvalidResponse();
            VerifyCustomer(subscription.Customer, reference, customer.Id);
            if (subscription.Product is not null) results.Add(ToDto(subscription));
        }
        return new(results);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, SubscribeRequest request,
        string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is not null) return VerifyCustomer(customer, reference);

        var firstName = request.FirstName?.Trim();
        var lastName = request.LastName?.Trim();
        if (string.IsNullOrEmpty(firstName) || firstName.Length > 255 ||
            string.IsNullOrEmpty(lastName) || lastName.Length > 255 || string.IsNullOrWhiteSpace(user.Email))
            throw new BillingRequestException(400, "First and last names and an account email are required for first-time billing signup.");

        try
        {
            customer = await maxio.CreateCustomerAsync(new(firstName, lastName, user.Email, reference), ct);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            customer = await maxio.FindCustomerAsync(reference, ct);
            if (customer is null) throw;
        }
        return VerifyCustomer(customer, reference);
    }

    private bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
        product.ProductFamily is { ArchivedAt: null } family && family.Handle == options.Value.ProductFamilyHandle &&
        product.ArchivedAt is null && product.RequireCreditCard == false && product.PriceInCents is >= 0 &&
        product.Interval is > 0 && !string.IsNullOrWhiteSpace(product.IntervalUnit);

    private static MaxioCustomer VerifyCustomer(MaxioCustomer? customer, string reference, long? id = null) =>
        customer is { Id: > 0 } && customer.Reference == reference && (id is null || id == customer.Id)
            ? customer : throw MaxioException.InvalidResponse();

    private static BillingSubscriptionDto VerifySubscription(MaxioSubscription subscription, string reference,
        string customerReference, long? customerId = null)
    {
        VerifyCustomer(subscription.Customer, customerReference, customerId);
        if (subscription.Reference != reference) throw MaxioException.InvalidResponse();
        return ToDto(subscription);
    }

    private static BillingSubscriptionDto ToDto(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.Product?.Name) ||
            subscription.ProductPriceInCents is null || string.IsNullOrWhiteSpace(subscription.Currency) ||
            string.IsNullOrWhiteSpace(subscription.State))
            throw MaxioException.InvalidResponse();

        return new(subscription.Id, subscription.Product.Handle, subscription.Product.Name,
            subscription.ProductPriceInCents.Value, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{Digest(user.Id)}";
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal sealed class BillingRequestException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
