using System;
using System.IO;
using System.Net.Http.Headers;
using System.Threading.Tasks;

namespace MaxioAdvancedBilling.Core.Models;

public sealed class BinaryContent : IDisposable, IAsyncDisposable
{
    public required Stream Stream { get; init; }
    public required string? FileName { get; init; }
    public required MediaTypeHeaderValue ContentType { get; init; }

    public void Dispose() => Stream.Dispose();

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await Stream.DisposeAsync().ConfigureAwait(false);

    public static implicit operator BinaryContent(Stream stream) =>
        new()
        {
            Stream = stream,
            FileName = stream is FileStream fileStream ? Path.GetFileName(fileStream.Name) : null,
            ContentType = new MediaTypeHeaderValue("application/octet-stream")
        };

    public static implicit operator BinaryContent(byte[] bytes) =>
        new()
        {
            Stream = new MemoryStream(bytes),
            FileName = null,
            ContentType = new MediaTypeHeaderValue("application/octet-stream")
        };
}
