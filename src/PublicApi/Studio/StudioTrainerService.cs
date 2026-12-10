using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Feature 5: every trainer with all their contact details, for front-desk operators only.</summary>
public class StudioTrainerService
{
    private const int PageCap = 50;
    private readonly MindbodyGateway _gw;

    public StudioTrainerService(MindbodyGateway gateway)
    {
        _gw = gateway;
    }

    public async Task<StudioTrainerListDto> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var (staff, truncated) = await _gw.ReadAllPagesAsync<Staff>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = includeInactive ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.StaffMembers, r.PaginationResponse);
        }, PageCap, ct);

        // A trainer leads classes or takes one-to-one sessions; other staff (reception, system users) are not trainers.
        var trainers = staff
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Where(s => includeInactive || s.Active != false)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone,
                s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.ClassTeacher,
                s.AppointmentInstructor, s.Active))
            .ToList();
        return new StudioTrainerListDto(trainers, truncated);
    }
}
