using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Stores the mapping from an eShopOnWeb shopper (their authenticated identity)
/// to their Spinwheel userId. A shopper links once; every debt feature then
/// operates on the linked user.
/// </summary>
public interface ISpinwheelUserLinkStore
{
    void Link(string shopperId, string spinwheelUserId);
    bool TryGetSpinwheelUserId(string shopperId, out string spinwheelUserId);
}

/// <summary>
/// In-memory implementation. Registered as a singleton so links persist for the
/// life of the process, which runs for weeks without a restart.
/// </summary>
public sealed class InMemorySpinwheelUserLinkStore : ISpinwheelUserLinkStore
{
    private readonly ConcurrentDictionary<string, string> _links = new();

    public void Link(string shopperId, string spinwheelUserId) =>
        _links[shopperId] = spinwheelUserId;

    public bool TryGetSpinwheelUserId(string shopperId, out string spinwheelUserId)
    {
        if (_links.TryGetValue(shopperId, out var value))
        {
            spinwheelUserId = value;
            return true;
        }
        spinwheelUserId = string.Empty;
        return false;
    }
}
