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
public class ListPlansEndpoint : IEndpoint<IResult, MaxioBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBilling b) =>
            {
                return await HandleAsync(b);
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioBilling b) =>
        b.RunAsync(async () =>
        {
            var result = await b.ListPlansAsync();
            return Results.Ok(result);
        });
}
