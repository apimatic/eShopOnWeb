using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SetNextBillingDateRequest : BaseRequest
{
    /// <summary>The date, as YYYY-MM-DD.</summary>
    public string? Date { get; set; }
}

/// <summary>
/// Sets the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return MaxioEndpointSupport.Fail(400, "The date is required, as YYYY-MM-DD.");
                    return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, day, ct));
                }))
            .Produces<NextBillingDateDto>()
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
