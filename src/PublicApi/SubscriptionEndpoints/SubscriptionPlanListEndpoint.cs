using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans available for subscription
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

        var productFamilyHandle = _maxioOptions.Value.EnsureProductFamilyConfigured();

        var productFamily = await maxioClient.FindProductFamilyByHandleAsync(productFamilyHandle);
        if (productFamily == null)
        {
            throw new MaxioConfigurationException(
                $"The Maxio product family '{productFamilyHandle}' configured in '{MaxioOptions.SectionName}:ProductFamilyHandle' does not exist on the Maxio site.");
        }

        var products = await maxioClient.ListProductsForFamilyAsync(productFamily.Id);

        foreach (var product in products
                     .Where(product => product.ArchivedAt == null)
                     .OrderBy(product => product.PriceInCents))
        {
            response.SubscriptionPlans.Add(new SubscriptionPlanDto
            {
                Handle = product.Handle ?? string.Empty,
                Name = product.Name ?? string.Empty,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit,
                Taxable = product.Taxable,
            });
        }

        return Results.Ok(response);
    }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse()
    {
    }

    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<SubscriptionPlanDto> SubscriptionPlans { get; } = new();
}