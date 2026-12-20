using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the authenticated user's subscriptions as recorded in Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                var userName = context.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(
                    new MySubscriptionListRequest { UserName = userName, CancellationToken = cancellationToken },
                    subscriptionService);
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute(
                "Lists my subscriptions",
                "Reads the current user's subscriptions from Maxio"));
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request, ISubscriptionService subscriptionService)
    {
        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(request.UserName!, request.CancellationToken);
        var response = new MySubscriptionListResponse(request.CorrelationId());
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
