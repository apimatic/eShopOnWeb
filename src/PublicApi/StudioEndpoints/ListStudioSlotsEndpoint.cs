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
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free
/// </summary>
public class ListStudioSlotsEndpoint : IEndpoint<IResult, ListStudioSlotsRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? sessionTypeId, string? from, string? to, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new ListStudioSlotsRequest { SessionTypeId = sessionTypeId, From = from, To = to };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioSlotsRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            var result = await services.Catalog.ListSlotsAsync(request.SessionTypeId, request.From, request.To, ct);
            var response = new ListStudioSlotsResponse(request.CorrelationId()) { SessionTypeId = result.SessionTypeId };
            response.Slots.AddRange(result.Slots);
            return Results.Ok(response);
        });
    }
}
