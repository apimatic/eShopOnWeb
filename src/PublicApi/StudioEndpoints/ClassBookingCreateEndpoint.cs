using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

/// <summary>Books the signed-in shopper into a class (creating their studio client on the first booking).</summary>
public class ClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClass(StudioIdentity.Username(user), request.ClassId, request, ct)))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }
}
