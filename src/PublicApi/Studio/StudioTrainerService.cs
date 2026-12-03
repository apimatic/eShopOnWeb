using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Bio { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
}

public class StudioTrainerListDto
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextOffset { get; set; }
}

public class StudioTrainerService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;

    private readonly StudioMindbody _mb;

    public StudioTrainerService(StudioMindbody mb) => _mb = mb;

    /// <summary>Every trainer with all contact details (front-desk use only).</summary>
    public async Task<StudioTrainerListDto> ListAsync(CancellationToken ct)
    {
        var result = new StudioTrainerListDto();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.ReadAsync((tok, t) => _mb.Client.StaffApi.GetStaff(
                new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: t), ct);
            var items = r.StaffMembers ?? [];
            foreach (var s in items)
            {
                result.Trainers.Add(new StudioTrainerDto
                {
                    Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName ?? s.Name,
                    Bio = s.Bio, Active = s.Active, ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
                    Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                    Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                });
            }
            if (items.Count < PageSize) return result;
        }
        result.Truncated = true;
        result.NextOffset = MaxPages * PageSize;
        return result;
    }
}
