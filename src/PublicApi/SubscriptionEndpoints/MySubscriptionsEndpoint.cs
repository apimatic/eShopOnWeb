using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the authenticated shopper's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var request = new MySubscriptionsRequest { UserName = SubscriptionResults.UserName(user) };
                return await HandleAsync(request, service, http.RequestAborted);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service, System.Threading.CancellationToken ct) =>
        SubscriptionResults.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.UserName)) return Results.Unauthorized();
            var subs = await service.ListMySubscriptionsAsync(request.UserName, ct);
            return Results.Ok(new MySubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs.ToList() });
        });
}
