using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes a shopper can attend (today and the next 7 days unless a range is given).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioCatalogService catalog, string? from, string? to) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var list = await catalog.ListClassesAsync(
                        StudioEndpointSupport.ParseDate(from, "from"), StudioEndpointSupport.ParseDate(to, "to"), ct);
                    return Results.Ok(new
                    {
                        from = list.From.ToString("yyyy-MM-dd"),
                        to = list.To.ToString("yyyy-MM-dd"),
                        isComplete = list.IsComplete,
                        classes = list.Classes.Select(c => new
                        {
                            classId = c.ClassId,
                            name = c.Name,
                            startTime = c.StartTime,
                            endTime = c.EndTime,
                            locationId = c.LocationId,
                            locationName = c.LocationName,
                            instructor = c.Instructor,
                            spotsLeft = c.SpotsLeft
                        })
                    });
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day of a range, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioCatalogService catalog, int? sessionTypeId, string? from, string? to) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
                    var f = StudioEndpointSupport.ParseDate(from, "from") ?? throw new StudioException(400, "'from' is required.");
                    var t = StudioEndpointSupport.ParseDate(to, "to") ?? throw new StudioException(400, "'to' is required.");
                    var list = await catalog.ListSlotsAsync(sessionTypeId.Value, f, t, ct);
                    return Results.Ok(new
                    {
                        sessionTypeId = list.SessionTypeId,
                        from = list.From.ToString("yyyy-MM-dd"),
                        to = list.To.ToString("yyyy-MM-dd"),
                        isComplete = list.IsComplete,
                        slots = list.Slots.Select(s => new { startTime = s.StartTime, endTime = s.EndTime })
                    });
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioCatalogService catalog) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var list = await catalog.ListTrainersAsync(ct);
                    return Results.Ok(new
                    {
                        isComplete = list.IsComplete,
                        trainers = list.Trainers.Select(s => new
                        {
                            id = s.Id,
                            firstName = s.FirstName,
                            lastName = s.LastName,
                            displayName = s.DisplayName,
                            email = s.Email,
                            homePhone = s.HomePhone,
                            mobilePhone = s.MobilePhone,
                            workPhone = s.WorkPhone,
                            address = s.Address,
                            city = s.City,
                            state = s.State,
                            postalCode = s.PostalCode,
                            country = s.Country,
                            bio = s.Bio,
                            imageUrl = s.ImageUrl,
                            active = s.Active
                        })
                    });
                }))
            .WithTags("StudioEndpoints");
    }
}
