using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class SwitchPlanEndpoint : BillingEndpoint<SwitchPlanRequest>, IEndpoint<IResult, SwitchPlanRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public SwitchPlanEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user) =>
                {
                    request.SubscriptionId = subscriptionId;
                    return await HandleAsync(request, user);
                })
            .Produces<SubscriptionDto>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(SwitchPlanRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(SwitchPlanRequest request, ClaimsPrincipal user)
    {
        if (request is null)
        {
            throw new MaxioBillingException(400, "A request body with a plan handle is required.");
        }

        var username = RequireUsername(user);
        var subscription = await _billing.SwitchPlanAsync(
            username,
            request.SubscriptionId,
            request.ResolvePlanHandle());
        return Results.Ok(subscription);
    }
}
