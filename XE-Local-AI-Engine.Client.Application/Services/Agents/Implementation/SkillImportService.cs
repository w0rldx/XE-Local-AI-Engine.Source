namespace XE_Local_AI_Engine.Client.Services.Agents.Implementation;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Caching.Memory;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>
///     The two-phase skill import pipeline and the feature's security boundary: every input is attacker-authored.
///     Preview fetches, extracts, parses, validates and reports without writing;
///     commit persists the report's materialized payload.
/// </summary>
/// <remarks>
///     Name and description are validated by <see cref="AgentSkillFrontmatter" />, the code MAF itself runs, so
///     nothing imports that would throw at agent-construction time. This class adds the charset guards the
///     specification omits: a bundled file's <c>name</c> reaches the operator, the model and the logs alike, so
///     ASCII-only is deliberate. <c>allowed-tools</c> grants and restricts NOTHING — the specification calls it
///     pre-approval, and wiring it to the policy would claim a skill is confined while every tool stays callable.
/// </remarks>
public sealed partial class SkillImportService
{
    /// <summary>Matches the body cap <c>AgentSkillService</c> applies to hand-authored skills.</summary>
    private const int MaxBodyLength = 20000;

    private const int MaxResourceNameLength = 200;
    private const int MaxDescriptionLength = 1024;
    private const int MaxOptionalFieldLength = 512;
    private const string UploadSourceUri = "upload";

    /// <summary>Copy buffer for the upload read. Matches Stream.CopyTo's own default.</summary>
    private const int UploadChunkSize = 81920;

    /// <summary>
    ///     How long a preview stays redeemable. Short because the cached payload holds the decrypted content of every
    ///     discovered skill, and because an approval the operator has forgotten about is not an approval.
    /// </summary>
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    private readonly IMemoryCache _cache;
    private readonly GitHubSkillArchiveDownloader _downloader;
    private readonly SkillImportOptions _options;
    private readonly IAgentSkillStore _store;
    private readonly TimeProvider _timeProvider;

    public SkillImportService(IAgentSkillStore store,
        IMemoryCache cache,
        TimeProvider timeProvider,
        HttpClient httpClient,
        SkillImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ArgumentNullException.ThrowIfNull(cache);
        _cache = cache;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _downloader = new GitHubSkillArchiveDownloader(httpClient, options);
    }

    /// <summary>
    ///     Preview for an uploaded <c>.zip</c>. Extracts in memory under the archive guards, discovers every
    ///     <c>SKILL.md</c>, and returns the report. Writes nothing.
    /// </summary>
    /// <exception cref="SkillImportException">An archive guard tripped, or the archive holds no skill.</exception>
    public async Task<SkillImportPreview> PreviewArchiveAsync(ReadOnlyMemory<byte> archive, CancellationToken cancellationToken = default)
    {
        var folders = await SkillArchiveReader.ReadAsync(archive, _options, cancellationToken);
        return await BuildPreviewAsync(folders, UploadSourceUri, cancellationToken);
    }

    /// <summary>
    ///     Preview for an uploaded <c>.zip</c> that is still a stream: buffers it under
    ///     <see cref="SkillImportOptions.MaxArchiveBytes" />, then runs the same archive preview. Writes nothing.
    /// </summary>
    /// <remarks>
    ///     The cap applies to the bytes actually READ, never to a declared length, which is caller-controlled —
    ///     bounding what gets buffered is the whole point of the guard.
    /// </remarks>
    /// <exception cref="SkillImportException">
    ///     The upload exceeds the import size cap, an archive guard tripped, or the archive holds no skill.
    /// </exception>
    public async Task<SkillImportPreview> PreviewArchiveAsync(Stream archive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);

