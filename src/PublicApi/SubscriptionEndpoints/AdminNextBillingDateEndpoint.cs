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
/// Staff set the date a subscriber is next billed.
/// </summary>
public class AdminNextBillingDateEndpoint : IEndpoint<IResult, NextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService service) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(NextBillingDateRequest request, MaxioBillingService service)
    {
        var raw = request.Date ?? request.NextBillingDate;
        if (string.IsNullOrWhiteSpace(raw)
            || !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return Results.BadRequest(new { error = "date must be an ISO-8601 date." });
        }

        var date = new DateTimeOffset(parsed.UtcDateTime.Date, TimeSpan.Zero);

        try
        {
            return Results.Ok(await service.SetNextBillingDateAsync(request.SubscriptionId, date));
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}
