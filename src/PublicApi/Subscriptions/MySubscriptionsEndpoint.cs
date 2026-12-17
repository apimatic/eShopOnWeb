using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpoint.MySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionService service) =>
            {
                return await HandleAsync(new MySubscriptionsRequest
                {
                    UserId = SubscriptionIdentity.GetUserId(user)
                }, service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, IMaxioSubscriptionService service)
    {
        var result = await service.GetMySubscriptionsAsync(request.UserId, System.Threading.CancellationToken.None);
        var response = new MySubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = result.Subscriptions.ToList(),
            Truncated = result.Truncated
        };
        return Results.Ok(response);
    }

    public class MySubscriptionsRequest : BaseRequest
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string UserId { get; set; } = string.Empty;
    }
}
