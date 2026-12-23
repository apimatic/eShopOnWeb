using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionBillingService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscriptionBillingService billingService, CancellationToken cancellationToken) => HandleAsync(billingService, cancellationToken))
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billingService, CancellationToken cancellationToken)
    {
        try
        {
            var response = await billingService.GetPlansAsync(cancellationToken);
            return Results.Json(response, statusCode: response.IsComplete ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent);
        }
        catch (MaxioBillingException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, detail: ex.PublicMessage);
        }
    }
}
