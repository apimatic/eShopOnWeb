using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: adds a plan with name, monthly price and brand
/// </summary>
public record CreatePlanRequest(CreatePlanBody Body, CancellationToken Ct);

public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanBody body, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new CreatePlanRequest(body, ct), svc);
            })
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest r, MaxioBillingService svc)
    {
        return Results.Created("api/plans", await svc.CreatePlanAsync(r.Body, r.Ct));
    }
}
