using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<ShopperSubscription>> ListMineAsync(ApplicationUser user, CancellationToken ct);
    Task<ShopperSubscription> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct);
}

internal sealed class SubscriptionBilling(MaxioClient maxio, IHostEnvironment environment) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw MaxioException.BadResponse();
        }

        var products = await maxio.ListFamilyProductsAsync(ct);
        return products.Where(CanSubscribe).Select(p => new SubscriptionPlan(p.Handle, p.Name, p.Description,
            p.PriceInCents!.Value, site.Currency, p.Interval, p.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        var result = new List<ShopperSubscription>();
        foreach (var item in subscriptions)
        {
            var subscription = VerifyOwnership(item?.Subscription, customer);
            if (subscription.Product is not null) // Component-only subscriptions are outside this plan flow.
            {
                result.Add(ToPublic(subscription));
            }
        }

        return result;
    }

    public async Task<ShopperSubscription> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var customerReference = CustomerReference(user);
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null)
        {
            var prior = await FindSubscriptionAsync(customer, SubscriptionReference(customer, request.PlanHandle), ct);
            if (prior is not null)
            {
                return await ConfirmAsync(prior, customer, ct);
            }
        }

        var products = await maxio.ListFamilyProductsAsync(ct);
        var product = products.FirstOrDefault(p => CanSubscribe(p) && p.Handle == request.PlanHandle)
            ?? throw new SignupException(StatusCodes.Status404NotFound, "This subscription plan is not available.");

        // Never allow development to send writes to a live Maxio site.
        if (environment.IsDevelopment() && !(await maxio.ReadSiteAsync(ct)).Test)
        {
            throw new SignupException(StatusCodes.Status503ServiceUnavailable, "Development requires a Maxio test site.");
        }

        customer ??= await CreateCustomerAsync(user, request, customerReference, ct);
        var subscriptionReference = SubscriptionReference(customer, product.Handle);
        // A distinct plan is a distinct enrollment. The same plan always reuses the
        // same Maxio reference, even across replicas, timeouts, and process restarts.
        try
        {
            var created = await maxio.CreateSubscriptionAsync(new NewSubscription(customer.Id, product.Handle,
                subscriptionReference, "remittance"), ct);
            return await ConfirmAsync(VerifyReference(created, customer, subscriptionReference), customer, ct);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            var prior = await FindSubscriptionAsync(customer, subscriptionReference, ct);
            return prior is not null ? await ConfirmAsync(prior, customer, ct)
                : throw new SignupException(StatusCodes.Status422UnprocessableEntity, "The billing provider could not enroll you in this plan.");
        }
    }

    private async Task<ShopperSubscription> ConfirmAsync(MaxioSubscription subscription, MaxioCustomer customer, CancellationToken ct)
    {
        // Maxio can expose an enrollment to concurrent lookups while it is still being created.
        // Only poll reads, and let the caller check their account if Maxio is still processing.
        for (var delay = 200; subscription.State == "pending" && delay <= 1600; delay *= 2)
        {
            await Task.Delay(delay, ct);
            subscription = await FindSubscriptionAsync(customer, subscription.Reference!, ct) ?? subscription;
        }

        return ToPublic(subscription);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, SubscribeRequest request, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email) || string.IsNullOrWhiteSpace(request.FirstName) || string.IsNullOrWhiteSpace(request.LastName))
        {
            throw new SignupException(StatusCodes.Status400BadRequest,
                "First name, last name, and an email on your account are required for your first subscription.");
        }

        try
        {
            var customer = await maxio.CreateCustomerAsync(new NewCustomer(request.FirstName.Trim(),
                request.LastName.Trim(), user.Email, reference), ct);
            return VerifyCustomer(customer, reference);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            return await FindCustomerAsync(reference, ct)
                ?? throw new SignupException(StatusCodes.Status422UnprocessableEntity, "The billing provider could not create your billing profile.");
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        return customer is null ? null : VerifyCustomer(customer, reference);
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(MaxioCustomer customer, string reference, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        return subscription is null ? null : VerifyReference(subscription, customer, reference);
    }

    private static MaxioCustomer VerifyCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw MaxioException.BadResponse();

    private static MaxioSubscription VerifyOwnership(MaxioSubscription? subscription, MaxioCustomer customer) =>
        subscription?.Customer?.Id == customer.Id ? subscription : throw MaxioException.BadResponse();

    private static MaxioSubscription VerifyReference(MaxioSubscription subscription, MaxioCustomer customer, string reference) =>
        subscription.Reference == reference ? VerifyOwnership(subscription, customer) : throw MaxioException.BadResponse();

    private static string CustomerReference(ApplicationUser user) => $"eshop-customer-{user.Id}";

    private static string SubscriptionReference(MaxioCustomer customer, string planHandle) =>
        FormattableString.Invariant($"eshop-plan-{customer.Id}-{planHandle}");

    private static bool CanSubscribe(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
        product.ArchivedAt is null && !product.RequireCreditCard && !product.RequireBillingAddress &&
        !product.RequireShippingAddress && product.PriceInCents is >= 0 && product.Interval > 0 &&
        product.IntervalUnit is "day" or "month";

    private static ShopperSubscription ToPublic(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || subscription.Product is not { } product ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            subscription.ProductPriceInCents is not long price || string.IsNullOrWhiteSpace(subscription.State) ||
            string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw MaxioException.BadResponse();
        }

        return new ShopperSubscription(subscription.Id, product.Handle, product.Name, price, subscription.Currency,
            subscription.State, subscription.NextAssessmentAt);
    }
}

internal sealed class SignupException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
