using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The shopper's latest balance refresh: the id it was sent to Spinwheel with, and when it was started.</summary>
public sealed record RefreshSlot(string SpinwheelUserId, string ExtRequestId, DateTimeOffset StartedAt);

/// <summary>
/// Keeps each shopper's link to their Spinwheel user, and a handle on their latest balance refresh, as claims on the
/// shopper's Identity account (the AspNetUserClaims table), so both survive restarts without a schema change.
/// Callers serialise writes per shopper (see <see cref="DebtManager"/>).
/// </summary>
public sealed class DebtLinkStore
{
    public const string LinkClaimType = "eshop:spinwheel:user_id";
    public const string RefreshClaimType = "eshop:spinwheel:balance_refresh";

    private readonly UserManager<ApplicationUser> _users;

    public DebtLinkStore(UserManager<ApplicationUser> users)
    {
        _users = users;
    }

    public Task<ApplicationUser?> FindShopperAsync(string userName) => _users.FindByNameAsync(userName);

    public async Task<string?> GetLinkedUserIdAsync(ApplicationUser shopper)
    {
        var claims = await _users.GetClaimsAsync(shopper);
        return claims.FirstOrDefault(c => c.Type == LinkClaimType)?.Value;
    }

    public Task<IList<ApplicationUser>> GetShoppersLinkedToAsync(string spinwheelUserId) =>
        _users.GetUsersForClaimAsync(new Claim(LinkClaimType, spinwheelUserId));

    public async Task LinkAsync(ApplicationUser shopper, string spinwheelUserId)
    {
        Ensure(await _users.AddClaimAsync(shopper, new Claim(LinkClaimType, spinwheelUserId)));
    }

    public async Task<RefreshSlot?> GetRefreshAsync(ApplicationUser shopper, string spinwheelUserId)
    {
        var claims = await _users.GetClaimsAsync(shopper);
        var value = claims.FirstOrDefault(c => c.Type == RefreshClaimType)?.Value;
        var parts = value?.Split('|');
        if (parts is not { Length: 3 }
            || parts[0] != spinwheelUserId
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var startedAt))
        {
            return null;
        }

        return new RefreshSlot(parts[0], parts[1], DateTimeOffset.FromUnixTimeSeconds(startedAt));
    }

    public async Task SetRefreshAsync(ApplicationUser shopper, RefreshSlot slot)
    {
        var value = string.Join('|', slot.SpinwheelUserId, slot.ExtRequestId,
            slot.StartedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var existing = (await _users.GetClaimsAsync(shopper)).Where(c => c.Type == RefreshClaimType).ToList();
        if (existing.Count > 0)
        {
            Ensure(await _users.RemoveClaimsAsync(shopper, existing));
        }
        Ensure(await _users.AddClaimAsync(shopper, new Claim(RefreshClaimType, value)));
    }

    public async Task ClearRefreshAsync(ApplicationUser shopper, RefreshSlot slot)
    {
        var current = await GetRefreshAsync(shopper, slot.SpinwheelUserId);
        if (current is null || current.ExtRequestId != slot.ExtRequestId)
        {
            return;
        }
        var existing = (await _users.GetClaimsAsync(shopper)).Where(c => c.Type == RefreshClaimType).ToList();
        Ensure(await _users.RemoveClaimsAsync(shopper, existing));
    }

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new DebtManagerException(409,
                "Your account was changed by another request at the same time. Please try again.");
        }
    }
}
