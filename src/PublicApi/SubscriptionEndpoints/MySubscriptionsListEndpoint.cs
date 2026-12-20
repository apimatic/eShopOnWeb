using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists Maxio subscriptions belonging to the authenticated user.</summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ISubscriptionService, IHttpContextAccessor>
{
    private readonly ILogger<MySubscriptionsListEndpoint> _logger;

    public MySubscriptionsListEndpoint(ILogger<MySubscriptionsListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, IHttpContextAccessor accessor) =>
            {
                return await HandleAsync(subscriptionService, accessor);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists my subscriptions",
                Description = "Reads the authenticated user's subscriptions from Maxio.",
                Tags = ["SubscriptionEndpoints"]
            });
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, IHttpContextAccessor accessor)
    {
        var context = accessor.HttpContext;
        var userName = context is null ? null : SubscriptionIdentity.GetUserName(context.User);
        if (userName is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var response = new ListMySubscriptionsResponse();
            var subscriptions = await service.ListMySubscriptionsAsync(userName, context!.RequestAborted);
            response.Subscriptions.AddRange(subscriptions);
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio subscription list request failed.");
            return Results.Json(
                new { Message = "The billing provider could not complete the request." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
