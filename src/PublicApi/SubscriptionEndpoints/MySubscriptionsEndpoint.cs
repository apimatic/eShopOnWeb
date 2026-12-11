using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
            {
                var userName = http.User.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrEmpty(userName))
                    return Results.Unauthorized();
                return await HandleAsync(service, userName, http.RequestAborted);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) =>
        HandleAsync(service, string.Empty, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, string userName, CancellationToken ct)
    {
        var response = new ListMySubscriptionsResponse(Guid.NewGuid());
        var subs = await service.ListMySubscriptionsAsync(userName, ct);
        response.Subscriptions.AddRange(subs.Select(SubscriptionDto.From));
        return Results.Ok(response);
    }
}
