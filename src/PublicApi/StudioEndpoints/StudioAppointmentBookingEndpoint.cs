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

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingEndpoint.Request, StudioService>
{
    public class Body
    {
        public int SessionTypeId { get; set; }
        public DateTimeOffset? StartTime { get; set; }
        /// <summary>The details the studio asks of every new client; needed with the first booking only.</summary>
        public NewClientDetails? Client { get; set; }
    }

    public record Request(string Identity, Body Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Body body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var identity = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity)) return Results.Unauthorized();
                if (body is null || body.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
                if (body.StartTime is null) throw new StudioException(400, "startTime is required (ISO-8601 with its UTC offset).");
                return await HandleAsync(new Request(identity, body, ct), service);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.BookAppointmentAsync(request.Identity, request.Body.SessionTypeId, request.Body.StartTime!.Value, request.Body.Client, request.Ct));
}
