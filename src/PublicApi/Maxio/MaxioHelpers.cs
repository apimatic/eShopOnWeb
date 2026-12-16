using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioHelpers
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 50;
    private const int UsagePerPage = 200;
    private const int MaxUsagePages = 50;

    public static string RequireUserName(HttpContext context)
    {
        var userName = context.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioProviderException(400, "A signed-in shopper is required.");
        }

        return userName;
    }

    public static CancellationToken GetCancellationToken(HttpContext? context) =>
        context?.RequestAborted ?? CancellationToken.None;

    public static async Task<Subscription> ReadSubscriptionAsync(
        MaxioAdvancedBillingClient client,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        var response = await MaxioCall.ExecuteAsync(() =>
            client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: cancellationToken));

        return response.Subscription
               ?? throw new MaxioProviderException(404, "Subscription not found.");
    }

    public static async Task<Subscription> ReadOwnedSubscriptionAsync(
        MaxioAdvancedBillingClient client,
        int subscriptionId,
        string userName,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionAsync(client, subscriptionId, cancellationToken);

        if (!string.Equals(subscription.Customer?.Reference, userName, StringComparison.Ordinal))
        {
            throw new MaxioProviderException(404, "Subscription not found.");
        }

        return subscription;
    }

    public static async Task<Site> ReadSiteAsync(
        MaxioAdvancedBillingClient client,
        CancellationToken cancellationToken)
    {
        var response = await MaxioCall.ExecuteAsync(() =>
            client.Sites.ReadSite(cancellationToken: cancellationToken));

        return response.Site
               ?? throw new MaxioProviderException(null, "Maxio did not return the site.");
    }

    public static async Task<Customer> EnsureCustomerAsync(
        MaxioAdvancedBillingClient client,
        string userName,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await MaxioCall.ExecuteAsync(() =>
                client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userName },
                    cancellationToken: cancellationToken));

            return existing.Customer
                   ?? throw new MaxioProviderException(null, "Maxio did not return the customer.");
        }
        catch (MaxioProviderException ex) when (ex.StatusCode == 404)
        {
            // The JWT user has no Maxio customer yet; create one below.
        }

        var at = userName.IndexOf('@', StringComparison.Ordinal);
        var localPart = at > 0 ? userName[..at] : userName;
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "Shopper" : localPart;
        var email = userName.Contains('@', StringComparison.Ordinal)
            ? userName
            : $"{userName}@shopper.local";

        try
        {
            var created = await MaxioCall.ExecuteAsync<CustomerResponse, CreateCustomerError>(
                () => client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = "Shopper",
                                Email = email,
                                Reference = userName
                            }
                        }
                    },
                    cancellationToken: cancellationToken),
                DescribeCustomerError);

            return created.Customer
                   ?? throw new MaxioProviderException(null, "Maxio did not return the customer.");
        }
        catch (MaxioProviderException ex) when (ex.StatusCode == 422)
        {
            var existing = await MaxioCall.ExecuteAsync(() =>
                client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userName },
                    cancellationToken: cancellationToken));

            if (existing.Customer is null)
            {
                throw;
            }

            return existing.Customer;
        }
    }

    public static async Task<(List<Product> Plans, bool Truncated)> ListPlansAsync(
        MaxioAdvancedBillingClient client,
        CancellationToken cancellationToken)
    {
        var plans = new List<Product>();
        var page = 1;
        var truncated = false;

        while (true)
        {
            var items = await MaxioCall.ExecuteAsync(() =>
                client.Products.ListProducts(
                    new ListProductsRequest
                    {
                        Page = page,
                        PerPage = PlansPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken));

            if (items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                if (item.Product is { ArchivedAt: null } product)
                {
                    plans.Add(product);
                }
            }

            if (items.Count < PlansPerPage)
            {
                break;
            }

            if (page >= MaxPlanPages)
            {
                truncated = true;
                break;
            }

            page++;
        }

        return (plans, truncated);
    }

    public static async Task<Subscription?> TryFindSubscriptionAsync(
        MaxioAdvancedBillingClient client,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await MaxioCall.ExecuteAsync(() =>
                client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken));

            return response.Subscription;
        }
        catch (MaxioProviderException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public static async Task<Subscription?> TryFindSubscriptionQuietAsync(
        MaxioAdvancedBillingClient client,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TryFindSubscriptionAsync(client, reference, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<Subscription?> TrySettleSubscriptionAsync(
        MaxioAdvancedBillingClient client,
        int subscriptionId,
        Func<Subscription, bool> settled,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await ReadSubscriptionAsync(client, subscriptionId, cancellationToken);
            return settled(subscription) ? subscription : null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<Product?> TryReadProductByHandleAsync(
        MaxioAdvancedBillingClient client,
        string handle,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await MaxioCall.ExecuteAsync(() =>
                client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle },
                    cancellationToken: cancellationToken));

            return response.Product;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ProductPricePoint?> TryReadProductPricePointAsync(
        MaxioAdvancedBillingClient client,
        int productId,
        int pricePointId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await MaxioCall.ExecuteAsync(() =>
                client.ProductPricePoints.ReadProductPricePoint(
                    new ReadProductPricePointRequest
                    {
                        ProductId = ProductId.Int(productId),
                        PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                        CurrencyPrices = true
                    },
                    cancellationToken: cancellationToken));

            return response.PricePoint;
        }
        catch
        {
            return null;
        }
    }

    public static CollectionMethod DetermineCollectionMethod(Site site)
    {
        if (site.RelationshipInvoicingEnabled == true)
        {
            return CollectionMethod.Remittance;
        }

        if (site.RelationshipInvoicingEnabled == false)
        {
            return CollectionMethod.Invoice;
        }

        if (CollectionMethod.TryGetKnownValue(site.DefaultPaymentCollectionMethod, out var known)
            && known is not null)
        {
            return known;
        }

        throw new MaxioProviderException(
            null,
            "The Maxio site does not declare a usable payment collection method.");
    }

    public static string BuildSubscriptionReference(string userName, string planHandle)
    {
        var raw = $"sub:{userName}:{planHandle}";
        if (raw.Length <= 255)
        {
            return raw;
        }

        return string.Concat(raw[..240], "-", Hash(raw));
    }

    public static async Task<ProductFamily> EnsureProductFamilyAsync(
        MaxioAdvancedBillingClient client,
        CatalogBrand brand,
        CancellationToken cancellationToken)
    {
        var familyHandle = BuildFamilyHandle(brand);

        var families = await MaxioCall.ExecuteAsync(() =>
            client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: cancellationToken));

        var existing = FindFamily(families, familyHandle, brand.Brand);
        if (existing?.Id is int existingId)
        {
            return existing;
        }

        try
        {
            var created = await MaxioCall.ExecuteAsync<ProductFamilyResponse, CreateProductFamilyError>(
                () => client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily
                            {
                                Name = brand.Brand,
                                Handle = familyHandle,
                                Description = $"Catalog brand {brand.Brand}"
                            }
                        }
                    },
                    cancellationToken: cancellationToken),
                error => error.TryGetErrorListResponseModel(out var model)
                    ? DescribeErrorList(model)
                    : null);

            return created.ProductFamily
                   ?? throw new MaxioProviderException(null, "Maxio did not return the product family.");
        }
        catch (MaxioProviderException ex) when (ex.StatusCode == 422)
        {
            var again = await MaxioCall.ExecuteAsync(() =>
                client.ProductFamilies.ListProductFamilies(
                    new ListProductFamiliesRequest(),
                    cancellationToken: cancellationToken));

            var found = FindFamily(again, familyHandle, brand.Brand);
            if (found?.Id is int foundId)
            {
                return found;
            }

            throw;
        }
        catch (MaxioProviderException ex) when (ex.StatusCode is null)
        {
            try
            {
                var again = await MaxioCall.ExecuteAsync(() =>
                    client.ProductFamilies.ListProductFamilies(
                        new ListProductFamiliesRequest(),
                        cancellationToken: cancellationToken));

                var found = FindFamily(again, familyHandle, brand.Brand);
                if (found?.Id is not null)
                {
                    return found;
                }
            }
            catch
            {
                // The outcome remains unknown; report the original transport failure.
            }

            throw;
        }
    }

    public static string BuildFamilyHandle(CatalogBrand brand) =>
        TrimHandle($"brand-{brand.Id}-{Slug(brand.Brand)}");

    public static string BuildProductHandle(string name, int brandId) =>
        TrimHandle($"plan-{brandId}-{Slug(name)}-{Hash(name)}");

    public static long ToCents(decimal amount)
    {
        var cents = decimal.Round(amount * 100m, MidpointRounding.AwayFromZero);
        if (cents > int.MaxValue || cents < int.MinValue)
        {
            throw new MaxioProviderException(400, "The amount is too large.");
        }

        return (long)cents;
    }

    public static PlanDto MapPlan(Product product) =>
        new()
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ProductFamilyId = product.ProductFamily?.Id,
            ProductFamilyName = product.ProductFamily?.Name,
            Brand = product.ProductFamily?.Name,
            DefaultProductPricePointId = product.DefaultProductPricePointId
        };

    public static SubscriptionDto MapSubscription(Subscription subscription) =>
        new()
        {
            Id = subscription.Id,
            State = subscription.State?.Value,
            ProductId = subscription.Product?.Id,
            ProductHandle = subscription.Product?.Handle,
            ProductName = subscription.Product?.Name,
            CustomerId = subscription.Customer?.Id,
            CustomerReference = subscription.Customer?.Reference,
            BalanceInCents = subscription.BalanceInCents,
            Paid = (subscription.BalanceInCents ?? 0) <= 0,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            Currency = subscription.Currency,
            Reference = subscription.Reference
        };

    public static CurrencyPriceDto MapCurrencyPrice(CurrencyPrice price) =>
        new()
        {
            Id = price.Id,
            Currency = price.Currency,
            Price = price.Price,
            Role = price.Role?.Value,
            ProductPricePointId = price.ProductPricePointId
        };

    public static decimal ParseQuantity(QuantityAllocationPreviewItem? quantity)
    {
        if (quantity is null)
        {
            return 0m;
        }

        if (quantity.TryGetInt(out var intValue))
        {
            return intValue;
        }

        if (quantity.TryGetString(out var stringValue)
            && decimal.TryParse(stringValue, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        if (quantity.TryGetUnknown(out var raw)
            && raw.ValueKind == JsonValueKind.Number
            && raw.TryGetDecimal(out var decimalValue))
        {
            return decimalValue;
        }

        return 0m;
    }

    public static string? DescribeErrorList(ErrorListResponseModel? model) =>
        model is null ? null : string.Join("; ", model.Errors);

    public static string? DescribeCustomerError(CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            return model.Errors.Match(
                onCustomerError: customerError => MaxioCall.DescribeJson(customerError),
                onListOfString: messages => string.Join("; ", messages),
                otherwise: raw => raw.ToString());
        }

        return error.TryGetRawError(out var rawError)
            ? MaxioCall.DescribeRaw(rawError)
            : null;
    }

    public static string? DescribeCancelError(CancelSubscriptionError error)
    {
        if (error.TryGetCancelSubscriptionErrorResponse(out var model) && model is not null)
        {
            return model.Match(
                onErrorListResponseModel: list => string.Join("; ", list.Errors),
                onSingleErrorResponseModel: single => single.Error,
                otherwise: raw => raw.ToString());
        }

        if (error.TryGetNoContent(out var noContent))
        {
            return MaxioCall.DescribeRaw(noContent);
        }

        return error.TryGetRawError(out var rawError)
            ? MaxioCall.DescribeRaw(rawError)
            : null;
    }

    public static string? DescribeCurrencyPriceError(CreateProductCurrencyPricesError error)
    {
        if (error.TryGetErrorArrayMapResponseModel(out var model))
        {
            return MaxioCall.DescribeJson(model);
        }

        return error.TryGetRawError(out var rawError)
            ? MaxioCall.DescribeRaw(rawError)
            : null;
    }

    private static ProductFamily? FindFamily(
        IReadOnlyList<ProductFamilyResponse> families,
        string handle,
        string name) =>
        families
            .Select(response => response.ProductFamily)
            .FirstOrDefault(family => family is not null
                && (string.Equals(family.Handle, handle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(family.Name, name, StringComparison.OrdinalIgnoreCase)));

    private static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "plan";
        }

        var normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);

        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if ((character >= 'a' && character <= 'z')
                || (character >= 'A' && character <= 'Z')
                || (character >= '0' && character <= '9'))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0)
        {
            return "plan";
        }

        return slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static string TrimHandle(string handle) =>
        handle.Length > 80 ? handle[..80].TrimEnd('-') : handle;
}
