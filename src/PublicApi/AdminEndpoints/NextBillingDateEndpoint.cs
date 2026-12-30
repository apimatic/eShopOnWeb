using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminEndpoints;

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

/// <summary>
/// Sets the date a subscriber is next billed (staff only)
/// </summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    if (!DateOnly.TryParseExact(request?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return BillingEndpointHelpers.Refuse(400, "date is required, as YYYY-MM-DD.");
                    var set = await billing.SetNextBillingDateAsync(subscriptionId, date, ct);
                    return Results.Ok(new { subscriptionId, nextBillingDate = set.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
                });
            })
            .WithTags("AdminEndpoints");
    }
}
