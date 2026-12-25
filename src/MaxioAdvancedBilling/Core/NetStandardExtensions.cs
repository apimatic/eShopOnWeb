#if !NET
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MaxioAdvancedBilling.Core;

internal static class NetStandardExtensions
{
    extension(Task)
    {
        public static Task Delay(TimeSpan delay, TimeProvider clock, CancellationToken cancellationToken) =>
            clock.Delay(delay, cancellationToken);
    }

    extension(HttpContent content)
    {
        public Task<Stream> ReadAsStreamAsync(CancellationToken cancellationToken) =>
            content.ReadAsStreamAsync();

        public Task<byte[]> ReadAsByteArrayAsync(CancellationToken cancellationToken) =>
            content.ReadAsByteArrayAsync();

        public Task<string> ReadAsStringAsync(CancellationToken cancellationToken) =>
            content.ReadAsStringAsync();

        public Task LoadIntoBufferAsync(CancellationToken cancellationToken) =>
            content.LoadIntoBufferAsync();
    }

    extension(Stream stream)
    {
        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            return default;
        }
    }
}
#endif
