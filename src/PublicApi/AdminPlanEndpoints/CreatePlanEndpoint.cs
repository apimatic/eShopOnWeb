using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Creates a plan in the shop's catalog and in Maxio.
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePlanEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request) => await HandleAsync(request))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request)
    {
        try
        {
            var idempotencyKey = BillingHttp.IdempotencyKey(_httpContextAccessor);
            var plan = await _billing.CreatePlanAsync(
                request,
                idempotencyKey,
                BillingHttp.RequestAborted(_httpContextAccessor));

            return Results.Created($"api/plans/{plan.Id}", plan);
        }
        catch (BillingException exception)
        {
            return BillingHttp.Problem(exception);
        }
    }
}
