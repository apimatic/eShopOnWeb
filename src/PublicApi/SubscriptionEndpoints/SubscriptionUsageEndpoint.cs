using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shows the signed-in shopper's metered usage on a single day.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, GetSubscriptionUsageRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, MaxioBillingService billing) =>
            {
                return await HandleAsync(new GetSubscriptionUsageRequest(subscriptionId, date), billing);
            })
            .Produces<GetSubscriptionUsageResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetSubscriptionUsageRequest request, MaxioBillingService billing)
    {
        var usage = await billing.GetUsageAsync(
            request.SubscriptionId, request.Date, billing.RequestAborted);
        return Results.Ok(new GetSubscriptionUsageResponse(request.CorrelationId())
        {
            Usage = usage
        });
    }
}

public class GetSubscriptionUsageRequest : BaseRequest
{
    public GetSubscriptionUsageRequest(int subscriptionId, string? date)
    {
        SubscriptionId = subscriptionId;
        Date = date ?? string.Empty;
    }

    public int SubscriptionId { get; set; }
    public string Date { get; set; }
}

public class GetSubscriptionUsageResponse : BaseResponse
{
    public GetSubscriptionUsageResponse(Guid correlationId) : base(correlationId)
    {
    }

    public GetSubscriptionUsageResponse()
    {
    }

    public UsageDayDto Usage { get; set; }
}
