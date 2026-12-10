using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string? from, string? to, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, false, ct => studio.ListClasses(from, to, ct)))
            .Produces<ClassListResult>()
            .WithTags("StudioEndpoints");
    }
}

public class ListStudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int? sessionTypeId, string? from, string? to, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, false, ct => studio.ListSlots(sessionTypeId, from, to, ct)))
            .Produces<SlotListResult>()
            .WithTags("StudioEndpoints");
    }
}

public class BookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClassBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, true, ct => studio.BookClass(user.Identity?.Name, request, ct)))
            .Produces<ClassBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

public class BookStudioAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (AppointmentBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, true, ct => studio.BookAppointment(user.Identity?.Name, request, ct)))
            .Produces<AppointmentBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

public class CancelStudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, true, ct => studio.CancelClassBooking(user.Identity?.Name, bookingId, ct)))
            .WithTags("StudioEndpoints");
    }
}

public class CancelStudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, true, ct => studio.CancelAppointmentBooking(user.Identity?.Name, bookingId, ct)))
            .WithTags("StudioEndpoints");
    }
}

public class ListStudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, false, ct => studio.ListTrainers(ct)))
            .Produces<TrainerListResult>()
            .WithTags("StudioEndpoints");
    }
}

public class AdminBookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (AdminClassBookingRequest request, HttpContext http, StudioService studio) =>
                StudioHttp.Execute(http, true, ct => studio.AdminBookClass(request, ct)))
            .Produces<ClassBookingResult>()
            .WithTags("StudioEndpoints");
    }
}
