using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioOperationClaimStore
{
    /// <summary>Claims the key; false when another caller already holds a live claim on it.</summary>
    Task<bool> TryClaimAsync(string key, CancellationToken cancellationToken);

    Task ReleaseAsync(string key, CancellationToken cancellationToken);
}
