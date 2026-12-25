using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options, SubscriptionSignupStore signups,
    ILogger<SubscriptionService> logger)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var families = await maxio.ListFamiliesAsync(ct);
        var family = families.Select(item => item.ProductFamily).SingleOrDefault(f =>
            f.Handle == options.Value.ProductFamilyHandle && f.ArchivedAt is null);
        if (family is null)
            throw new MaxioException(MaxioFailure.NotConfigured);

        var site = await ReadSiteAsync(ct);
        var plans = (await maxio.ListProductsAsync(family.Id, ct))
            .Where(IsAvailable)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .Select(p => new SubscriptionPlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents,
                site.Currency, p.Interval, p.IntervalUnit))
            .ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<MySubscriptionsResponse> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null)
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());

        CheckCustomer(customer, reference);
        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return new MySubscriptionsResponse(subscriptions.Select(item =>
        {
            CheckCustomer(item.Subscription.Customer, reference, customer.Id);
            return ToDto(item.Subscription);
        }).ToArray());
    }

    public async Task<SignupResult> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user);
        var reference = "eshop-sub-" + Digest(customerReference + "\n" + options.Value.ProductFamilyHandle + "\n" + handle);
        var existing = await FindSignupAsync(reference, customerReference, ct);
        if (existing is not null)
            return new SignupResult(SignupStatus.Existing, ToDto(existing));

        var plan = await maxio.ReadProductAsync(handle, ct);
        if (plan is null || !IsAvailable(plan) || plan.Handle != handle)
            return new SignupResult(SignupStatus.Unavailable);
        if (string.IsNullOrWhiteSpace(user.Email))
            return new SignupResult(SignupStatus.MissingEmail);

        var site = await ReadSiteAsync(ct);
        var customer = await FindOrCreateCustomerAsync(user, customerReference, ct);
        var reservationKey = site.Id.ToString(CultureInfo.InvariantCulture) + ":" + reference;
        if (!await signups.TryReserveAsync(reservationKey, ct))
        {
            existing = await FindSignupAsync(reference, customerReference, ct);
            return existing is null ? new SignupResult(SignupStatus.Pending) : new SignupResult(SignupStatus.Existing, ToDto(existing));
        }

        MaxioSubscription created;
        try
        {
            // Remittance is Maxio's invoice/manual-payment collection method; no payment profile is sent.
            created = await maxio.CreateSubscriptionAsync(new CreateSubscription(handle, customer.Id, reference, "remittance"), ct);
        }
        catch (MaxioException ex) when (ex.Failure == MaxioFailure.Rejected)
        {
            // The documented 422 means Maxio rejected this create. Other results are ambiguous:
            // never release the reservation for a timeout, disconnect, or malformed success response.
            await signups.ReleaseAsync(reservationKey, ct);
            throw;
        }
        catch (MaxioException)
        {
            logger.LogWarning("Unknown Maxio enrollment outcome for reservation {ReservationKey}; reconciling by reference", reservationKey);
            existing = await FindSignupAsync(reference, customerReference, ct);
            return existing is null ? new SignupResult(SignupStatus.Pending) : new SignupResult(SignupStatus.Existing, ToDto(existing));
        }

        CheckCustomer(created.Customer, customerReference, customer.Id);
        if (created.Reference != reference || created.Product?.Handle != handle)
            throw new MaxioException(MaxioFailure.Provider);
        return new SignupResult(SignupStatus.Created, ToDto(created));
    }

    private async Task<MaxioCustomer> FindOrCreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            // The reference app does not collect names; Maxio requires both name fields.
            var displayName = user.UserName?.Split('@', 2)[0];
            try
            {
                customer = await maxio.CreateCustomerAsync(new CreateCustomer(
                    string.IsNullOrWhiteSpace(displayName) ? "eShop" : displayName, "Shopper", user.Email!, reference), ct);
            }
            catch (MaxioException)
            {
                // Uniqueness of customer.reference is enforced by Maxio, even when creates race.
                customer = await maxio.FindCustomerAsync(reference, ct);
                if (customer is null)
                    throw;
            }
        }

        CheckCustomer(customer, reference);
        return customer;
    }

    private async Task<MaxioSubscription?> FindSignupAsync(string reference, string customerReference, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        if (subscription is not null)
        {
            CheckCustomer(subscription.Customer, customerReference);
            if (subscription.Reference != reference)
                throw new MaxioException(MaxioFailure.Provider);
        }
        return subscription;
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        return site.Id > 0 && !string.IsNullOrWhiteSpace(site.Currency) ? site : throw new MaxioException(MaxioFailure.Provider);
    }

    private bool IsAvailable(MaxioProduct p) => p.ProductFamily?.Handle == options.Value.ProductFamilyHandle
        && p.ProductFamily?.ArchivedAt is null && p.ArchivedAt is null && p.RequireCreditCard == false
        && p.RequireShippingAddress != true && !string.IsNullOrWhiteSpace(p.Handle);

    private static void CheckCustomer(MaxioCustomer? customer, string reference, long? id = null)
    {
        if (customer is null || customer.Id <= 0 || customer.Reference != reference || (id is not null && customer.Id != id))
            throw new MaxioException(MaxioFailure.Provider);
    }

    private static SubscriptionDto ToDto(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
            throw new MaxioException(MaxioFailure.Provider);
        return new SubscriptionDto(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.CurrentPeriodEndsAt);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + Digest(user.Id);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal enum SignupStatus { Created, Existing, Pending, Unavailable, MissingEmail }
internal sealed record SignupResult(SignupStatus Status, SubscriptionDto? Subscription = null);
