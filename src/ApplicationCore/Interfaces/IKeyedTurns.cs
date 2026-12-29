using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Serialises work for the same key (e.g. one order) without keeping anything per key.</summary>
public interface IKeyedTurns
{
    Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken ct = default);
}
