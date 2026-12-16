using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling.Endpoints;

public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePlanEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing) => await HandleAsync(request, billing))
            .Produces<PlanDto>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var plan = await billing.CreatePlanAsync(username, request, cancellationToken);
        return Results.Created($"api/plans/{plan.Id}", plan);
    }
}
