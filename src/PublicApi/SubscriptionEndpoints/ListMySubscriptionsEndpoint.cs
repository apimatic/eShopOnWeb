using System.Threading;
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
/// Lists the authenticated shopper's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, string, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service) =>
            {
                return await HandleAsync(http.User.Identity?.Name ?? string.Empty, service, http.RequestAborted);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(string userName, ISubscriptionService service)
        => HandleAsync(userName, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(string userName, ISubscriptionService service, CancellationToken ct)
    {
        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(userName, ct));
        return Results.Ok(response);
    }
}
