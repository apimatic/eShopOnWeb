using System.Security.Claims;
using System.Threading;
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
/// Staff: sets the date a subscriber is next billed
/// </summary>
public record NextBillingDateRequest(int Id, string? Date, CancellationToken Ct);

public class NextBillingDateEndpoint : IEndpoint<IResult, NextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateBody body, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new NextBillingDateRequest(subscriptionId, body.Date, ct), svc);
            })
            .Produces<NextBillingDateDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(NextBillingDateRequest r, MaxioBillingService svc)
    {
        return Results.Ok(await svc.SetNextBillingDateAsync(r.Id, r.Date, r.Ct));
    }
}
