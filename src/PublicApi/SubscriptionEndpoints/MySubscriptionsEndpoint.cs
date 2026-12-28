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

public class MySubscriptionsRequest : BaseRequest
{
    public string? UserName { get; init; }
}

/// <summary>Lists the caller's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
                await Handle(new MySubscriptionsRequest { UserName = SubscriptionEndpointSupport.CallerName(user) }, service, http.RequestAborted))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service) =>
        Handle(request, service, CancellationToken.None);

    private async Task<IResult> Handle(MySubscriptionsRequest request, ISubscriptionService service, CancellationToken ct)
    {
        if (request.UserName is null) return Results.Unauthorized();
        try
        {
            var list = await service.GetMySubscriptionsAsync(request.UserName, ct);
            return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = list.Subscriptions, Truncated = list.Truncated });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
