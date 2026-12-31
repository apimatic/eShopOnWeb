using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int ProductPageSize = 200;
    private const int MaxProductPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnknownOutcomeRecoveryBudget = TimeSpan.FromSeconds(15);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalogContext;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext catalogContext,
        MaxioSettings settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _catalogContext = catalogContext;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateCallBudget(cancellationToken);
        cancellationToken = budget.Token;
        var site = await ReadSiteAsync(cancellationToken);
        var catalog = await ReadProductCatalogAsync(site.Currency, cancellationToken);
        return new SubscriptionPlansResponse(catalog.Plans, catalog.IsTruncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken)
    {
        using var budget = CreateCallBudget(cancellationToken);
        cancellationToken = budget.Token;

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "A plan handle is required.");
        }

        var site = await ReadSiteAsync(cancellationToken);
        if (site.Test != true)
        {
            throw new MaxioBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Subscription changes are available only on a Maxio test site.");
        }

        var catalog = await ReadProductCatalogAsync(site.Currency, cancellationToken);
        if (catalog.IsTruncated)
        {
            throw new MaxioBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "The plan catalog is too large to validate completely.");
        }

        var product = catalog.Products.SingleOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal) &&
            candidate.ArchivedAt is null &&
            candidate.Interval is > 0 &&
            candidate.IntervalUnit is not null);
        if (product is null)
        {
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "The requested plan is not available.");
        }

        var customer = await GetOrCreateCustomerAsync(user, cancellationToken);
        var subscriptionReference = MakeSubscriptionReference(user.Id, productHandle);
        var (link, ownsClaim) = await ClaimSubscriptionAsync(user.Id, productHandle, subscriptionReference, cancellationToken);

        Subscription? existingSubscription;
        try
        {
            existingSubscription = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        }
        catch (SdkException)
        {
            if (ownsClaim)
            {
                await ReleaseSubscriptionClaimAsync(link, cancellationToken);
            }

            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio could not confirm the subscription state.");
        }

        if (existingSubscription is not null)
        {
            ValidateSubscriptionMatch(existingSubscription, productHandle, customer.Id);
            await CompleteSubscriptionClaimAsync(link, existingSubscription, cancellationToken);
            return ToSubscriptionDto(existingSubscription, product);
        }

        if (!ownsClaim)
        {
            throw new MaxioBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "A previous subscription request is still being reconciled. Retry shortly.");
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customer.Id,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                                ? CollectionMethod.Remittance
                                : CollectionMethod.Invoice
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var createdSubscription = response.Subscription;
            if (createdSubscription?.Id is null)
            {
                return await ReconcileSubscriptionOutcomeAsync(
                    link,
                    subscriptionReference,
                    productHandle,
                    product,
                    customer.Id,
                    cancellationToken);
            }

            ValidateSubscriptionMatch(createdSubscription, productHandle, customer.Id);
            await CompleteSubscriptionClaimAsync(link, createdSubscription, cancellationToken);
            return ToSubscriptionDto(createdSubscription, product);
        }
        catch (ApiException<CreateSubscriptionError> exception)
            when (exception.Error.TryGetErrorListResponseModel(out _))
        {
            exception.Error.TryGetErrorListResponseModel(out var errorList);
            _logger.LogWarning(
                "Maxio rejected subscription creation with status {StatusCode} and {ValidationErrorCount} validation errors.",
                exception.StatusCode,
                errorList!.Errors.Count);
            await ReleaseSubscriptionClaimAsync(link, cancellationToken);
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "Maxio rejected the subscription request.");
        }
        catch (AuthSchemeException)
        {
            await ReleaseSubscriptionClaimAsync(link, cancellationToken);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio authentication is unavailable.");
        }
        catch (OperationCanceledException)
        {
            using var recoveryBudget = new CancellationTokenSource(UnknownOutcomeRecoveryBudget);
            await TrySettleSubscriptionAfterUnknownAsync(
                link,
                subscriptionReference,
                productHandle,
                product,
                customer.Id,
                recoveryBudget.Token);
            throw;
        }
        catch (SdkException)
        {
            return await ReconcileSubscriptionOutcomeAsync(
                link,
                subscriptionReference,
                productHandle,
                product,
                customer.Id,
                cancellationToken);
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        using var budget = CreateCallBudget(cancellationToken);
        cancellationToken = budget.Token;

        var site = await ReadSiteAsync(cancellationToken);
        var catalog = await ReadProductCatalogAsync(site.Currency, cancellationToken);
        if (catalog.IsTruncated)
        {
            throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The plan catalog could not be read completely.");
        }

        var customerReference = MakeCustomerReference(user.Id);
        var customer = await TryReadCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            var localLink = await _catalogContext.MaxioCustomerLinks
                .AsNoTracking()
                .SingleOrDefaultAsync(link => link.UserId == user.Id, cancellationToken);
            if (localLink is { State: MaxioProvisioningState.Pending })
            {
                throw new MaxioBillingException(
                    StatusCodes.Status503ServiceUnavailable,
                    "The customer record is still being reconciled with Maxio.");
            }

            return new MySubscriptionsResponse([]);
        }

        await UpsertCustomerLinkFromProviderAsync(user.Id, customerReference, customer.Id, cancellationToken);

        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id },
            cancellationToken: cancellationToken);

        var familyHandles = catalog.Products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => product.Handle!)
            .ToHashSet(StringComparer.Ordinal);

        var views = subscriptions
            .Select(item => item.Subscription)
            .Where(item => item?.Product?.Handle is { } handle && familyHandles.Contains(handle))
            .Select(item => ToSubscriptionDto(item!, fallbackCurrency: site.Currency))
            .OrderByDescending(item => item.NextBillingDate)
            .ToArray();

        return new MySubscriptionsResponse(views);
    }

    private async Task<MaxioAdvancedBilling.Models.Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        return response.Site ?? throw new MaxioBillingException(
            StatusCodes.Status502BadGateway,
            "Maxio did not return site information.");
    }

    private async Task<ProductCatalog> ReadProductCatalogAsync(string? currency, CancellationToken cancellationToken)
    {
        var products = new List<MaxioAdvancedBilling.Models.Product>();
        var isTruncated = false;

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = ProductPageSize,
                    IncludeArchived = true
                },
                cancellationToken: cancellationToken);

            products.AddRange(batch.Select(result => result.Product));
            if (batch.Count < ProductPageSize)
            {
                break;
            }

            if (page == MaxProductPages)
            {
                isTruncated = true;
            }
        }

        var plans = products
            .Where(product => product.ArchivedAt is null && product.Interval is > 0 && product.IntervalUnit is not null)
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name))
            .Select(product => ToPlanDto(product, currency))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ProductCatalog(products, plans, isTruncated);
    }

    private async Task<CustomerRecord> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = MakeCustomerReference(user.Id);
        var link = await _catalogContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
        var ownsClaim = link is null;

        if (ownsClaim)
        {
            link = new MaxioCustomerLink
            {
                UserId = user.Id,
                CustomerReference = reference,
                State = MaxioProvisioningState.Pending,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _catalogContext.MaxioCustomerLinks.Add(link);
            try
            {
                await _catalogContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _catalogContext.Entry(link).State = EntityState.Detached;
                link = await _catalogContext.MaxioCustomerLinks
                    .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
                if (link is null)
                {
                    throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The customer request could not claim its billing record.");
                }

                ownsClaim = false;
            }
        }

        if (link is null)
        {
            throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The customer billing record is unavailable.");
        }

        if (!ownsClaim)
        {
            var reconciledCustomer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (reconciledCustomer is not null)
            {
                await CompleteCustomerClaimAsync(link, reconciledCustomer.Id, cancellationToken);
                return reconciledCustomer;
            }

            throw new MaxioBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "A previous customer request is still being reconciled with Maxio.");
        }

        CustomerRecord? existingCustomer;
        try
        {
            existingCustomer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await ReleaseCustomerClaimAsync(link, CancellationToken.None);
            throw;
        }
        catch (SdkException)
        {
            await ReleaseCustomerClaimAsync(link, CancellationToken.None);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio could not confirm the customer state.");
        }

        if (existingCustomer is not null)
        {
            await CompleteCustomerClaimAsync(link, existingCustomer.Id, cancellationToken);
            return existingCustomer;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            await ReleaseCustomerClaimAsync(link, cancellationToken);
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "The eShop account must have an email address to subscribe.");
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Customer?.Id is not int customerId)
            {
                return await ReconcileCustomerOutcomeAsync(link, reference, cancellationToken);
            }

            await CompleteCustomerClaimAsync(link, customerId, cancellationToken);
            return new CustomerRecord(customerId);
        }
        catch (ApiException<CreateCustomerError> exception)
            when (exception.Error.TryGetCustomerErrorResponseModel(out _))
        {
            await ReleaseCustomerClaimAsync(link, cancellationToken);
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "Maxio rejected the customer request.");
        }
        catch (AuthSchemeException)
        {
            await ReleaseCustomerClaimAsync(link, CancellationToken.None);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio authentication is unavailable.");
        }
        catch (OperationCanceledException)
        {
            using var recoveryBudget = new CancellationTokenSource(UnknownOutcomeRecoveryBudget);
            await TrySettleCustomerAfterUnknownAsync(link, reference, recoveryBudget.Token);
            throw;
        }
        catch (SdkException)
        {
            return await ReconcileCustomerOutcomeAsync(link, reference, cancellationToken);
        }
    }

    private async Task<CustomerRecord?> TryReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            if (response.Customer?.Id is not int customerId)
            {
                throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio returned an incomplete customer record.");
            }

            return new CustomerRecord(customerId);
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<CustomerRecord> ReconcileCustomerOutcomeAsync(
        MaxioCustomerLink link,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                await CompleteCustomerClaimAsync(link, found.Id, CancellationToken.None);
                return found;
            }
        }
        catch (SdkException)
        {
            // The durable pending claim remains available for another reference lookup on the next request.
        }

        throw new MaxioBillingException(
            StatusCodes.Status503ServiceUnavailable,
            "The customer request outcome is still being confirmed with Maxio. Retry later.");
    }

    private async Task TrySettleCustomerAfterUnknownAsync(
        MaxioCustomerLink link,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                await CompleteCustomerClaimAsync(link, found.Id, CancellationToken.None);
            }
        }
        catch (SdkException)
        {
            // Keep the claim pending; a later call will repeat the provider reference lookup.
        }
    }

    private async Task<(MaxioSubscriptionLink Link, bool OwnsClaim)> ClaimSubscriptionAsync(
        string userId,
        string productHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        var link = await _catalogContext.MaxioSubscriptionLinks.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        if (link is not null)
        {
            return (link, false);
        }

        link = new MaxioSubscriptionLink
        {
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = subscriptionReference,
            State = MaxioProvisioningState.Pending,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        _catalogContext.MaxioSubscriptionLinks.Add(link);
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
            return (link, true);
        }
        catch (DbUpdateException)
        {
            _catalogContext.Entry(link).State = EntityState.Detached;
            var existing = await _catalogContext.MaxioSubscriptionLinks.SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            if (existing is null)
            {
                throw new MaxioBillingException(StatusCodes.Status503ServiceUnavailable, "The subscription request could not claim its billing record.");
            }

            return (existing, false);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
            when (exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionOutcomeAsync(
        MaxioSubscriptionLink link,
        string reference,
        string productHandle,
        MaxioAdvancedBilling.Models.Product product,
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                ValidateSubscriptionMatch(found, productHandle, customerId);
                await CompleteSubscriptionClaimAsync(link, found, CancellationToken.None);
                return ToSubscriptionDto(found, product);
            }
        }
        catch (SdkException)
        {
            // The durable pending claim remains available for another reference lookup on the next request.
        }

        throw new MaxioBillingException(
            StatusCodes.Status503ServiceUnavailable,
            "The subscription request outcome is still being confirmed with Maxio. Retry later.");
    }

    private async Task TrySettleSubscriptionAfterUnknownAsync(
        MaxioSubscriptionLink link,
        string reference,
        string productHandle,
        MaxioAdvancedBilling.Models.Product product,
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                ValidateSubscriptionMatch(found, productHandle, customerId);
                await CompleteSubscriptionClaimAsync(link, found, CancellationToken.None);
            }
        }
        catch (SdkException)
        {
            // Keep the claim pending; a later call will repeat the provider reference lookup.
        }
    }

    private async Task CompleteCustomerClaimAsync(
        MaxioCustomerLink link,
        int customerId,
        CancellationToken cancellationToken)
    {
        link.MaxioCustomerId = customerId;
        link.State = MaxioProvisioningState.Complete;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        _catalogContext.MaxioCustomerLinks.Remove(link);
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteSubscriptionClaimAsync(
        MaxioSubscriptionLink link,
        Subscription subscription,
        CancellationToken cancellationToken)
    {
        if (subscription.Id is not int subscriptionId)
        {
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio returned an incomplete subscription record.");
        }

        link.MaxioSubscriptionId = subscriptionId;
        link.State = MaxioProvisioningState.Complete;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionLink link, CancellationToken cancellationToken)
    {
        _catalogContext.MaxioSubscriptionLinks.Remove(link);
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task UpsertCustomerLinkFromProviderAsync(
        string userId,
        string reference,
        int customerId,
        CancellationToken cancellationToken)
    {
        var link = await _catalogContext.MaxioCustomerLinks.SingleOrDefaultAsync(
            item => item.UserId == userId,
            cancellationToken);
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = reference,
                MaxioCustomerId = customerId,
                State = MaxioProvisioningState.Complete,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _catalogContext.MaxioCustomerLinks.Add(link);
            try
            {
                await _catalogContext.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException)
            {
                _catalogContext.Entry(link).State = EntityState.Detached;
                link = await _catalogContext.MaxioCustomerLinks.SingleOrDefaultAsync(
                    item => item.UserId == userId,
                    cancellationToken);
                if (link is null)
                {
                    throw;
                }
            }
        }

        link.CustomerReference = reference;
        link.MaxioCustomerId = customerId;
        link.State = MaxioProvisioningState.Complete;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private static void ValidateSubscriptionMatch(Subscription subscription, string productHandle, int customerId)
    {
        if (subscription.Product?.Handle is { } actualHandle &&
            !string.Equals(actualHandle, productHandle, StringComparison.Ordinal))
        {
            throw new MaxioBillingException(StatusCodes.Status409Conflict, "The subscription reference belongs to a different plan.");
        }

        if (subscription.Customer?.Id is int actualCustomerId && actualCustomerId != customerId)
        {
            throw new MaxioBillingException(StatusCodes.Status409Conflict, "The subscription reference belongs to a different customer.");
        }
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioAdvancedBilling.Models.Product product, string? currency)
    {
        return new SubscriptionPlanDto(
            product.Handle!,
            product.Name!,
            product.PriceInCents,
            product.PriceInCents / 100m,
            currency,
            product.Interval,
            product.IntervalUnit?.Value);
    }

    private static SubscriptionDto ToSubscriptionDto(
        Subscription subscription,
        MaxioAdvancedBilling.Models.Product? fallbackProduct = null,
        string? fallbackCurrency = null)
    {
        if (subscription.Id is not int id)
        {
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "Maxio returned an incomplete subscription record.");
        }

        var product = subscription.Product ?? fallbackProduct;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents;
        return new SubscriptionDto(
            id,
            subscription.Reference ?? string.Empty,
            product?.Handle ?? string.Empty,
            product?.Name ?? string.Empty,
            priceInCents,
            priceInCents / 100m,
            subscription.Currency ?? fallbackCurrency,
            subscription.State?.Value ?? "unknown",
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt);
    }

    private static string MakeCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string MakeSubscriptionReference(string userId, string productHandle) =>
        $"eshop-subscription-{userId}-{productHandle}";

    private sealed record CustomerRecord(int Id);

    private sealed record ProductCatalog(
        IReadOnlyList<MaxioAdvancedBilling.Models.Product> Products,
        IReadOnlyList<SubscriptionPlanDto> Plans,
        bool IsTruncated);

    private static CancellationTokenSource CreateCallBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CallBudget);
        return budget;
    }
}
