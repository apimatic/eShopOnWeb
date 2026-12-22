using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Reads the subscription plans (Maxio products) of the configured product family
/// (Maxio:ProductFamilyHandle) and enforces the cross-operation invariant that a plan offered to
/// a subscriber is one the family's listing returned.
/// </summary>
public class MaxioPlanService
{
    // Page-based paging driven by the operation's own Page/PerPage parameters (the SDK has no
    // paging helper for this operation). PerPage is the request record's [Maximum(200)]; the
    // page cap is the backstop that keeps the walk bounded even if the provider misbehaves.
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCallRunner _callRunner;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioPlanService> _logger;

    public MaxioPlanService(
        MaxioAdvancedBillingClient client,
        MaxioCallRunner callRunner,
        IOptions<MaxioOptions> options,
        ILogger<MaxioPlanService> logger)
    {
        _client = client;
        _callRunner = callRunner;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Lists every plan of the configured product family, walking pages until a short page.
    /// The returned list is complete or the call throws — it is never silently truncated.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle
            ?? throw new MaxioProviderException("Maxio:ProductFamilyHandle is not configured.", 500);

        var plans = new List<SubscriptionPlanDto>();
        var page = 1;

        while (true)
        {
            IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> batch;
            try
            {
                batch = await _callRunner.RunAsync(
                    ct => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            // The family is addressed by its handle (the request record's doc:
                            // "Either the product family's id or its handle prefixed with `handle:`").
                            ProductFamilyId = $"handle:{familyHandle}",
                            Page = page,
                            PerPage = PerPage
                        },
                        cancellationToken: ct),
                    cancellationToken);
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Maxio plan listing failed for family '{Family}' page {Page} (correlation {CorrelationId}).",
                    familyHandle, page, correlationId);
                throw new MaxioProviderException("The subscription plans could not be loaded from the billing provider.", 502, ex);
            }

            foreach (var productResponse in batch)
            {
                if (productResponse.Product is { } product)
                {
                    plans.Add(MapPlan(product));
                }
            }

            _logger.LogInformation(
                "Listed Maxio product family '{Family}' page {Page}: {Count} product(s) (correlation {CorrelationId}).",
                familyHandle, page, batch.Count, correlationId);

            if (batch.Count < PerPage)
            {
                break; // Short page = last page.
            }

            if (++page > MaxPages)
            {
                // Hitting the cap means the answer would be partial — never return a silently
                // truncated catalog; surface the failure instead.
                _logger.LogError(
                    "Maxio plan listing exceeded the {MaxPages}-page cap for family '{Family}' (correlation {CorrelationId}).",
                    MaxPages, familyHandle, correlationId);
                throw new MaxioProviderException("The subscription plan catalog exceeded the maximum supported size.", 502);
            }
        }

        return plans;
    }

    /// <summary>
    /// Cross-operation invariant gate: the caller-supplied plan handle must be one the plan
    /// listing returned for the configured product family — a handle that exists anywhere on the
    /// site is not sufficient. Throws <see cref="MaxioPlanNotOfferedException"/> (404) otherwise.
    /// </summary>
    public async Task<SubscriptionPlanDto> EnsurePlanOfferedAsync(string productHandle, Guid correlationId, CancellationToken cancellationToken = default)
    {
        var plans = await ListPlansAsync(correlationId, cancellationToken);

        foreach (var plan in plans)
        {
            if (string.Equals(plan.Handle, productHandle, StringComparison.Ordinal))
            {
                return plan;
            }
        }

        _logger.LogWarning("Plan '{ProductHandle}' is not part of product family '{Family}' (correlation {CorrelationId}).",
            productHandle, _options.ProductFamilyHandle, correlationId);
        throw new MaxioPlanNotOfferedException($"Plan '{productHandle}' is not part of the offered subscription catalog.");
    }

    private static SubscriptionPlanDto MapPlan(MaxioAdvancedBilling.Models.Product product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        // OpenStringEnum's ToString/Value yield the raw wire value (e.g. "months").
        IntervalUnit = product.IntervalUnit?.ToString(),
        RequireCreditCard = product.RequireCreditCard ?? false
    };
}