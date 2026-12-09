using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, bool Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl);

public sealed record StudioTrainerList(IReadOnlyList<StudioTrainerDto> Items, bool Truncated, int? NextOffset);

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    private const int MaxPages = 100;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                MindbodyGateway gateway, CancellationToken requestAborted) =>
            {
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var ct = cts.Token;
                // Contact details are only returned for a staff-authorised call, which the gateway always makes.
                var (staff, complete) = await MindbodyGateway.PageAllAsync<MindbodyPublicApi.Models.Staff>((offset, limit) =>
                    gateway.CallAsync("GetStaff", async token =>
                    {
                        var r = await gateway.Client.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                        {
                            SiteId = gateway.SiteId,
                            Authorization = token,
                            RequestIncludeInactive = true,
                            RequestLimit = limit,
                            RequestOffset = offset,
                        }, cancellationToken: ct);
                        return ((IReadOnlyList<MindbodyPublicApi.Models.Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
                    }, ct), MaxPages);

                // Staff include front-desk and system users; a trainer teaches classes or takes appointments.
                var items = staff
                    .Where(s => s.ClassTeacher == true || s.ClassAssistant == true || s.AppointmentInstructor == true)
                    .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Active == true,
                        s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl))
                    .ToList();
                return Results.Ok(new StudioTrainerList(items, !complete, complete ? null : staff.Count));
            })
            .Produces<StudioTrainerList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book for a shopper: the shopper (eShop user name, email or id), the class, and the new-client details if the shopper has none yet.</summary>
public class AdminClassBookingRequest : StudioClientDetails
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                AdminClassBookingRequest request, UserManager<ApplicationUser> users, StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper) || request.ClassId is null)
                    throw StudioException.BadRequest("shopper and classId are required.");
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);

                var shopper = await StudioEndpointSupport.ShopperAsync(request.Shopper.Trim(), users)
                              ?? (request.Shopper.Contains('@') ? StudioEndpointSupport.Anonymous(request.Shopper.Trim()) : null)
                              ?? throw StudioException.NotFound($"Shopper '{request.Shopper}' was not found.");

                var outcome = await bookings.BookClassAsync(shopper, request.ClassId.Value, request, admin: true, cts.Token);
                return BookingResults.From(outcome, "api/studio/class-bookings");
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
