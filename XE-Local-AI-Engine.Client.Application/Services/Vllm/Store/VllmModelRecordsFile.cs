namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary><c>vllm-models.json</c> in node data: read whole, replaced atomically and owner-only.</summary>
internal sealed class VllmModelRecordsFile
{
    private const int FirstSchemaVersion = 1;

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
    ///     read, is not a file, or holds no valid document (<see cref="BreaksStructure" /> included).
    /// </summary>
    /// <remarks>A document without an explicit schema version, 1 or 2, and a models array is not one.</remarks>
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
            || document.SchemaVersion is not (FirstSchemaVersion or VllmModelRecordsDocument.CurrentSchemaVersion)
            || document.Models.Any(static record => record is null || string.IsNullOrWhiteSpace(record.Id))
            || document.Models.DistinctBy(static record => record.Id, StringComparer.Ordinal).Count() != document.Models.Count
            || BreaksStructure(document))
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

    /// <summary>
    ///     Whether a record breaks a rule that protects paths and ownership, so the file offers and deletes nothing. Values a later
    ///     build may accept are row-level instead (<see cref="VllmCustomModelDefinition.ValidateRow" />).
    /// </summary>
    /// <remarks>
    ///     Exactly the custom ids carry a definition, only from schema 2; it is structurally valid and names the record's id, repo
    ///     and revision; the record has an owner token; and no other record's directory, in any letter case. A catalog repo is
    ///     row-level: a later build's catalog may adopt an added repo.
    /// </remarks>
    private static bool BreaksStructure(VllmModelRecordsDocument document)
    {
        var directories = document.Models.Select(static record => VllmModelLayout.RelativeModelDirectory(record.Repo ?? string.Empty, record.Revision ?? string.Empty))
                                  .ToArray();
        return document.Models.Any(record => record.Custom is not { } custom
            ? VllmCustomModelDefinition.IsCustomId(record.Id)
            : document.SchemaVersion == FirstSchemaVersion
              || !VllmCustomModelDefinition.IsCustomId(record.Id)
              || custom.ValidateStructure() is not null
              || !string.Equals(record.Id, custom.Id, StringComparison.Ordinal)
              || !string.Equals(record.Repo, custom.Repo, StringComparison.Ordinal)
              || !string.Equals(record.Revision, custom.Revision, StringComparison.Ordinal)
              || string.IsNullOrWhiteSpace(record.OwnerToken)
              || directories.Count(directory => string.Equals(directory, VllmModelLayout.RelativeModelDirectory(custom.Repo, custom.Revision), StringComparison.OrdinalIgnoreCase)) > 1);
    }
}
