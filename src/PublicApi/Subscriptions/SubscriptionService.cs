using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService(MaxioClient maxio, EnrollmentGate gate)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await maxio.ListProductsAsync(ct);
        var site = await maxio.ReadSiteAsync(ct);
        ValidateSite(site);
        return products.Where(IsAvailable).Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description,
            p.PriceInCents!.Value, site.Currency, p.Interval, p.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null)
            return Array.Empty<SubscriptionDetails>();

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(s => ToDetails(s, customer)).ToArray();
    }

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user);
        var reference = "eshop-sub-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { user.Id, handle })));
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null && await FindEnrollmentAsync(customer, reference, ct) is { } existing)
            return existing;

        var product = await maxio.FindProductAsync(handle, ct);
        if (product is null || !IsAvailable(product) || !string.Equals(product.Handle, handle, StringComparison.Ordinal))
            throw new SubscriptionRequestException(404, "That plan is not available for enrollment.");

        var site = await maxio.ReadSiteAsync(ct);
        ValidateSite(site);
        customer ??= await CreateCustomerAsync(user, customerReference, ct);

        if (!await gate.TryReserveAsync(site.Id, customer.Id, reference, ct))
        {
            return await FindEnrollmentAsync(customer, reference, ct)
                ?? throw new SubscriptionRequestException(409, "An enrollment was already started. Check My Subscriptions before trying again.");
        }

        // Without a documented provider idempotency key, never send a second POST for this reservation.
        // Finish the bounded provider call even if the shopper disconnects after the reservation commits.
        try
        {
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var subscription = await maxio.CreateSubscriptionAsync(
                new MaxioCreateSubscription(handle, customer.Id, reference, collectionMethod), CancellationToken.None);
            return new EnrollmentResult(ToDetails(subscription, customer, reference), Created: true);
        }
        catch (MaxioException ex) when (ex.MayHaveCommitted || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            if (await FindEnrollmentAsync(customer, reference, CancellationToken.None) is { } recovered)
                return recovered;
            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        return customer is null ? null : ValidateCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionRequestException(422, "An email address is required on your account to subscribe.");

        try
        {
            // ApplicationUser has no name fields. Maxio requires first/last name on customer creation.
            var customer = await maxio.CreateCustomerAsync(new MaxioCreateCustomer("eShop", "Shopper", user.Email, reference), ct);
            return ValidateCustomer(customer, reference);
        }
        catch (MaxioException ex) when (ex.MayHaveCommitted || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The customer reference is unique at Maxio, so a concurrent create can be reconciled safely.
            if (await FindCustomerAsync(reference, ct) is { } recovered)
                return recovered;
            throw;
        }
    }

    private async Task<EnrollmentResult?> FindEnrollmentAsync(MaxioCustomer customer, string reference, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        return subscription is null ? null : new EnrollmentResult(ToDetails(subscription, customer, reference), Created: false);
    }

    private bool IsAvailable(MaxioProduct product) => !product.RequireCreditCard && product.ArchivedAt is null
        && !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name)
        && product.PriceInCents is >= 0 && product.Interval > 0 && product.IntervalUnit is "month" or "day"
        && product.ProductFamily is { ArchivedAt: null } family
        && string.Equals(family.Handle, maxio.ProductFamilyHandle, StringComparison.Ordinal);

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static MaxioCustomer ValidateCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
            ? customer : throw InvalidResponse();

    private static void ValidateSite(MaxioSite site)
    {
        if (site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw InvalidResponse();
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, MaxioCustomer customer, string? reference = null)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency)
            || subscription.Customer?.Id != customer.Id
            || (reference is not null && !string.Equals(subscription.Reference, reference, StringComparison.Ordinal)))
            throw InvalidResponse();

        var product = subscription.Product;
        return new SubscriptionDetails(subscription.Id, product?.Handle, product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, product?.Interval, product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }

    private static MaxioException InvalidResponse() => new("response validation", MaxioFailure.InvalidResponse);
}

internal sealed class SubscriptionRequestException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
