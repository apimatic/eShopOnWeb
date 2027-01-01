using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer (the configured Maxio product family)
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new ListPlansRequest { Cancellation = http.RequestAborted }, service);
            })
            .Produces<ListPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var catalog = await service.ListPlansAsync(request.Cancellation);
            return Results.Ok(new ListPlansResponse(request.CorrelationId())
            {
                Plans = catalog.Plans,
                Truncated = catalog.Truncated,
            });
        });
}
