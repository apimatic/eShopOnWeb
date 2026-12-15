using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Returns the metered usage on one day for one of the signed-in shopper's subscriptions.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, UsageRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, MaxioBillingService service) =>
                await HandleAsync(new UsageRequest { SubscriptionId = subscriptionId, Date = date }, service))
            .Produces<UsageDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UsageRequest request, MaxioBillingService service)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            return Results.BadRequest(new { error = "date must be provided as YYYY-MM-DD." });
        }

        try
        {
            return Results.Ok(await service.GetUsageAsync(request.SubscriptionId, date));
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}
