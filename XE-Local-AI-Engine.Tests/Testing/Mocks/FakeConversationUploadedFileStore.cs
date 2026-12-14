namespace XE_Local_AI_Engine.Tests.Testing.Mocks;

using XE_Local_AI_Engine.Client.Services.DocumentIngestion;

/// <summary>
///     In-memory <see cref="IConversationUploadedFileStore" /> for AgentHome staging tests: tracks metadata rows per
///     conversation, and <see cref="CreateStagingSnapshotAsync" /> writes the configured decrypted Markdown into a fresh
///     temp directory removed on disposal, like the real store minus encryption and persistence.
/// </summary>
/// <remarks>Only the read/list/staging members the staging step uses are implemented.</remarks>
public sealed class FakeConversationUploadedFileStore : IConversationUploadedFileStore
{
    private readonly Dictionary<Guid, List<StagedFile>> _filesByConversation = [];

    /// <summary>The host paths of every staging snapshot created, so a test can assert disposal removed them.</summary>
    public List<string> CreatedSnapshotPaths { get; } = [];

    /// <summary>Adds one file (metadata + the decrypted Markdown a staging snapshot would write) for a conversation.</summary>
    public void Add(Guid conversationId, string originalFileName, string extractedMarkdown)
    {
        if (!_filesByConversation.TryGetValue(conversationId, out var files))
        {
            files = [];
            _filesByConversation[conversationId] = files;
        }

        var fileId = Guid.NewGuid();
        files.Add(new StagedFile
        {
            Info = new ConversationUploadedFileInfo
            {
                FileId = fileId,
                ConversationId = conversationId,
                OriginalFileName = originalFileName,
                MimeType = "text/markdown",
                Extension = ".md",
                SizeBytes = extractedMarkdown.Length,
                ExtractionStatus = DocumentExtractionStatus.Extracted,
                ExtractedChars = extractedMarkdown.Length,
                CreatedAtUtc = 0
            },
            Markdown = extractedMarkdown
        });
    }

    public Task<ConversationUploadedFileInfo> AddAsync(ConversationUploadedFileInput input, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public Task<IReadOnlyList<ConversationUploadedFileInfo>> ListAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        IReadOnlyList<ConversationUploadedFileInfo> infos = _filesByConversation.TryGetValue(conversationId, out var files)
            ? files.Select(file => file.Info).ToList()
            : [];
        return Task.FromResult(infos);
    }

    public Task<string?> ReadExtractedMarkdownAsync(Guid conversationId, Guid fileId, CancellationToken cancellationToken)
    {
        var markdown = _filesByConversation.TryGetValue(conversationId, out var files)
            ? files.FirstOrDefault(file => file.Info.FileId == fileId)?.Markdown
            : null;
        return Task.FromResult(markdown);
    }

    public Task<ReadOnlyMemory<byte>?> ReadBytesAsync(Guid conversationId, Guid fileId, CancellationToken cancellationToken)
    {
        // This staging fake tracks only decrypted Markdown, not raw bytes; the vision path is exercised elsewhere.
        return Task.FromResult<ReadOnlyMemory<byte>?>(null);
    }

    public Task<bool> DeleteAsync(Guid conversationId, Guid fileId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public Task DeleteAllForConversationAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public IReadOnlyList<Guid> ListConversationDirectoryIds()
    {
        throw new NotSupportedException();
    }

    public async Task<IConversationStagingSnapshot> CreateStagingSnapshotAsync(Guid conversationId, IReadOnlySet<Guid>? selectedFileIds, CancellationToken cancellationToken)
    {
        var hostPath = Path.Combine(Path.GetTempPath(), "fake-attachments-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hostPath);
        CreatedSnapshotPaths.Add(hostPath);

        var files = _filesByConversation.TryGetValue(conversationId, out var staged) ? staged : [];
        var stagedNames = new List<string>();
        foreach (var file in files)
        {
            if (selectedFileIds?.Contains(file.Info.FileId) == false)
            {
                continue;
            }

            var fileName = Path.GetFileNameWithoutExtension(file.Info.OriginalFileName) + ".md";
            await File.WriteAllTextAsync(Path.Combine(hostPath, fileName), file.Markdown, cancellationToken);
            stagedNames.Add(fileName);
        }

        return new FakeStagingSnapshot(hostPath, stagedNames);
    }

    private sealed record StagedFile
    {
        public required ConversationUploadedFileInfo Info { get; init; }

        public required string Markdown { get; init; }
    }

    private sealed class FakeStagingSnapshot : IConversationStagingSnapshot
    {
        public FakeStagingSnapshot(string hostPath, IReadOnlyList<string> fileNames)
        {
            HostPath = hostPath;
            FileNames = fileNames;
        }

        public string HostPath { get; }

        public int FileCount => FileNames.Count;

        public IReadOnlyList<string> FileNames { get; }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(HostPath))
            {
                Directory.Delete(HostPath, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
