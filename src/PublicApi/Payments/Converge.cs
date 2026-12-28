using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PayPalServerSdk.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key take turns in this process; the provider's/our persisted record settles the rest:
/// find -> (found = success) else write -> on refusal/transport failure find again before reporting an error.
/// No claim marker outlives the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is PaymentException)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}

public sealed class PaymentException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public string? DebugId { get; }
    /// <summary>True when PayPal answered with a 4xx (a refusal), false for transport/unknown outcomes.</summary>
    public bool IsRefusal => Status is >= 400 and < 500;
    public string? Issue { get; }

    public PaymentException(int status, string code, string message, string? debugId = null, string? issue = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        DebugId = debugId;
        Issue = issue;
    }
}
