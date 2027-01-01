using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(UserManager<ApplicationUser> userManager, IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeRequest request, MaxioSubscriptionService service) =>
                await HandleAsync(request, service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.BadRequest(new { error = "productHandle is required." });

        var context = _httpContextAccessor.HttpContext;
        var user = await _userManager.FindByNameAsync(context?.User.Identity?.Name ?? string.Empty);
        if (user is null)
            return Results.Unauthorized();

        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;
        var subscription = await service.SubscribeAsync(user, request.ProductHandle, cancellationToken);
        return Results.Ok(subscription);
    }
}

public sealed class SubscribeRequest
{
    public string ProductHandle { get; set; } = string.Empty;
}

