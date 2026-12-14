namespace XE_Local_AI_Engine.Tests.Agents;

using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pins the two-phase contract: preview writes nothing, commit needs an explicit acknowledgement, imports land
///     disabled and marked imported, conflicts default to skip, and GitHub stays on its host allowlist. No test
///     touches the network.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class SkillImportServiceTests
{
    [Test]
    public async Task Preview_ParsesFrontmatterAndWritesNothing()
    {
        using var harness = new SkillImportHarness();
        var archive = SkillImportFixtures.Zip(zip =>
        {
            zip.AddText("pdf-tools/SKILL.md",
                "---\nname: pdf-tools\ndescription: Extract text from PDFs.\nlicense: MIT\ncompatibility: any\nallowed-tools:\n  - Read\n  - Write\nmetadata:\n  author: someone\n---\n\n# PDF tools\n\nBody line.\n");
            zip.AddText("pdf-tools/references/FAQ.md", "Frequently asked.");
        });

        var preview = await harness.Service.PreviewArchiveAsync(archive);
        var skill = preview.Skills.Single();

        AssertEx.Equal("pdf-tools", skill.Name);
        AssertEx.Equal("Extract text from PDFs.", skill.Description);
        AssertEx.Equal("MIT", skill.License);
        AssertEx.Equal("any", skill.Compatibility);

        // A sequence and a space-delimited scalar are the same thing to the specification; normalizing once here is
        // what keeps every downstream consumer from having to know the frontmatter had a choice.
        AssertEx.Equal("Read Write", skill.AllowedTools);
        AssertEx.Equal("someone", AssertEx.NotNull(skill.Metadata)["author"]);
        AssertEx.Equal("references/FAQ.md", skill.Resources.Single().Name);
        AssertEx.True(skill.CanImport);
        AssertEx.Equal("upload", preview.SourceUri);

        // Preview is a dry run in the strongest sense: not one persistence call was made.
        await harness.Store.DidNotReceive().CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
        await harness.Store.DidNotReceive().UpdateAsync(Arg.Any<Guid>(), Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
        await harness.Store.DidNotReceive().ReplaceResourcesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyList<AgentSkillResourceInput>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Preview_PrefersTheDirectoryNameAndWarnsOnMismatch()
    {
        using var harness = new SkillImportHarness();
        var archive = SkillImportFixtures.Zip(zip =>
            zip.AddText("pdf-tools/SKILL.md", SkillImportFixtures.SkillMarkdown("something-else")));

        var preview = await harness.Service.PreviewArchiveAsync(archive);

        // Spec rule: the name must match the containing directory. Where they disagree the directory wins, because
        // that is the name the ecosystem addresses the skill by — but the operator is told it happened.
        AssertEx.Equal("pdf-tools", preview.Skills.Single().Name);
        AssertEx.NotEmpty(preview.Warnings);
    }

    [Test]
    public async Task Preview_MarksAnUnusableSkillAsNotImportable()
    {
        using var harness = new SkillImportHarness();
        var archive = SkillImportFixtures.Zip(zip =>
            zip.AddText("foo--bar/SKILL.md", SkillImportFixtures.SkillMarkdown("foo--bar")));

        var preview = await harness.Service.PreviewArchiveAsync(archive);
        var skill = preview.Skills.Single();

        // A name MAF rejects blocks the skill in the report instead of throwing at agent-construction time later.
        AssertEx.False(skill.CanImport);
        AssertEx.NotEmpty(skill.Problems);
    }

    [Test]
    public async Task Preview_RootSkillWithYamlAnchors_IsNamedAndCarriesTheReaderRejection()
    {
        using var harness = new SkillImportHarness();
        var archive = SkillImportFixtures.Zip(zip =>
            zip.AddText("SKILL.md", "---\nname: &a bad-skill\ndescription: *a\n---\nbody\n"));

        var preview = await harness.Service.PreviewArchiveAsync(archive);
        var skill = preview.Skills.Single();

        // The reader refuses anchors by design; the report must say so on a labeled row, not show a blank one.
        AssertEx.Equal("SKILL.md", skill.Name);
        AssertEx.False(skill.CanImport);
        AssertEx.Contains(skill.Problems.Single(), "anchors", StringComparison.Ordinal);
    }

    [Test]
    public async Task PreviewMarkdown_ImportsAPastedSkillInstructionsOnly()
    {
        using var harness = new SkillImportHarness();

        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pasted-skill"));

        AssertEx.Equal("pasted-skill", preview.Skills.Single().Name);
        AssertEx.Empty(preview.Skills.Single().Resources);
        AssertEx.Equal("upload", preview.SourceUri);
    }

    [Test]
    public async Task PreviewMarkdown_RejectsADocumentWithoutFrontmatter()
    {
        using var harness = new SkillImportHarness();

        var preview = await harness.Service.PreviewMarkdownAsync("# Just a heading\n\nNo frontmatter here.");

        AssertEx.False(preview.Skills.Single().CanImport);
    }

    [Test]
    public async Task Commit_WithoutAcknowledgementWritesNothing()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));

        await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.CommitAsync(new SkillImportCommitRequest
            {
                Token = preview.Token,
                SkillNames = ["pdf-tools"]
            }));

        await harness.Store.DidNotReceive().CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_LandsTheSkillDisabledWithImportedProvenance()
    {
        using var harness = new SkillImportHarness();
        var archive = SkillImportFixtures.Zip(zip =>
        {
            zip.AddText("pdf-tools/SKILL.md", SkillImportFixtures.SkillMarkdown("pdf-tools"));
            zip.AddText("pdf-tools/references/FAQ.md", "Frequently asked.");
        });
        var preview = await harness.Service.PreviewArchiveAsync(archive);

        var result = await harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        });

        AssertEx.Equal(SkillImportStatus.Imported, result.Outcomes.Single().Status);

        // Landing disabled is the strongest control in the design — the definition resolver only resolves enabled
        // skills, so third-party instructions cannot reach a model until an operator deliberately turns them on.
        var written = harness.WrittenInput(nameof(IAgentSkillStore.CreateAsync));
        AssertEx.False(written.Enabled, "An imported skill must never land enabled.");
        AssertEx.Equal(AgentSkillOrigin.Imported, written.Origin);
        AssertEx.Equal("upload", written.SourceUri);
        AssertEx.NotNullOrEmpty(written.ContentSha256);
        AssertEx.True(written.ImportedAtUtc > 0, "Provenance must record when the import happened.");

        await harness.Store.Received(1).ReplaceResourcesAsync(Arg.Any<Guid>(),
            Arg.Is<IReadOnlyList<AgentSkillResourceInput>>(resources => resources.Count == 1 && resources[0].Name == "references/FAQ.md"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_GitHubSourceRecordsTheRepositoryProvenance()
    {
        var handler = new QueuedHttpMessageHandler()
                      .EnqueueRedirect("https://codeload.github.com/acme/skills/zip/HEAD")
                      .EnqueueArchive(SkillImportFixtures.Zip(zip => zip.AddText("pdf-tools/SKILL.md", SkillImportFixtures.SkillMarkdown("pdf-tools"))));
        using var harness = new SkillImportHarness(handler);

        var preview = await harness.Service.PreviewGitHubRepositoryAsync("acme", "skills");
        await harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        });

        // github.com → codeload.github.com is a normal hop and must be followed, one host revalidation per hop.
        AssertEx.Equal(expected: 2, handler.RequestedUris.Count);
        AssertEx.Equal("github.com", handler.RequestedUris[0].Host);
        AssertEx.Equal("codeload.github.com", handler.RequestedUris[1].Host);
        AssertEx.Equal("github:acme/skills", preview.SourceUri);

        AssertEx.Equal("github:acme/skills", harness.WrittenInput(nameof(IAgentSkillStore.CreateAsync)).SourceUri);
    }

    [Test]
    public async Task PreviewGitHub_RefusesARedirectOffTheHostAllowlist()
    {
        var handler = new QueuedHttpMessageHandler().EnqueueRedirect("https://evil.example.com/acme/skills/zip/HEAD");
        using var harness = new SkillImportHarness(handler);

        var exception = await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.PreviewGitHubRepositoryAsync("acme", "skills"));

        AssertEx.Contains(exception.Message, "allowlist");
        AssertEx.Equal(expected: 1, handler.RequestedUris.Count, "The off-allowlist hop must never be requested.");
    }

    [Test]
    [Arguments("", "skills")]
    [Arguments("acme", "")]
    [Arguments(".hidden", "skills")]
    [Arguments("acme", ".git")]
    [Arguments("acme/evil", "skills")]
    [Arguments("acme", "../../etc")]
    [Arguments("ac me", "skills")]
    [Arguments("https://evil.example.com", "skills")]
    public async Task PreviewGitHub_RejectsAMalformedSlugWithoutMakingARequest(string owner, string repository)
    {
        using var harness = new SkillImportHarness();

        await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.PreviewGitHubRepositoryAsync(owner, repository));

        AssertEx.Empty(harness.Handler.RequestedUris, "A malformed slug must be refused before any request is made.");
    }

    [Test]
    public async Task Commit_DefaultsToSkippingAConflictAndCanBeToldToReplace()
    {
        using var harness = new SkillImportHarness();
        harness.SeedExistingSkills("pdf-tools");
        var existingId = (await harness.Store.ListAsync()).Single().Id;

        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));
        AssertEx.True(preview.Skills.Single().ConflictsWithExistingSkill);

        var skipped = await harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        });
        AssertEx.Equal(SkillImportStatus.Skipped, skipped.Outcomes.Single().Status);
        await harness.Store.DidNotReceive().UpdateAsync(Arg.Any<Guid>(), Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());

        var replacePreview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));
        var replaced = await harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = replacePreview.Token,
            SkillNames = ["pdf-tools"],
            ConflictResolution = SkillImportConflictResolution.Replace,
            Acknowledged = true
        });

        AssertEx.Equal(SkillImportStatus.Replaced, replaced.Outcomes.Single().Status);
        await harness.Store.Received(1).UpdateAsync(existingId, Arg.Is<AgentSkillInput>(input => !input.Enabled && input.Origin == AgentSkillOrigin.Imported), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_ConsumesTheTokenSoTheSamePreviewCannotBeReplayed()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));

        await harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        });

        await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.CommitAsync(new SkillImportCommitRequest
            {
                Token = preview.Token,
                SkillNames = ["pdf-tools"],
                Acknowledged = true
            }));

        await harness.Store.Received(1).CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_RefusesASecondClaimWhileTheFirstIsPending_ButAllowsRetryAfterCancellation()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));
        var request = new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        };
        var pending = new TaskCompletionSource<IReadOnlyList<AgentSkillRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Store.ListAsync(Arg.Any<CancellationToken>()).Returns(pending.Task, Task.FromResult<IReadOnlyList<AgentSkillRecord>>([]));

        using var cancellation = new CancellationTokenSource();
        var first = harness.Service.CommitAsync(request, cancellation.Token);
        try
        {
            AssertEx.False(first.IsCompleted);
            _ = await AssertEx.ThrowsAsync<SkillImportException>(() => harness.Service.CommitAsync(request));
        }
        finally
        {
            await cancellation.CancelAsync();
            pending.SetCanceled(cancellation.Token);
            _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => first);
        }

        var result = await harness.Service.CommitAsync(request);
        AssertEx.Equal(SkillImportStatus.Imported, result.Outcomes.Single().Status);
        await harness.Store.Received(1).CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_WhenResourceReplacementFindsNoParent_DoesNotReportSuccessOrConsumeThePreview()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));
        var request = new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools"],
            Acknowledged = true
        };
        harness.Store.ReplaceResourcesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyList<AgentSkillResourceInput>>(), Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<IReadOnlyList<AgentSkillResourceRecord>?>(null), Task.FromResult<IReadOnlyList<AgentSkillResourceRecord>?>([]));

        _ = await AssertEx.ThrowsAsync<SkillImportException>(() => harness.Service.CommitAsync(request));
        var retry = await harness.Service.CommitAsync(request);
        AssertEx.Equal(SkillImportStatus.Imported, retry.Outcomes.Single().Status);
    }

    [Test]
    public async Task Commit_RejectsTheSameSkillTwiceInOneSelectionBeforeWriting()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));
        _ = await AssertEx.ThrowsAsync<SkillImportException>(() => harness.Service.CommitAsync(new SkillImportCommitRequest
        {
            Token = preview.Token,
            SkillNames = ["pdf-tools", "PDF-TOOLS"],
            Acknowledged = true
        }));

        await harness.Store.DidNotReceive().CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_RejectsASelectionThatIsNotInTheApprovedPreview()
    {
        using var harness = new SkillImportHarness();
        var preview = await harness.Service.PreviewMarkdownAsync(SkillImportFixtures.SkillMarkdown("pdf-tools"));

        // Commit replays the materialized payload only. A name the operator never saw cannot be smuggled in, and the
        // whole commit is refused before anything is written rather than partially applied.
        await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.CommitAsync(new SkillImportCommitRequest
            {
                Token = preview.Token,
                SkillNames = ["pdf-tools", "other-skill"],
                Acknowledged = true
            }));

        await harness.Store.DidNotReceive().CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Commit_RejectsAnUnknownToken()
    {
        using var harness = new SkillImportHarness();

        await AssertEx.ThrowsAsync<SkillImportException>(() =>
            harness.Service.CommitAsync(new SkillImportCommitRequest
            {
                Token = Guid.NewGuid(),
                SkillNames = ["pdf-tools"],
                Acknowledged = true
            }));

        await harness.Store.DidNotReceive().CreateAsync(Arg.Any<AgentSkillInput>(), Arg.Any<CancellationToken>());
    }
}
