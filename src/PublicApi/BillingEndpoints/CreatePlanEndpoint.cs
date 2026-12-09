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

/// <summary>Staff: adds a plan with a name, monthly price and brand.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingResults.Scheme)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                await BillingResults.Run(async () =>
                {
                    var plan = await billing.CreatePlanAsync(request ?? new CreatePlanRequest(null, null, null), ct);
                    return Results.Created($"api/plans", plan);
                }))
           .WithTags("BillingEndpoints");
    }
}
