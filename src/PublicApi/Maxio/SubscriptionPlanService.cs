using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionPlanService
{
    /// <summary>
    /// Lists every subscription plan (product) offered in the configured Maxio product
    /// family, walking all pages.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// Read path for the subscription catalog: wraps
/// <c>client.ProductFamilies.ListProductsForProductFamily</c> (family passed as
/// <c>handle:</c> + <c>Maxio:ProductFamilyHandle</c>, so no family-lookup call is needed —
/// the request record accepts the handle-prefixed form directly) and drives its page
/// parameters itself: the SDK fetches one response per call, a page shorter than
/// <see cref="PerPage"/> (empty when there are no results) ends the walk, and a
/// page cap that does not depend on the provider's cooperation backstops the loop.
/// </summary>
public class SubscriptionPlanService : ISubscriptionPlanService
{
    private const int PerPage = 100; // request-record maximum is 200
    private const int MaxPages = 20; // backstop: 2,000 plans is already pathological

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionPlanService> _logger;

    public SubscriptionPlanService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        ILogger<SubscriptionPlanService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            // One deadline for the whole walk: the loop makes several SDK calls and their
            // per-attempt bounds add up. The token is linked to the caller's (request abort).
            return await SdkCallBudget.Bounded(
                token => ListPlansCoreAsync(correlationId, token),
                cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The caller's own cancellation passes through untouched; this arm means the
            // total budget expired while the request was still alive.
            throw new MaxioBillingException(
                504, "The subscription catalog request did not complete within its time budget.", ex);
        }
    }

    private async Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansCoreAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        var familyReference = "handle:" + _settings.ProductFamilyHandle;
        var plans = new List<SubscriptionPlanInfo>();

        for (var page = 1; ; page++)
        {
            var products = await FetchPageAsync(familyReference, page, correlationId, cancellationToken);

            foreach (var productResponse in products)
            {
                var product = productResponse.Product;
                if (product is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanInfo(
                    product.Id,
                    product.Handle,
                    product.Name,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            // A short page terminates the walk (the request record's docs: empty result
            // set when there are no more results).
            if (products.Count < PerPage)
            {
                break;
            }

            if (page >= MaxPages)
            {
                // A bound that silently truncates is its own defect, and this response shape
                // cannot express "partial" — log it as well as throwing.
                _logger.LogWarning(
                    "Subscription plan page loop hit the {MaxPages}-page cap for product family '{ProductFamilyHandle}' (correlation {CorrelationId}).",
                    MaxPages, _settings.ProductFamilyHandle, correlationId);
                throw new MaxioBillingException(500, "The subscription catalog could not be loaded: too many plan pages.");
            }
        }

        _logger.LogInformation(
            "Maxio ListProductsForProductFamily completed for family '{ProductFamilyHandle}': {Count} plan(s) (correlation {CorrelationId}).",
            _settings.ProductFamilyHandle, plans.Count, correlationId);

        return plans;
    }

    private async Task<IReadOnlyList<ProductResponse>> FetchPageAsync(
        string familyReference, int page, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyReference,
                    Page = page,
                    PerPage = PerPage,
                },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            if (ex.Error.TryGetString(out _))
            {
                // The typed 404 arm: the configured family does not exist on this site —
                // a server-side configuration fault, not a caller error.
                _logger.LogWarning(ex,
                    "Maxio ListProductsForProductFamily returned 404 for product family '{ProductFamilyHandle}' (correlation {CorrelationId}). Check Maxio:ProductFamilyHandle.",
                    _settings.ProductFamilyHandle, correlationId);
                throw new MaxioBillingException(500,
                    "The subscription catalog could not be loaded: the configured product family was not found on the billing site (Maxio:ProductFamilyHandle).");
            }

            _logger.LogError(ex,
                "Maxio ListProductsForProductFamily failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The subscription catalog could not be loaded from the billing provider.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex,
                "Maxio ListProductsForProductFamily returned a body that could not be deserialized: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);
            throw new MaxioBillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw MaxioErrorTranslator.FromTimeout(ex, "The billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            throw MaxioErrorTranslator.FromConnection(ex, "The billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }
}