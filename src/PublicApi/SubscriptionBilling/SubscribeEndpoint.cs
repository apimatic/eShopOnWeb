using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<SubscribeEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", (SubscribeRequest request, MaxioSubscriptionService service) =>
                HandleAsync(request, service))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionDto>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult(Results.Unauthorized());
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
        {
            return Task.FromResult(Results.BadRequest(new { message = "Provide a valid plan handle." }));
        }

        return SubscriptionEndpointResults.RunAsync(
            () => service.SubscribeAsync(userId, request.PlanHandle, context.RequestAborted),
            context,
            _logger,
            "CreateSubscription",
            context.RequestAborted);
    }
}
