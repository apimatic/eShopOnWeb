using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shows the signed-in shopper's Maxio subscriptions.</summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor accessor) => _accessor = accessor;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service) =>
            {
                return await HandleAsync(new MySubscriptionsRequest(), service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service)
    {
        var response = new MySubscriptionsResponse(request.CorrelationId());
        var context = _accessor.HttpContext!;
        var userKey = SubscriptionEndpointSupport.UserKey(context.User);
        if (userKey is null)
            return Results.Unauthorized();

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(userKey, context.RequestAborted);
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionEndpointSupport.ToDto));
            return Results.Ok(response);
        }
        catch (SubscriptionGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
