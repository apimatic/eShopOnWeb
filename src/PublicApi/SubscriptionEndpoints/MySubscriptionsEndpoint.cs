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

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = System.Array.Empty<SubscriptionDto>();
}

/// <summary>
/// Lists the caller's subscriptions (identity comes from the JWT)
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService service, HttpContext http) =>
            {
                var userName = http.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                var subs = await service.ListMySubscriptionsAsync(userName, http.RequestAborted);
                return Results.Ok(new ListMySubscriptionsResponse(System.Guid.Empty) { Subscriptions = subs });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(IMaxioSubscriptionService service) => Task.FromResult(Results.Ok());
}
