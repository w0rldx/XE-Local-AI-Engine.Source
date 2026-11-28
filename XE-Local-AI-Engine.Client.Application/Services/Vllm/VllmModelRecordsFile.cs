namespace XE_Local_AI_Engine.Client.Services.Vllm;

using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary><c>vllm-models.json</c> in node data: read whole, replaced atomically and owner-only.</summary>
internal sealed class VllmModelRecordsFile
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    public VllmModelRecordsFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
    }

    public string Path { get; }

    /// <summary>
    ///     The records, an empty set when the open finds no file (a fresh node), or <see langword="null" /> when the path cannot be
    ///     read, is not a file, or holds no valid document: one without an explicit schema version and models array is not one.
    /// </summary>
    public async Task<Dictionary<string, VllmModelRecord>?> ReadOrNullAsync(CancellationToken ct)
    {
        VllmModelRecordsDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<VllmModelRecordsDocument>(await File.ReadAllBytesAsync(Path, ct), JsonOptions);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Dictionary<string, VllmModelRecord>(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        if (document?.Models is null
            || document.SchemaVersion != VllmModelRecordsDocument.CurrentSchemaVersion
            || document.Models.Any(static record => record is null || string.IsNullOrWhiteSpace(record.Id))
            || document.Models.DistinctBy(static record => record.Id, StringComparer.Ordinal).Count() != document.Models.Count)
        {
            return null;
        }

        return document.Models.ToDictionary(static record => record.Id, StringComparer.Ordinal);
    }

    public Task WriteAsync(IReadOnlyDictionary<string, VllmModelRecord> records, CancellationToken ct) =>
        SecureFilePermissions.WriteJsonAtomicAsync(Path,
            new VllmModelRecordsDocument
            {
                Models = records.Values.OrderBy(static record => record.Id, StringComparer.Ordinal).ToArray()
            },
            JsonOptions,
            ct);
}
