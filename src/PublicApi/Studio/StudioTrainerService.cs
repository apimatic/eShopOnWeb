using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? IsActive, bool? AppointmentInstructor, bool? ClassTeacher);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);

/// <summary>Feature 5 (administrators only): every trainer with all their contact details.</summary>
public class StudioTrainerService
{
    private readonly MindbodyGateway _gateway;

    public StudioTrainerService(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<StudioTrainerListDto> ListAsync(CancellationToken ct)
    {
        var (staff, truncated) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.StaffMembers,
            r => r.PaginationResponse,
            ct);

        // Without enough viewing permissions Mindbody returns only names and bio: that is not "all their contact
        // details", so say so instead of returning blanks as if the list were complete.
        if (staff.Count > 0 && staff.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
            && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone) && string.IsNullOrWhiteSpace(s.Address)))
        {
            throw new StudioException(424, "staff_token_lacks_view_permission",
                "The studio account this app uses cannot view trainers' contact details.");
        }

        var trainers = staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name,
            s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
            s.Active, s.AppointmentInstructor, s.ClassTeacher)).ToList();
        return new StudioTrainerListDto(trainers, truncated);
    }
}
