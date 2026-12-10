using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A shopper books a place in a class. Answers 201 with the same body when the request is repeated.</summary>
public class BookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (BookClassRequest request,
                    ClaimsPrincipal user, StudioService studio) =>
                {
                    var name = StudioCall.UserName(user);
                    return StudioCall.Write(StatusCodes.Status201Created,
                        ct => studio.BookClass(name, request.ClassId, request.Client, request.CorrelationId(), ct));
                })
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session. Answers 201 with the same body when repeated.</summary>
public class BookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (BookAppointmentRequest request,
                    ClaimsPrincipal user, StudioService studio) =>
                {
                    var name = StudioCall.UserName(user);
                    return StudioCall.Write(StatusCodes.Status201Created, ct => studio.BookAppointment(name, request, ct));
                })
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class CancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string bookingId,
                    ClaimsPrincipal user, StudioService studio) =>
                {
                    var name = StudioCall.UserName(user);
                    return StudioCall.Write(StatusCodes.Status200OK,
                        ct => studio.CancelClassBooking(name, bookingId, Guid.NewGuid(), ct));
                })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string bookingId,
                    ClaimsPrincipal user, StudioService studio) =>
                {
                    var name = StudioCall.UserName(user);
                    return StudioCall.Write(StatusCodes.Status200OK,
                        ct => studio.CancelAppointmentBooking(name, bookingId, Guid.NewGuid(), ct));
                })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class AdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (AdminBookClassRequest request,
                    StudioService studio) =>
                    StudioCall.Write(StatusCodes.Status201Created,
                        ct => studio.AdminBookClass(request.Shopper, request.ClassId, request.CorrelationId(), ct)))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
