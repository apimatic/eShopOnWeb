using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class CreateSubscriptionEndpoint : BillingEndpoint<SubscribeRequest>, IEndpoint<IResult, SubscribeRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public CreateSubscriptionEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (SubscribeRequest request, ClaimsPrincipal user) => await HandleAsync(request, user))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(SubscribeRequest request, ClaimsPrincipal user)
    {
        if (request is null)
        {
            throw new MaxioBillingException(400, "A request body with a plan handle is required.");
        }

        var username = RequireUsername(user);
        var subscription = await _billing.SubscribeAsync(username, request.ResolvePlanHandle());
        return Results.Created($"/api/subscriptions/{subscription.Id}", subscription);
    }
}
