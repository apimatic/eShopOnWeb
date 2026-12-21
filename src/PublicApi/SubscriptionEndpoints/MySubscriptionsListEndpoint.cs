using System.Linq;
using System.Security.Claims;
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

/// <summary>
/// Lists the authenticated shopper's subscriptions as reported by Maxio.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal principal, ISubscriptionService subscriptionService,
                CancellationToken cancellationToken) =>
            {
                var request = new ListMySubscriptionsRequest
                {
                    UserName = principal.Identity?.Name ?? string.Empty,
                    CancellationToken = cancellationToken
                };
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List my subscriptions",
                Description = "Lists Maxio subscriptions belonging to the authenticated eShopOnWeb user.",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionService subscriptionService)
    {
        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(request.UserName, request.CancellationToken);
        var response = new ListMySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
