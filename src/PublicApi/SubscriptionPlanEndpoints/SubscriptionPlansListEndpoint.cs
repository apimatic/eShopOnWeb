using System.Linq;
using System.Security.Claims;
using System.Threading;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// Lists the subscription plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ISubscriptionService, IHttpContextAccessor>
{
    private readonly ILogger<SubscriptionPlansListEndpoint> _logger;

    public SubscriptionPlansListEndpoint(ILogger<SubscriptionPlansListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, IHttpContextAccessor accessor) =>
            {
                return await HandleAsync(subscriptionService, accessor);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists available subscription plans",
                Description = "Reads plans from the configured Maxio product family.",
                Tags = ["SubscriptionEndpoints"]
            });
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, IHttpContextAccessor accessor)
    {
        var context = accessor.HttpContext;
        if (context is null || SubscriptionIdentity.GetUserName(context.User) is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var response = new ListSubscriptionPlansResponse();
            var plans = await service.ListPlansAsync(context.RequestAborted);
            response.Plans.AddRange(plans);
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio plan request failed.");
            return Results.Json(
                new { Message = "The billing provider could not complete the request." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
