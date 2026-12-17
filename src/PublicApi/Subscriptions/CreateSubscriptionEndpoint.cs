using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpoint.CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, CreateSubscriptionRequest request, IMaxioSubscriptionService service) =>
            {
                request.UserId = SubscriptionIdentity.GetUserId(user);
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService service)
    {
        var subscription = await service.SubscribeAsync(
            request.UserId,
            request.ProductHandle,
            System.Threading.CancellationToken.None);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = subscription
        };
        return Results.Ok(response);
    }

    public class CreateSubscriptionRequest : BaseRequest
    {
        public string ProductHandle { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonIgnore]
        public string UserId { get; set; } = string.Empty;
    }
}
