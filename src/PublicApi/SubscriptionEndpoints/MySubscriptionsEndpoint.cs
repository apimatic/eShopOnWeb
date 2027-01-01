using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, Maxio.MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (ClaimsPrincipal principal,
                    Maxio.MaxioSubscriptionService subscriptions,
                    CancellationToken cancellationToken) =>
                {
                    var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        return Results.Unauthorized();
                    }

                    try
                    {
                        return await HandleAsync(new MySubscriptionsRequest(userId, cancellationToken), subscriptions);
                    }
                    catch (Maxio.MaxioBillingException)
                    {
                        return Results.Problem("The billing service could not retrieve your subscriptions.", statusCode: StatusCodes.Status502BadGateway);
                    }
                })
            .Produces<System.Collections.Generic.IReadOnlyList<Maxio.MySubscriptionDto>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        Maxio.MaxioSubscriptionService subscriptions)
    {
        try
        {
            var items = await subscriptions.GetMySubscriptionsAsync(request.UserId, request.CancellationToken);
            return Results.Ok(items);
        }
        catch (Maxio.MaxioBillingException)
        {
            return Results.Problem("The billing service could not retrieve your subscriptions.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public sealed record MySubscriptionsRequest(string UserId, CancellationToken CancellationToken);
