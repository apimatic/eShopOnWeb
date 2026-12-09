using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day between two dates,
/// whether or not a trainer is free then
/// </summary>
public class ListSlotsEndpoint : IEndpoint<IResult, StudioListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                if (sessionTypeId is null) return Results.BadRequest(new ErrorDetails { StatusCode = 400, Message = "sessionTypeId is required." });
                if (from is null || to is null) return Results.BadRequest(new ErrorDetails { StatusCode = 400, Message = "from and to are required." });

                return await HandleAsync(new StudioListRequest
                {
                    UserName = user.Identity?.Name ?? string.Empty,
                    SessionTypeId = sessionTypeId.Value,
                    From = from,
                    To = to,
                    Cancel = ct,
                }, studio);
            })
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListRequest request, StudioService studio)
    {
        var response = await studio.ListSlotsAsync(request.SessionTypeId, request.From!.Value, request.To!.Value, request.Cancel);
        return Results.Ok(response);
    }
}
