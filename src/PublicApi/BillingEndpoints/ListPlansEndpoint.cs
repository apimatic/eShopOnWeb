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
/// Lists the plans a shopper can subscribe to
/// </summary>
public class ListPlansEndpoint : IEndpoint<IResult, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, MaxioBillingService billing) =>
            {
                return await HandleAsync(http, billing);
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext http, MaxioBillingService billing)
    {
        var (plans, complete) = await billing.BoundedAsync(ct => billing.ListPlansAsync(ct), http.RequestAborted);
        return Results.Ok(new ListPlansResponse { Plans = plans, Complete = complete });
    }
}
