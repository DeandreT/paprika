namespace paprika;

public interface IPacketOfficeRenderer
{
    Task<IReadOnlyList<OfficeRenderOutput>> RenderAsync(
        OfficeRenderInput input,
        CancellationToken cancellationToken
    );
}

public sealed record OfficeRenderInput(
    string Path,
    string Extension,
    string ScratchDirectory,
    long MaximumExpandedBytes,
    int MaximumPages
)
{
    // Charge decompressed OOXML parts and locally produced PDF bytes as they are generated,
    // including bytes from work that later fails. Never charge a retained PDF a second time.
    public Action<long>? ChargeExpansion { get; init; }
}

public sealed record OfficeRenderOutput(
    string PdfPath,
    int? WorksheetOrdinal,
    string? WorksheetName,
    string Renderer
);

public sealed class PacketIntakeException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
