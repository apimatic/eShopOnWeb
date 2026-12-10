using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>List the classes shoppers can attend (default: today and the next 7 days).</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioEndpointHelper.Run(http, ct => studio.ListClassesAsync(http.User.Identity?.Name, from, to, ct)))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List the times a session of a type can start on each day of a range.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioEndpointHelper.Run(http, ct => studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, BookClassBody body) =>
                StudioEndpointHelper.Run(http, ct => studio.BookClassAsync(http.User.Identity?.Name, body, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, BookAppointmentBody body) =>
                StudioEndpointHelper.Run(http, ct => studio.BookAppointmentAsync(http.User.Identity?.Name, body, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, Guid bookingId) =>
                StudioEndpointHelper.Run(http, ct => studio.CancelClassBookingAsync(http.User.Identity?.Name, bookingId, ct)))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the caller's own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, Guid bookingId) =>
                StudioEndpointHelper.Run(http, ct => studio.CancelAppointmentBookingAsync(http.User.Identity?.Name, bookingId, ct)))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioEndpointHelper.Run(http, ct => studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, AdminBookClassBody body) =>
                StudioEndpointHelper.Run(http, ct => studio.AdminBookClassAsync(body, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
