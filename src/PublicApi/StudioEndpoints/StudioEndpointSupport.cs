using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioEndpointSupport
{
    /// <summary>Everything one request does (token, lookups, write, reconciliation) fits this budget.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);

    public static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;
}

public class ProfileBody
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    public StudioProfile ToProfile() => new()
    {
        FirstName = FirstName, LastName = LastName, AddressLine1 = AddressLine1, City = City, State = State,
        PostalCode = PostalCode, BirthDate = BirthDate, MobilePhone = MobilePhone, ReferredBy = ReferredBy,
    };
}
