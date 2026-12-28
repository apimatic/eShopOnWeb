using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (HttpContext context, MaxioSubscriptionBillingService billing) => await HandleAsync(context, billing))
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, MaxioSubscriptionBillingService billing)
    {
        try
        {
            return Results.Ok(await billing.GetPlansAsync(context));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(context, exception);
        }
    }
}

internal static class SubscriptionEndpointResults
{
    public static IResult Problem(HttpContext context, SubscriptionBillingException exception) => Results.Problem(
        statusCode: exception.StatusCode,
        title: exception.Code,
        detail: exception.Message,
        extensions: new Dictionary<string, object?>
        {
            ["code"] = exception.Code,
            ["traceId"] = context.TraceIdentifier
        });
}
