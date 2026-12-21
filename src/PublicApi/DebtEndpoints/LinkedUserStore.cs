using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Maps a signed-in shopper (by their identity name from the JWT) to the Spinwheel user ID they
/// linked. One entry per shopper, so memory stays bounded for the lifetime of the process.
/// </summary>
public interface ILinkedUserStore
{
    /// <summary>Links (or re-links) a shopper to a Spinwheel user ID.</summary>
    void Link(string shopper, string spinwheelUserId);

    /// <summary>Returns the linked Spinwheel user ID, or null when the shopper has not linked one.</summary>
    string? GetSpinwheelUserId(string shopper);
}

public class InMemoryLinkedUserStore : ILinkedUserStore
{
    private readonly ConcurrentDictionary<string, string> _links = new();

    public void Link(string shopper, string spinwheelUserId) => _links[shopper] = spinwheelUserId;

    public string? GetSpinwheelUserId(string shopper) =>
        _links.TryGetValue(shopper, out var id) ? id : null;
}
