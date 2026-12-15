using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class AdminCreatePlanEndpoint : BillingEndpoint<CreatePlanRequest>, IEndpoint<IResult, CreatePlanRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public AdminCreatePlanEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(
                    Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (CreatePlanRequest request, ClaimsPrincipal user) => await HandleAsync(request, user))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(CreatePlanRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(CreatePlanRequest request, ClaimsPrincipal user)
    {
        if (request is null)
        {
            throw new MaxioBillingException(400, "A request body with a plan name, monthly price and brand is required.");
        }

        var plan = await _billing.CreatePlanAsync(request);
        return Results.Created($"/api/plans/{plan.Id}", plan);
    }
}
