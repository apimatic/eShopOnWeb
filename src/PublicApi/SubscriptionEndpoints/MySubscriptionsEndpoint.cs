using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(user, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ClaimsPrincipal user, IMaxioSubscriptionService service) =>
        HandleAsync(user, service, CancellationToken.None);

    private async Task<IResult> HandleAsync(ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct)
    {
        var userName = SubscriptionEndpointHelpers.UserName(user);
        if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
        var response = new MySubscriptionsResponse(System.Guid.NewGuid());
        try
        {
            response.Subscriptions = (await service.ListMySubscriptionsAsync(userName, ct)).ToList();
            return Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointHelpers.Failure(ex);
        }
    }
}
