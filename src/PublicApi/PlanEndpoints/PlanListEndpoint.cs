using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// List the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billing, cancellationToken);
            })
            .Produces<ListPlansResponse>()
            .WithTags("PlanEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioBillingService billing) =>
        HandleAsync(billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(MaxioBillingService billing, CancellationToken cancellationToken)
    {
        try
        {
            var (plans, truncated) = await billing.ListPlansAsync(cancellationToken);
            var response = new ListPlansResponse
            {
                Plans = plans,
                Truncated = truncated
            };
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}
