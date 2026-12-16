using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record MaxioShopper(string Key, string Email, string FirstName, string LastName);

/// <summary>
/// Shared Maxio operations: the shopper's Maxio customer, plan lookups, ownership
/// checks and bounded paging.
/// </summary>
public sealed class MaxioBillingService
{
    private const int MaxPages = 50;
    private const int PageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        UserManager<ApplicationUser> users,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _db = db;
        _users = users;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<MaxioShopper> GetShopperAsync(CancellationToken cancellationToken)
    {
        var key = _httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("The authenticated caller has no name.");
        }

        var user = await _users.FindByNameAsync(key);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            email = key.Contains('@') ? key : $"{key}@eshop.local";
        }

        var localPart = email.Split('@')[0];
        var segments = localPart
            .Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !string.IsNullOrWhiteSpace(segment))
            .ToArray();

        var firstName = segments.Length > 0 ? segments[0] : "eShop";
        var lastName = segments.Length > 1 ? segments[^1] : "Shopper";

        return new MaxioShopper(key, email, firstName, lastName);
    }

    public async Task<Customer> ResolveCustomerAsync(MaxioShopper shopper, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper.Key },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return await CreateCustomerAsync(shopper, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            var found = await TryReadCustomerAsync(shopper.Key, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }

    private async Task<Customer?> TryReadCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(MaxioShopper shopper, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = shopper.FirstName,
                            LastName = shopper.LastName,
                            Email = shopper.Email,
                            Reference = shopper.Key
                        }
                    }
                },
                requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<CreateCustomerError> exception)
            when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            try
            {
                var existing = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = shopper.Key },
                    cancellationToken: cancellationToken);
                return existing.Customer;
            }
            catch (ApiException<RawError>)
            {
                throw;
            }
        }
        catch (SdkConnectionException)
        {
            var found = await TryReadCustomerAsync(shopper.Key, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }

    public async Task<bool> IsOwnedAsync(int customerId, int subscriptionId, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        return subscriptions.Any(item => item.Subscription?.Id == subscriptionId);
    }

    public async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken);

        return response.Subscription
            ?? throw new InvalidOperationException("Maxio returned no subscription.");
    }

    public async Task<(IReadOnlyList<Product> Plans, bool Truncated)> ListPlansAsync(
        CancellationToken cancellationToken)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: cancellationToken);

            plans.AddRange(response
                .Select(item => item.Product)
                .Where(product => product is not null && product.ArchivedAt is null));

            if (response.Count < PageSize)
            {
                return (plans, false);
            }
        }

        return (plans, true);
    }

    public async Task<Product?> FindPlanByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var (plans, _) = await ListPlansAsync(cancellationToken);
        return plans.FirstOrDefault(plan =>
            string.Equals(plan.Handle, handle, StringComparison.Ordinal));
    }

    public async Task<(IReadOnlyList<ProductPricePoint> PricePoints, bool Truncated)> ListPricePointsAsync(
        int productId,
        bool includeCurrencyPrices,
        CancellationToken cancellationToken)
    {
        var pricePoints = new List<ProductPricePoint>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.ProductPricePoints.ListProductPricePoints(
                new ListProductPricePointsRequest
                {
                    ProductId = ProductId.Int(productId),
                    Page = page,
                    PerPage = PageSize,
                    CurrencyPrices = includeCurrencyPrices
                },
                cancellationToken: cancellationToken);

            pricePoints.AddRange(response.PricePoints);

            if (response.PricePoints.Count < PageSize)
            {
                return (pricePoints, false);
            }
        }

        return (pricePoints, true);
    }

    public async Task<IReadOnlyList<ProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        var response = await _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(),
            cancellationToken: cancellationToken);

        return response
            .Select(item => item.ProductFamily)
            .Where(family => family is not null)
            .Cast<ProductFamily>()
            .ToList();
    }

    public async Task<ProductFamily?> FindProductFamilyAsync(string name, CancellationToken cancellationToken)
    {
        var families = await ListProductFamiliesAsync(cancellationToken);
        return families.FirstOrDefault(family =>
            string.Equals(family.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        return response.Site;
    }

    public async Task<IReadOnlyList<CatalogBrand>> ListBrandsAsync(CancellationToken cancellationToken) =>
        await _db.CatalogBrands.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<(IReadOnlyList<Usage> Usages, bool Truncated)> ListUsagesAsync(
        int subscriptionId,
        int componentId,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        var usages = new List<Usage>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.SubscriptionComponents.ListUsages(
                new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                },
                cancellationToken: cancellationToken);

            usages.AddRange(response.Select(item => item.Usage));

            if (response.Count < PageSize)
            {
                return (usages, false);
            }
        }

        return (usages, true);
    }
}
