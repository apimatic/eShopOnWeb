using System.Security.Claims;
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
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, MaxioSubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionRequest { UserName = SubscriptionResults.UserName(user), Ct = http.RequestAborted }, service);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service) =>
        SubscriptionResults.Handle(async () =>
        {
            var plans = await service.ListPlansAsync(request.Ct);
            return Results.Ok(new SubscriptionPlansResponse(request.CorrelationId())
            {
                Plans = plans.Plans,
                IsComplete = plans.IsComplete,
                NextPage = plans.NextPage
            });
        });
}
