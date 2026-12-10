using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminSubscriptionEndpoints;

public class NextBillingDateRequest
{
    /// <summary>The date (YYYY-MM-DD) the subscriber is next billed.</summary>
    public string? Date { get; set; }

    /// <summary>Alias of <see cref="Date"/>.</summary>
    [JsonPropertyName("nextBillingDate")]
    public string? NextBillingDate { get; set; }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
            {
                var date = request.Date ?? request.NextBillingDate;
                return Results.Ok(await billing.BoundedAsync(t => billing.SetNextBillingDateAsync(subscriptionId, date, t), ct));
            })
            .Produces<NextBillingDateDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }
}
