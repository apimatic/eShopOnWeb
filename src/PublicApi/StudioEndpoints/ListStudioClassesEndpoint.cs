using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the classes a shopper can attend for a range of days (default: today and the next 7 days)
/// </summary>
public class ListStudioClassesEndpoint : IEndpoint<IResult, ListStudioClassesRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new ListStudioClassesRequest { From = from, To = to };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioClassesRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            var result = await services.Catalog.ListClassesAsync(request.From, request.To, ct);
            var response = new ListStudioClassesResponse(request.CorrelationId())
            {
                From = result.From.ToString("yyyy-MM-dd"),
                To = result.To.ToString("yyyy-MM-dd"),
                Truncated = result.Truncated,
            };
            response.Classes.AddRange(result.Classes);
            return Results.Ok(response);
        });
    }
}
