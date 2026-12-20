using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Reads the plan catalog from the configured Maxio product family. This is the only source of
/// legal plan handles and price-point ids; no catalog value is hard-coded.
/// </summary>
public sealed class MaxioPlanCatalog(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioOptions> options,
    ILogger<MaxioPlanCatalog> logger)
{
    private readonly MaxioOptions _options = options.Value;
    private const int MaxPages = 10;
    private const int ProductPageSize = 100;
    private const int PricePointPageSize = 200;

    public async Task<PlanCatalogResult> ListAsync(CancellationToken cancellationToken)
    {
        using var budget = MaxioCallBudget.Create(cancellationToken);
        var result = new PlanCatalogResult();
        var plans = new Dictionary<string, SubscriptionPlanDto>(StringComparer.Ordinal);

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = ProductPageSize
                    },
                    cancellationToken: budget.Token);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> ex)
            {
                logger.LogWarning("Maxio product listing failed (HTTP {Status}): {Detail}", (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
                throw new BillingProviderException("The subscription plans could not be loaded. Please try again.", (int)ex.StatusCode);
            }
            catch (ResponseDeserializationException ex)
            {
                logger.LogError(ex, "Maxio product listing returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
                throw new BillingProviderException("The subscription plans could not be loaded. Please try again.", (int)ex.StatusCode);
            }
            catch (SdkTimeoutException ex)
            {
                logger.LogWarning(ex, "Maxio product listing timed out.");
                throw new BillingProviderException("The subscription plans could not be loaded. Please try again.");
            }
            catch (SdkConnectionException ex)
            {
                logger.LogWarning(ex, "Maxio product listing could not be reached.");
                throw new BillingProviderException("The subscription plans could not be loaded. Please try again.");
            }
            catch (AuthSchemeException ex)
            {
                logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
                throw new BillingProviderException("Subscription billing is temporarily unavailable.");
            }

            if (products.Count == 0) break;

            foreach (var product in products.Select(p => p.Product))
            {
                if (string.IsNullOrWhiteSpace(product.Handle)) continue;
                plans[product.Handle] = await BuildPlanAsync(product, budget.Token, result);
            }

            if (products.Count < ProductPageSize) break;
            if (page == MaxPages) result.Truncated = true;
        }

        result.Plans.AddRange(plans.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
        return result;
    }

    public async Task<SubscriptionPlanDto?> ResolveAsync(string handle, CancellationToken cancellationToken)
    {
        var catalog = await ListAsync(cancellationToken);
        return catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
    }

    private async Task<SubscriptionPlanDto> BuildPlanAsync(
        Product product, CancellationToken cancellationToken, PlanCatalogResult catalog)
    {
        var handle = product.Handle!;
        ProductPricePoint? chosen = null;
        var pricePointsTruncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductPricePoint> pricePoints;
            try
            {
                var response = await client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest
                    {
                        ProductId = ProductId.String("handle:" + handle),
                        Page = page,
                        PerPage = PricePointPageSize,
                        FilterType = [PricePointType.Default, PricePointType.Catalog],
                        Archived = false
                    },
                    cancellationToken: cancellationToken);
                pricePoints = response.PricePoints;
            }
            catch (ApiException<RawError> ex)
            {
                logger.LogWarning("Maxio price-point listing for {Plan} failed (HTTP {Status}): {Detail}",
                    handle, (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
                throw new BillingProviderException("Plan pricing could not be loaded. Please try again.", (int)ex.StatusCode);
            }
            catch (ResponseDeserializationException ex)
            {
                logger.LogError(ex, "Maxio price-point listing for {Plan} returned an unreadable body (HTTP {Status}).", handle, (int)ex.StatusCode);
                throw new BillingProviderException("Plan pricing could not be loaded. Please try again.", (int)ex.StatusCode);
            }
            catch (SdkTimeoutException ex)
            {
                logger.LogWarning(ex, "Maxio price-point listing for {Plan} timed out.", handle);
                throw new BillingProviderException("Plan pricing could not be loaded. Please try again.");
            }
            catch (SdkConnectionException ex)
            {
                logger.LogWarning(ex, "Maxio price-point listing for {Plan} could not be reached.", handle);
                throw new BillingProviderException("Plan pricing could not be loaded. Please try again.");
            }
            catch (AuthSchemeException ex)
            {
                logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
                throw new BillingProviderException("Subscription billing is temporarily unavailable.");
            }

            chosen ??= pricePoints
                .Where(p => p.Id.HasValue && p.ArchivedAt is null)
                .OrderBy(p => p.Type == PricePointType.Default ? 0 : 1)
                .FirstOrDefault();

            if (pricePoints.Count < PricePointPageSize) break;
            if (page == MaxPages) pricePointsTruncated = true;
        }

        catalog.Truncated |= pricePointsTruncated;
        if (chosen is null)
        {
            throw new BillingProviderException("This plan has no active price point and cannot be subscribed to.", 502);
        }

        var priceInCents = chosen.PriceInCents ?? product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            Handle = handle,
            Name = product.Name ?? handle,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = chosen.Interval ?? product.Interval ?? 1,
            IntervalUnit = (chosen.IntervalUnit ?? product.IntervalUnit)?.Value ?? string.Empty,
            PricePointId = chosen.Id!.Value,
            PricePointHandle = chosen.Handle ?? string.Empty,
            PricePointType = chosen.Type?.Value ?? string.Empty,
            InitialChargeInCents = chosen.InitialChargeInCents ?? product.InitialChargeInCents ?? 0,
            HasTrial = (chosen.TrialInterval ?? product.TrialInterval ?? 0) > 0 ||
                       (chosen.TrialPriceInCents ?? 0) > 0,
            RequiresPaymentMethod = product.RequireCreditCard ?? false,
            Taxable = product.Taxable ?? false,
            NeverExpires = product.ExpirationIntervalUnit is null ||
                           product.ExpirationIntervalUnit == ExpirationIntervalUnit.Never
        };
    }
}
