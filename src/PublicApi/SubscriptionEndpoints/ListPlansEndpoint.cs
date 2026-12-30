using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans (Maxio products in the configured family) a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint<IResult, ListPlansRequest, SubscriptionEndpointSupport>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionEndpointSupport support) => await HandleAsync(new ListPlansRequest(), support))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ListPlansRequest request, SubscriptionEndpointSupport support) =>
        support.RunPublicAsync(request.CorrelationId(), "list plans", async () =>
        {
            var result = await support.Service.GetPlansAsync(support.RequestAborted);
            return Results.Ok(new ListPlansResponse(request.CorrelationId()) { Plans = result.Plans, Truncated = result.Truncated });
        });
}
