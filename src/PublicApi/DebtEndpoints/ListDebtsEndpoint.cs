using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Lists every debt Spinwheel holds for the linked shopper (feature 1). Reads the
/// held profile with GET /v1/users, which avoids the once-per-day debt-profile pull.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, CancellationToken cancellationToken) => await HandleAsync(context))
            .Produces<ListDebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var links = context.RequestServices.GetRequiredService<ISpinwheelUserLinkStore>();
        if (!DebtEndpointHelpers.TryResolveLinkedUser(context, links, out _, out var spinwheelUserId, out var error))
        {
            return error!;
        }

        var client = context.RequestServices.GetRequiredService<ISpinwheelClient>();
        var result = await client.GetDebtsAsync(spinwheelUserId, context.RequestAborted);
        if (!result.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(result.UpstreamStatusCode, result.Reason);
        }

        var response = new ListDebtsResponse
        {
            Debts = result.Value!.Select(DebtDto.From).ToList()
        };
        return Results.Ok(response);
    }
}
