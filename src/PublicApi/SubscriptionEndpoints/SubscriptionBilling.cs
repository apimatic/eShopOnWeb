using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling(
    MaxioAdvancedBillingClient client,
    MaxioSettings settings,
    AppIdentityDbContext database,
    UserManager<ApplicationUser> users,
    ILogger<SubscriptionBilling> logger)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyList<SubscriptionPlan>>("list plans", async ct =>
        {
            var products = await ListOfferedProductsAsync(ct);
            var site = (await client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (string.IsNullOrWhiteSpace(site.Currency))
                throw InvalidResponse("plan currency");

            return products.Select(product => new SubscriptionPlan(product.Handle!, product.Name!,
                product.Description, product.PriceInCents!.Value, site.Currency, product.Interval!.Value,
                product.IntervalUnit!.Value)).ToArray();
        }, cancellationToken);

    public Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(
        ClaimsPrincipal principal, string planHandle, CancellationToken cancellationToken) =>
        RunAsync("subscribe", async ct =>
        {
            var user = await GetUserAsync(principal);
            if (string.IsNullOrWhiteSpace(user.Email))
                throw new BillingFailure(StatusCodes.Status422UnprocessableEntity, "Add an email address before subscribing.");

            var customerReference = CustomerReference(user);
            var subscriptionReference = $"eshop-s-{Digest(customerReference + ":" + planHandle)}";
            var products = await ListOfferedProductsAsync(ct);
            if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
                throw new BillingFailure(StatusCodes.Status404NotFound, "This subscription plan is unavailable.");

            var (customer, _) = await CreateOnceAsync(customerReference,
                token => FindCustomerAsync(customerReference, token),
                token => CreateCustomerAsync(user, customerReference, token),
                value => value.Id!.Value, ct);

            var (subscription, created) = await CreateOnceAsync(subscriptionReference,
                token => FindSubscriptionAsync(subscriptionReference, customer.Id!.Value, token),
                token => CreateSubscriptionAsync(subscriptionReference, planHandle, customer.Id!.Value, token),
                value => value.Id!.Value, ct);

            return (ToShopperSubscription(subscription), created);
        }, cancellationToken);

    public Task<IReadOnlyList<ShopperSubscription>> ListMySubscriptionsAsync(
        ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyList<ShopperSubscription>>("list account subscriptions", async ct =>
        {
            var user = await GetUserAsync(principal);
            var customer = await FindCustomerAsync(CustomerReference(user), ct);
            if (customer is null)
                return Array.Empty<ShopperSubscription>();

            var subscriptions = await client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct);
            return subscriptions.Select(response =>
                ToShopperSubscription(RequireSubscription(response?.Subscription, customer.Id.Value))).ToArray();
        }, cancellationToken);

    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        const int pageLimit = 20;
        var products = new List<Product>();

        for (var page = 1; page <= pageLimit; page++)
        {
            var response = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = pageSize,
                    IncludeArchived = false
                }, cancellationToken: ct);

            foreach (var item in response)
            {
                var product = item?.Product ?? throw InvalidResponse("product");
                if (product.ArchivedAt is not null || product.RequireCreditCard == true)
                    continue;

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is null || product.Interval is not > 0 || product.IntervalUnit is null)
                    throw InvalidResponse("plan details");

                products.Add(product);
            }

            if (response.Count < pageSize)
                return products;
        }

        throw InvalidResponse("catalog pagination limit");
    }

    private async Task<ApplicationUser> GetUserAsync(ClaimsPrincipal principal)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = userId is null ? null : await users.FindByIdAsync(userId);
        return user ?? throw new BillingFailure(StatusCodes.Status401Unauthorized, "Sign in again to use subscriptions.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return RequireCustomer(response.Customer, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = user.UserName ?? "eShop",
                    LastName = "Shopper",
                    Email = user.Email!,
                    Reference = reference
                }
            }
        }, WriteOptions, ct);
        return RequireCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return RequireSubscription(response.Subscription, customerId, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        string reference, string planHandle, int customerId, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        return RequireSubscription(response.Subscription, customerId, reference);
    }

    private async Task<(T Value, bool Created)> CreateOnceAsync<T>(string reference,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create,
        Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var reservationId = Digest(settings.BillingTarget + "/" + reference);
        var existing = await find(ct);
        var priorReservation = await database.BillingReservations.FindAsync(new object[] { reservationId }, ct);
        if (existing is not null)
        {
            if (priorReservation is not null)
                await ConfirmReservationAsync(priorReservation, providerId(existing), ct);
            return (existing, false);
        }

        if (priorReservation is not null)
            throw priorReservation.ProviderId is null ? PendingWrite() :
                new BillingFailure(StatusCodes.Status409Conflict, "The previously confirmed billing record is missing in Maxio.");

        var reservation = new BillingReservation
        {
            Id = reservationId,
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };

        database.BillingReservations.Add(reservation);
        try
        {
            await database.SaveChangesAsync(ct);
        }
        catch (Exception exception) when (exception is DbUpdateException ||
                                           (database.Database.IsInMemory() && exception is ArgumentException))
        {
            database.Entry(reservation).State = EntityState.Detached;
            if (!await database.BillingReservations.AnyAsync(row => row.Id == reservationId, ct))
                throw;

            existing = await find(ct);
            return existing is null ? throw PendingWrite() : (existing, false);
        }

        T created;
        try
        {
            created = await create(ct);
        }
        catch (Exception exception) when (exception is SdkException or BillingFailure)
        {
            LogFailure("create billing record", exception);
            existing = await find(ct);
            if (existing is not null)
            {
                await ConfirmReservationAsync(reservation, providerId(existing), ct);
                return (existing, false);
            }

            if (exception is ApiException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity })
            {
                database.BillingReservations.Remove(reservation);
                await database.SaveChangesAsync(ct);
                throw;
            }

            // A lost or unreadable response can follow a committed write. Future calls reconcile by reference.
            throw PendingWrite();
        }

        await ConfirmReservationAsync(reservation, providerId(created), ct);
        return (created, true);
    }

    private async Task ConfirmReservationAsync(BillingReservation reservation, int providerId, CancellationToken ct)
    {
        if (reservation.ProviderId == providerId)
            return;

        reservation.ProviderId = providerId;
        await database.SaveChangesAsync(ct);
    }

    private static Customer RequireCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
            ? customer
            : throw InvalidResponse("customer identity");

    private static Subscription RequireSubscription(Subscription? subscription, int customerId, string? reference = null)
    {
        if (subscription is not { Id: > 0, State: not null } ||
            subscription.Customer?.Id != customerId ||
            (reference is not null && !string.Equals(subscription.Reference, reference, StringComparison.Ordinal)))
            throw InvalidResponse("subscription identity or state");

        return subscription;
    }

    private static ShopperSubscription ToShopperSubscription(Subscription subscription) =>
        new(subscription.Id!.Value, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value, subscription.State!.Value, subscription.NextAssessmentAt);

    private static string CustomerReference(ApplicationUser user) => $"eshop-c-{Digest(user.Id)}";
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
            throw new BillingFailure(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestBudget);
        try
        {
            return await action(deadline.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new BillingFailure(499, "The client closed the request.");
        }
        catch (Exception exception) when (exception is SdkException or OperationCanceledException
                                           or DbUpdateException or DbException)
        {
            LogFailure(operation, exception);
            throw exception switch
            {
                OperationCanceledException or SdkTimeoutException =>
                    new BillingFailure(StatusCodes.Status504GatewayTimeout, "Subscription billing timed out."),
                SdkConnectionException or DbUpdateException or DbException or ApiException
                    { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    new BillingFailure(StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    new BillingFailure(StatusCodes.Status422UnprocessableEntity, "Maxio could not accept the enrollment."),
                _ => new BillingFailure(StatusCodes.Status502BadGateway, "Maxio returned an unexpected response.")
            };
        }
        catch (BillingFailure failure) when (failure.StatusCode == StatusCodes.Status502BadGateway)
        {
            LogFailure(operation, failure);
            throw;
        }
    }

    private void LogFailure(string operation, Exception exception) =>
        logger.LogWarning("Subscription billing operation {Operation} failed ({FailureType}, provider status {ProviderStatus}).",
            operation, exception.GetType().Name, (int?)(exception as ApiException)?.StatusCode);

    private static BillingFailure PendingWrite() => new(StatusCodes.Status409Conflict,
        "The enrollment is awaiting confirmation. Repeat the same request to check its status.");

    private static BillingFailure InvalidResponse(string field) =>
        new(StatusCodes.Status502BadGateway, $"Maxio returned invalid or incomplete {field}.");
}
