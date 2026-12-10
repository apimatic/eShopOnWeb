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
/// Staff: adds a plan
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBilling b) =>
            {
                return await HandleAsync(request, b);
            })
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBilling b) =>
        b.RunAsync(async () =>
        {
            var result = await b.CreatePlanAsync(request);
            return Results.Created("api/admin/plans", result);
        });
}
