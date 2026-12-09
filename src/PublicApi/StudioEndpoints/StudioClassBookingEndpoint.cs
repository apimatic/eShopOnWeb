using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingEndpoint.Request, StudioService>
{
    public class Body
    {
        public int ClassId { get; set; }
        /// <summary>The details the studio asks of every new client; needed with the first booking only.</summary>
        public NewClientDetails? Client { get; set; }
    }

    public record Request(string Identity, Body Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Body body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var identity = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity)) return Results.Unauthorized();
                if (body is null || body.ClassId <= 0) throw new StudioException(400, "classId is required.");
                return await HandleAsync(new Request(identity, body, ct), service);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.BookClassAsync(request.Identity, request.Body.ClassId, request.Body.Client, request.Ct));
}
