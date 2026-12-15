using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class RestartSubscriptionEndpoint : BillingEndpoint<SubscriptionIdRequest>, IEndpoint<IResult, SubscriptionIdRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public RestartSubscriptionEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, ClaimsPrincipal user) =>
                    await HandleAsync(new SubscriptionIdRequest { SubscriptionId = subscriptionId }, user))
            .Produces<SubscriptionDto>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(SubscriptionIdRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(SubscriptionIdRequest request, ClaimsPrincipal user)
    {
        var username = RequireUsername(user);
        var subscription = await _billing.RestartAsync(username, request.SubscriptionId);
        return Results.Ok(subscription);
    }
}
