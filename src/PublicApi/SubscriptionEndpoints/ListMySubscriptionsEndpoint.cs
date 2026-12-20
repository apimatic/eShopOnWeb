using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscriptions belonging to the authenticated shopper.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
                await HandleAsync(user, subscriptionService))
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists the current shopper's subscriptions",
                Description = "Resolves the Maxio customer by reference and returns their subscriptions.",
                OperationId = "subscriptions.listMine",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService)
    {
        var customerReference = SubscriptionIdentity.CustomerReferenceFrom(user);
        if (customerReference is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(customerReference, CancellationToken.None);
        return Results.Ok(new ListMySubscriptionsResponse
        {
            Subscriptions = subscriptions.ToList(),
            CustomerReference = customerReference
        });
    }
}