        return await PreviewArchiveAsync(await ReadCappedAsync(archive, cancellationToken), cancellationToken);
    }

    /// <summary>
    ///     Preview for a pasted raw <c>SKILL.md</c>. A pasted document has no containing directory and no bundled
    ///     files, so the frontmatter <c>name</c> is authoritative and the skill imports instructions-only. Writes nothing.
    /// </summary>
    /// <exception cref="SkillImportException">The document carries no parsable frontmatter block.</exception>
    public Task<SkillImportPreview> PreviewMarkdownAsync(string skillMarkdown, CancellationToken cancellationToken = default)
    {
        // A pasted document has no containing directory, so its frontmatter name is all there is, and it carries no
        // bundled files. Provenance stays the upload kind: a paste is no more trusted than what it was copied from.
        var folder = new SkillArchiveFolder
        {
            DirectoryName = string.Empty,
            RootPath = string.Empty,
            SkillMarkdown = skillMarkdown ?? string.Empty,
            Files = [],
            RefusedScripts = [],
            IgnoredFiles = []
        };
        return BuildPreviewAsync([folder], UploadSourceUri, cancellationToken);
    }

    /// <summary>
    ///     Preview for a GitHub repository. Writes nothing.
    /// </summary>
    /// <remarks>
    ///     <paramref name="owner" /> and <paramref name="repository" /> are the only caller-supplied parts of the
    ///     URL: a pasted URL is NEVER accepted, which is what keeps the host allowlist meaningful. A large collection
    ///     repository yields many candidates and the operator selects — nothing is ever bulk-imported.
    /// </remarks>
    /// <exception cref="SkillImportException">The owner/repo is malformed, the download failed, or a guard tripped.</exception>
    public async Task<SkillImportPreview> PreviewGitHubRepositoryAsync(string owner, string repository, CancellationToken cancellationToken = default)
    {
        var archive = await _downloader.DownloadAsync(owner, repository, cancellationToken);
        var folders = await SkillArchiveReader.ReadAsync(archive, _options, cancellationToken);
        return await BuildPreviewAsync(folders, $"github:{owner}/{repository}", cancellationToken);
    }

    /// <summary>
    ///     Commit. Persists the selected skills from a previously issued preview. Fails — writing nothing — unless
    ///     <see cref="SkillImportCommitRequest.Acknowledged" /> is <c>true</c> and the token is still live and unused.
    /// </summary>
    /// <exception cref="SkillImportException">Missing consent, invalid conflict choice, unavailable preview or invalid selection.</exception>
    public async Task<SkillImportResult> CommitAsync(SkillImportCommitRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Checked before the token is even looked up, so an unacknowledged commit cannot consume a preview either.
        if (!request.Acknowledged)
        {
            throw new SkillImportException("The import must be explicitly acknowledged before any skill is written.");
        }

        if (request.ConflictResolution is not (SkillImportConflictResolution.Skip or SkillImportConflictResolution.Replace))
        {
            throw new SkillImportException("Select Skip or Replace to resolve skill name conflicts.");
        }

        var key = CacheKey(request.Token);
        if (!_cache.TryGetValue(key, out CachedPreview? entry) || entry is null || !entry.TryClaim())
        {
            throw new SkillImportException("The import preview has expired or was already used. Preview the source again.");
        }

        var committed = false;
        try
        {
            var preview = entry.Preview;
            var selected = SelectSkills(preview, request.SkillNames);
            var outcomes = new List<SkillImportOutcome>(selected.Count);
            await using var transaction = await _store.BeginImportTransactionAsync(cancellationToken);
            // A name may have appeared since preview. Read the library once under the same lock as the writes.
            var existing = (await _store.ListAsync(cancellationToken)).ToDictionary(static skill => skill.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in selected)
            {
                outcomes.Add(await PersistAsync(candidate, existing.GetValueOrDefault(candidate.Name), preview.SourceUri, request.ConflictResolution, cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
            committed = true;
            _cache.Remove(key);
            return new SkillImportResult
            {
                Outcomes = outcomes
            };
        }
        catch when (!committed)
        {
            entry.ReleaseClaim();
            throw;
        }
    }

    /// <summary>
    ///     Reads one bundled file, content included, out of a live preview so the operator can review it before the
    ///     commit. Reads the cached payload only: no re-parse, no new cache entry, and the token is not consumed.
    /// </summary>
    /// <returns><c>null</c> when the token is unknown, expired or consumed, or no such skill or resource is in the report.</returns>
    public SkillImportResource? FindPreviewResource(Guid token, string skillName, string resourceName)
    {
        if (!_cache.TryGetValue(CacheKey(token), out CachedPreview? entry) || entry is null)
        {
            return null;
        }

        // Skill NOCASE as the commit selects it; resource ordinal, because the archive's case-distinct paths are distinct files.
        return entry.Preview.Skills
                    .FirstOrDefault(skill => string.Equals(skill.Name, skillName, StringComparison.OrdinalIgnoreCase))
                    ?.Resources.FirstOrDefault(resource => string.Equals(resource.Name, resourceName, StringComparison.Ordinal));
    }

    /// <summary>Resolves the caller's selection against the approved report, rejecting the whole commit before any write if it does not line up.</summary>
    private static List<SkillImportCandidate> SelectSkills(SkillImportPreview preview, IReadOnlyList<string>? names)
    {
        if (names is null || names.Count == 0)
        {
            throw new SkillImportException("No skill was selected for import.");
        }

        var available = preview.Skills.ToDictionary(static skill => skill.Name, StringComparer.OrdinalIgnoreCase);
        var selected = new List<SkillImportCandidate>(Math.Min(names.Count, available.Count));
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || !available.Remove(name, out var candidate) || !candidate.CanImport)
            {
                throw new SkillImportException("The selection does not match the approved preview. Preview the source again.");
            }

            selected.Add(candidate);
        }

        return selected;
    }

    private async Task<SkillImportOutcome> PersistAsync(SkillImportCandidate candidate,
        AgentSkillRecord? existing,
        string sourceUri,
        SkillImportConflictResolution resolution,
        CancellationToken cancellationToken)
    {
        if (existing is not null && resolution == SkillImportConflictResolution.Skip)
        {
            return new SkillImportOutcome
            {
                Name = candidate.Name,
                Status = SkillImportStatus.Skipped,
                Reason = "A skill with this name already exists."
            };
        }

        // Enabled: false and Origin: Imported are not defaults to be overridden — they are the control. The definition
        // resolver only resolves enabled skills, so third-party instructions stay inert until an operator turns them on.
        var input = new AgentSkillInput
        {
            Name = candidate.Name,
            Description = candidate.Description,
            Body = candidate.Body,
            Enabled = false,
            License = candidate.License,
            Compatibility = candidate.Compatibility,
            AllowedTools = candidate.AllowedTools,
            Metadata = candidate.Metadata,
            Origin = AgentSkillOrigin.Imported,
            SourceUri = sourceUri,
            ImportedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            ContentSha256 = ContentSha256(candidate)
        };

        var stored = existing is null
            ? await _store.CreateAsync(input, cancellationToken)
            : await _store.UpdateAsync(existing.Id, input, cancellationToken);

        if (stored is null)
        {
            return new SkillImportOutcome
            {
                Name = candidate.Name,
                Status = SkillImportStatus.Skipped,
                Reason = "The existing skill was removed while the import was running."
            };
        }

        var resources = candidate.Resources
                                 .Select(static resource => new AgentSkillResourceInput
                                 {
                                     Name = resource.Name,
                                     Description = resource.Description,
                                     MediaType = resource.MediaType,
                                     Content = resource.Content
                                 })
                                 .ToList();
        if (await _store.ReplaceResourcesAsync(stored.Id, resources, cancellationToken) is null)
        {
            throw new SkillImportException("The skill was removed before its resources could be stored.");
        }

        return new SkillImportOutcome
        {
            Name = candidate.Name,
            Status = existing is null ? SkillImportStatus.Imported : SkillImportStatus.Replaced
        };
    }

    private async Task<SkillImportPreview> BuildPreviewAsync(IReadOnlyList<SkillArchiveFolder> folders, string sourceUri, CancellationToken cancellationToken)
    {
        var existingNames = (await _store.ListAsync(cancellationToken))
                            .Select(static skill => skill.Name)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>();
        var candidates = folders.Select(folder => BuildCandidate(folder, existingNames, warnings, _options))
                                .OrderBy(static candidate => candidate.Name, StringComparer.Ordinal)
                                .ToList();

        var unsafeIgnored = folders.Sum(static folder => folder.IgnoredFiles.Count(static name => !IsSafeResourceName(name)));
        if (unsafeIgnored > 0)
        {
            // Counted, not echoed, for the same reason a rejected resource name is not: the name is the payload.
            warnings.Add($"{unsafeIgnored} ignored file name(s) use characters that are not allowed and are not listed.");
        }

        // Two scan roots resolving to the same skill name would make the report ambiguous and the persist order
        // decide which content wins — the same preview/persist divergence the duplicate-entry guard closes.
        if (candidates.Select(static candidate => candidate.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != candidates.Count)
        {
            throw new SkillImportException("The source contains more than one skill with the same name.");
        }

        var token = Guid.NewGuid();
        var preview = new SkillImportPreview
        {
            Token = token,
            SourceUri = sourceUri,
            Skills = candidates,
            Warnings = warnings
        };
        _cache.Set(CacheKey(token), new CachedPreview
        {
            Preview = preview
        }, PreviewLifetime);
        return preview;
    }

    private static SkillImportCandidate BuildCandidate(SkillArchiveFolder folder,
        HashSet<string> existingNames,
        List<string> warnings,
        SkillImportOptions options)
    {
        var problems = new List<string>();
        if (!SkillFrontmatterReader.TryRead(folder.SkillMarkdown, out var frontmatter, out var parseError))
        {
            // A root-level or pasted SKILL.md has no folder name and its frontmatter name is unreadable, so the row is labeled by
            // the file; an empty name would render a blank row whose only content is the reason it cannot be imported.
            return Unimportable(folder.DirectoryName.Length > 0 ? folder.DirectoryName : "SKILL.md",
                [parseError]);
        }

        // Specification rule: a skill's name must match its containing directory. Where they disagree the directory
        // wins, because that is what the ecosystem addresses the skill by — but the operator is told.
        var name = folder.DirectoryName.Length > 0 ? folder.DirectoryName : frontmatter.Name ?? string.Empty;
        if (folder.DirectoryName.Length > 0 && frontmatter.Name is not null && !string.Equals(frontmatter.Name, folder.DirectoryName, StringComparison.Ordinal))
        {
            warnings.Add($"A skill declared a name that differs from its folder; the folder name '{folder.DirectoryName}' was used.");
        }

        ValidateFrontmatter(name, frontmatter, problems);
        ValidateBody(frontmatter.Body, problems);
        var resources = BuildResources(folder, problems, options);

        return new SkillImportCandidate
        {
            Name = name,
            Description = frontmatter.Description ?? string.Empty,
            Body = frontmatter.Body,
            License = Optional(frontmatter.License),
            Compatibility = Optional(frontmatter.Compatibility),
            AllowedTools = Optional(frontmatter.AllowedTools),
            Metadata = SafeMetadata(frontmatter.Metadata, problems),
            BodySizeBytes = Encoding.UTF8.GetByteCount(frontmatter.Body),
            BodyLineCount = frontmatter.Body.Length == 0 ? 0 : frontmatter.Body.Count(static character => character == '\n') + 1,
            Resources = resources,
            RefusedScripts = folder.RefusedScripts,
            IgnoredFiles = [.. folder.IgnoredFiles.Where(IsSafeResourceName)],
            ConflictsWithExistingSkill = existingNames.Contains(name),
            Problems = problems
        };
    }

    private static void ValidateFrontmatter(string name, SkillFrontmatterDocument frontmatter, List<string> problems)
    {
        // These are the same validators the AgentInlineSkill constructor runs, and their messages echo no caller
        // content.
        if (!AgentSkillFrontmatter.ValidateName(name, out var nameError))
        {
            problems.Add(nameError);
        }

        if (string.IsNullOrWhiteSpace(frontmatter.Description))
        {
            problems.Add("The skill declares no description.");
        }
        else if (!IsSafeText(frontmatter.Description, MaxDescriptionLength))
        {
            // A control character in a description is not a typo: the description is the one skill string the model
            // sees before it decides to load anything, so a newline there injects instructions into the tool listing.
            problems.Add("The skill description contains control characters or is too long.");
        }
        else if (!AgentSkillFrontmatter.ValidateDescription(frontmatter.Description, out var descriptionError))
        {
            problems.Add(descriptionError);
        }

        if (!IsSafeText(frontmatter.License, MaxOptionalFieldLength)
            || !IsSafeText(frontmatter.Compatibility, MaxOptionalFieldLength)
            || !IsSafeText(frontmatter.AllowedTools, MaxOptionalFieldLength))
        {
            problems.Add("An optional frontmatter field contains control characters or is too long.");
        }
    }

    private static void ValidateBody(string body, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            problems.Add("The skill has no instructions below its frontmatter.");
        }
        else if (body.Length > MaxBodyLength)
        {
            problems.Add($"The skill body is longer than the {MaxBodyLength} character limit.");
        }
    }

    private static IReadOnlyList<SkillImportResource> BuildResources(SkillArchiveFolder folder, List<string> problems, SkillImportOptions options)
    {
        if (folder.ResourceLimitExceeded)
        {
            problems.Add($"The skill bundles more than the {options.MaxResourcesPerSkill} files a single skill may carry.");
        }

        var resources = new List<SkillImportResource>(folder.Files.Count);
        var rejected = 0;
        foreach (var file in folder.Files)
        {
            if (!IsSafeResourceName(file.Name))
            {
                rejected++;
                continue;
            }

            // The name doubles as the description: it is the lookup key the model is told to use verbatim, and it is
            // the only string here that has already passed the charset guard.
            resources.Add(new SkillImportResource
            {
                Name = file.Name,
                Description = file.Name,
                MediaType = file.MediaType,
                Content = file.Content,
                SizeBytes = Encoding.UTF8.GetByteCount(file.Content)
            });
        }

        if (rejected > 0)
        {
            // Deliberately not echoed. The rejected name is the injection payload; repeating it in the report would
            // put it on the very approval surface the guard exists to protect.
            problems.Add($"{rejected} bundled file name(s) use characters that are not allowed (letters, digits, '.', '_', '-' and '/' only).");
        }

        return resources;
    }

    private static IReadOnlyDictionary<string, string>? SafeMetadata(IReadOnlyDictionary<string, string>? metadata, List<string> problems)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        if (metadata.Any(pair => !IsSafeText(pair.Key, MaxOptionalFieldLength) || !IsSafeText(pair.Value, MaxOptionalFieldLength)))
        {
            problems.Add("A frontmatter metadata entry contains control characters or is too long.");
            return null;
        }

        return metadata;
    }

    /// <summary>
    ///     A bundled file's name is model-facing, approval-facing and a log field at once, so it is held to a strict
    ///     ASCII path charset with an explicit <c>..</c> rejection the pattern's segment class would otherwise admit.
    /// </summary>
    /// <remarks>
    ///     Rejecting non-ASCII is the point, not an oversight: a homoglyph or a U+202E override renders one way in the
    ///     preview and stores another, which defeats the operator's audit.
    /// </remarks>
    private static bool IsSafeResourceName(string name)
    {
        return name.Length is > 0 and <= MaxResourceNameLength
               && ResourceNamePattern().IsMatch(name)
               && !name.Split('/').Contains("..", StringComparer.Ordinal);
    }

    private static bool IsSafeText(string? value, int maxLength)
    {
        return value is null || (value.Length <= maxLength && !value.Any(char.IsControl));
    }

    private static string? Optional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static SkillImportCandidate Unimportable(string name, IReadOnlyList<string> problems)
    {
        return new SkillImportCandidate
        {
            Name = name,
            Description = string.Empty,
            Body = string.Empty,
            License = null,
            Compatibility = null,
            AllowedTools = null,
            Metadata = null,
            BodySizeBytes = 0,
            BodyLineCount = 0,
            Resources = [],
            RefusedScripts = [],
            IgnoredFiles = [],
            ConflictsWithExistingSkill = false,
            Problems = problems
        };
    }

    /// <summary>Digest over the canonical payload, for change detection on a later re-import. It is not a trust signal — nothing in this ecosystem signs skills.</summary>
    private static string ContentSha256(SkillImportCandidate candidate)
    {
        var builder = new StringBuilder().Append(candidate.Name).Append('\n')
                                         .Append(candidate.Description).Append('\n')
                                         .Append(candidate.Body).Append('\n');
        foreach (var resource in candidate.Resources.OrderBy(static resource => resource.Name, StringComparer.Ordinal))
        {
            builder.Append(resource.Name).Append('\n').Append(resource.Content).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    ///     Buffers the upload, refusing it the moment more than <see cref="SkillImportOptions.MaxArchiveBytes" /> has
    ///     arrived.
    /// </summary>
    /// <remarks>
    ///     The loop condition is <c>&lt;=</c>, so an archive of exactly the cap is admitted and only the first byte
    ///     past it is refused. Counting what was READ, never a declared length, keeps a lying Content-Length from
    ///     buffering more than the guard allows.
    /// </remarks>
    private async Task<ReadOnlyMemory<byte>> ReadCappedAsync(Stream archive, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[UploadChunkSize];

        while (buffer.Length <= _options.MaxArchiveBytes)
        {
            var read = await archive.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            await buffer.WriteAsync(chunk.AsMemory(start: 0, read), cancellationToken);
        }

        throw new SkillImportException($"The archive exceeds the maximum import size of {_options.MaxArchiveBytes / (1024 * 1024)} MiB.");
    }

    private static string CacheKey(Guid token)
    {
        return $"skill-import:{token:N}";
    }

    // Shared across request scopes. A successful claim stays taken even for readers that raced eviction.
    private sealed class CachedPreview
    {
        private int _claimed;

        public required SkillImportPreview Preview { get; init; }

        public bool TryClaim() =>
            Interlocked.Exchange(ref _claimed, 1) == 0;

        public void ReleaseClaim() =>
            Volatile.Write(ref _claimed, 0);
    }

    [GeneratedRegex("^(?:[A-Za-z0-9._-]+/)*[A-Za-z0-9._-]+$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ResourceNamePattern();
}
