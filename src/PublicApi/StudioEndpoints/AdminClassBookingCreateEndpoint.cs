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

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop username.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

/// <summary>Front-desk: place a shopper in any class in the timetable.</summary>
public class AdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassForShopper(request.Shopper, request.ClassId, ct)))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }
}
