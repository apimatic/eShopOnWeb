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
/// Subscribes the signed-in shopper to a plan published in Maxio. The caller's identity
/// comes only from the JWT; no user id is accepted from the request body.
/// </summary>
public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;

    public SubscribeEndpoint(IHttpContextAccessor accessor) => _accessor = accessor;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ISubscriptionService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        var response = new SubscribeResponse(request.CorrelationId());
        var context = _accessor.HttpContext!;
        var userKey = SubscriptionEndpointSupport.UserKey(context.User);
        if (userKey is null)
            return Results.Unauthorized();

        try
        {
            var details = await service.SubscribeAsync(userKey, request.PlanHandle, context.RequestAborted);
            response.Subscription = SubscriptionEndpointSupport.ToDto(details);
            return Results.Created("api/my-subscriptions", response);
        }
        catch (SubscriptionGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
