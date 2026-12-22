using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available for purchase (the products in the
/// configured Maxio product family).
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, IMaxioClient>
{
    private readonly IOptions<MaxioOptions> _maxioOptions;

    public SubscriptionPlanListEndpoint(IOptions<MaxioOptions> maxioOptions)
    {
        _maxioOptions = maxioOptions;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioClient maxioClient) =>
            {
                return await HandleAsync(maxioClient);
            })
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioClient maxioClient)
    {
        var response = new ListSubscriptionPlansResponse();

        var productFamily = await maxioClient.FindProductFamilyByHandleAsync(GetProductFamilyHandle());
        if (productFamily is null)
        {
            throw new MaxioConfigurationException(
                $"Product family '{_maxioOptions.Value.ProductFamilyHandle}' was not found on the configured Maxio site.");
        }

        var products = await maxioClient.ListProductsAsync(productFamily.Id);

        // Only recurring plans are subscribable here: metered components (no billing interval)
        // are usage-based add-ons, and archived products can no longer be subscribed to.
        response.SubscriptionPlans.AddRange(
            products
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.IntervalUnit))
                .OrderBy(p => p.PriceInCents)
                .Select(MaxioSubscriptionMapper.MapPlan));

        return Results.Ok(response);
    }

    private string GetProductFamilyHandle()
    {
        var handle = _maxioOptions.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new MaxioNotConfiguredException(
                $"Maxio configuration is incomplete: '{MaxioOptions.SectionName}:ProductFamilyHandle' is not set.");
        }

        return handle;
    }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new();
}