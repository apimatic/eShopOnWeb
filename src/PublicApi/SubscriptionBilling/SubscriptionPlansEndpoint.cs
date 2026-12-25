using System;
using System.Security.Claims;
using System.Threading;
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

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<SubscriptionPlansEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", (MaxioSubscriptionService service) => HandleAsync(service))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        if (string.IsNullOrWhiteSpace(context.User.FindFirstValue(ClaimTypes.NameIdentifier)))
        {
            return Task.FromResult(Results.Unauthorized());
        }

        var page = 1;
        if (context.Request.Query.TryGetValue("page", out var requestedPage)
            && (!int.TryParse(requestedPage, out page) || page < 1))
        {
            return Task.FromResult(Results.BadRequest(new { message = "Page must be a positive number." }));
        }

        return SubscriptionEndpointResults.RunAsync(
            () => service.GetPlansAsync(page, context.RequestAborted),
            context,
            _logger,
            "ListSubscriptionPlans",
            context.RequestAborted);
    }
}
