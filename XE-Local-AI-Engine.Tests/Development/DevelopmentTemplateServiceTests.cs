namespace XE_Local_AI_Engine.Tests.Development;

using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.Workspace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Acceptance evidence for the materialization itself, asserted against a real Git repository on disk
///     rather than against a mock: every criterion here is a property of the produced directory, so a test that only
///     checked the service's return value would prove nothing about it.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class DevelopmentTemplateServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-development-template-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover temp tree is not worth failing a green run over.
            }
        }
    }

    [Test]
    public async Task CreateFromTemplate_ProducesAStandaloneRepositoryWithNoRemoteAndItsOwnIdentity()
    {
        var template = await CreateTemplateRepositoryAsync();
        var destination = Path.Combine(_root, "created", "MyProject");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        var store = Substitute.For<IDevelopmentTemplateStore>();
        var service = CreateService(template, store);

        var result = await service.CreateFromTemplateAsync(TemplateId, destination, "my-project", "main");

        _ = await store.Received(1).RegisterMaterializationAsync("my-project",
            destination,
            Arg.Is<DevelopmentTemplateSnapshot>(snapshot => snapshot.Id == TemplateId && snapshot.HostPath == template),
            result.TemplateCommit,
            Arg.Any<Action>(),
            Arg.Any<CancellationToken>());

        // A worktree's .git is a FILE pointing into its parent repository. A directory is what proves this is a
        // standalone repository whose object store the template cannot reach and vice versa.
        AssertEx.True(Directory.Exists(Path.Combine(destination, ".git")), "The materialized .git must be a directory.");
        AssertEx.False(File.Exists(Path.Combine(destination, ".git")), "The materialized .git must not be a worktree pointer file.");

        AssertEx.Equal(string.Empty, (await TestGit.RunAsync(destination, "remote")).Trim(),
            "Dropping .git must remove the inherited origin, so a stray push cannot land in the template.");

        // The four workspace invariants, as the engine will later evaluate them.
        AssertEx.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath((await TestGit.RunAsync(destination, "rev-parse", "--show-toplevel")).Trim())));
        AssertEx.Equal(Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)), ".git"),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath((await TestGit.RunAsync(destination, "rev-parse", "--git-common-dir")).Trim(), destination)));

        var head = (await TestGit.RunAsync(destination, "rev-parse", "--verify", "HEAD^{commit}")).Trim();
        AssertEx.Equal(head, (await TestGit.RunAsync(destination, "rev-parse", "--verify", "refs/heads/main^{commit}")).Trim(),
            "The base branch must resolve to the initial commit, because that is what the managed worktree is created from.");
        AssertEx.Equal("main", (await TestGit.RunAsync(destination, "symbolic-ref", "--short", "HEAD")).Trim());

        AssertEx.NotEqual(DevelopmentWorkspaceSecurity.RepositoryIdentityHash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(template))),
            DevelopmentWorkspaceSecurity.RepositoryIdentityHash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination))),
            "A project created from a template must not share the template's repository identity.");

        // The template's history must not come with it: exactly one commit, naming the template and its commit.
        AssertEx.Equal("1", (await TestGit.RunAsync(destination, "rev-list", "--count", "HEAD")).Trim());
        var message = (await TestGit.RunAsync(destination, "log", "-1", "--pretty=%s")).Trim();
        AssertEx.True(message.StartsWith("Initial commit from template fixture-template @ ", StringComparison.Ordinal), message);
        AssertEx.True(message.EndsWith(result.TemplateCommit, StringComparison.Ordinal), message);
        AssertEx.NotEqual(result.TemplateCommit, head, "The initial commit is a new commit, not the template's.");
    }

    [Test]
    public async Task CreateFromTemplate_CarriesTheTemplatesProfileImportIntoTheCreatedRepository()
    {
        var template = await CreateTemplateRepositoryAsync();
        var destination = Path.Combine(_root, "created", "WithProfile");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var service = CreateService(template);

        _ = await service.CreateFromTemplateAsync(TemplateId, destination, "with-profile", "main");

        // The created repository carries the template's .xe-dev/profile.json, so the project-creation import path — which reads
        // it from the registered repository root at project creation — resolves the template's declared profile.
        var import = DevelopmentCommandProfileImport.ReadOrNull(destination);
        AssertEx.NotNull(import, "The template's .xe-dev/profile.json must survive into the created repository.");
        AssertEx.Equal(DevelopmentCommandProfileCatalog.DotnetSlnx, import!.Document.ProfileId);
        AssertEx.Equal("Fixture.slnx", import.Document.BuildTarget);

        var profile = DevelopmentCommandProfileCatalog.Materialize(import.Document.ProfileId!,
            import.Document.BuildTarget,
            TemplateId.ToString(),
            import.Digest);
        AssertEx.Equal(DevelopmentCommandProfileCatalog.DotnetSlnx, profile.ProfileId);
        AssertEx.Equal(TemplateId.ToString(), profile.TemplateId);
        AssertEx.Equal(import.Digest, profile.ImportDigest);
    }

    [Test]
    public async Task CreateFromTemplate_RejectsADestinationInsideTheNodeDataDirectory()
    {
        var template = await CreateTemplateRepositoryAsync();
        var service = CreateService(template);

        // Node data is where the engine's managed worktrees and runtime state live. A user-created project is a
        // user artifact and must not be inside it.
        var destination = Path.Combine(NodeDataRoot(), "development", "sneaky");
        var failure = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "sneaky", "main"));
        AssertEx.True(failure.Message.Contains("node data", StringComparison.OrdinalIgnoreCase), failure.Message);
        AssertEx.False(Directory.Exists(destination));
    }

    [Test]
    public async Task CreateFromTemplate_RejectsANonEmptyDestinationAndLeavesItUntouched()
    {
        var template = await CreateTemplateRepositoryAsync();
        var service = CreateService(template);
        var destination = Path.Combine(_root, "occupied");
        Directory.CreateDirectory(destination);
        await File.WriteAllTextAsync(Path.Combine(destination, "keep.txt"), "existing");

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "occupied", "main"));
        AssertEx.Equal("existing", await File.ReadAllTextAsync(Path.Combine(destination, "keep.txt")));
    }

    [Test]
    public async Task CreateFromTemplate_RejectsAnUnsafeBaseBranch()
    {
        var template = await CreateTemplateRepositoryAsync();
        var service = CreateService(template);
        var destination = Path.Combine(_root, "unsafe-branch");

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "unsafe", "--upload-pack=touch"));
        AssertEx.False(Directory.Exists(destination));
    }

    [Test]
    public async Task CreateFromTemplate_RemovesTheDirectoryItCreatedWhenRegistrationFails()
    {
        var template = await CreateTemplateRepositoryAsync();
        var destination = Path.Combine(_root, "created", "DoomedProject");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var service = CreateService(template, beforePublish: static () => throw new DevelopmentWorkspaceSecurityException("Registration rejected."));

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "doomed", "main"));

        // A half-materialized tree left behind would register as a repository on the next attempt and silently carry
        // whatever the failed run produced.
        AssertEx.False(Directory.Exists(destination), "A failed materialization must not leave its directory behind.");
    }

    [Test]
    public async Task CreateFromTemplate_FailedRegistrationPreservesAnExistingEmptyDestination()
    {
        var template = await CreateTemplateRepositoryAsync();
        var directory = Directory.CreateDirectory(Path.Combine(_root, "empty"));
        var service = CreateService(template, beforePublish: static () => throw new DevelopmentWorkspaceSecurityException("Registration rejected."));

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, directory.FullName, "failed", "main"));

        AssertEx.True(Directory.Exists(directory.FullName));
        AssertEx.False(directory.EnumerateFileSystemInfos().Any());
    }

    [Test]
    public async Task CreateFromTemplate_PreservesAnEmptyDirectoryAndReportsTheClonedCommit()
    {
        var template = await CreateTemplateRepositoryAsync();
        var destination = Directory.CreateDirectory(Path.Combine(_root, "existing")).FullName;
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, ownerOnly);
        }

        var service = CreateService(template);
        var result = await service.CreateFromTemplateAsync(TemplateId, destination, "existing", "main");

        AssertEx.Equal((await TestGit.RunAsync(template, "rev-parse", "HEAD")).Trim(), result.TemplateCommit);
        AssertEx.Equal("template v2", await File.ReadAllTextAsync(Path.Combine(destination, "README.md")));
        AssertEx.Equal("1", (await TestGit.RunAsync(destination, "rev-list", "--count", "HEAD")).Trim());
        AssertEx.Equal(string.Empty, (await TestGit.RunAsync(destination, "status", "--porcelain")).Trim());
        if (!OperatingSystem.IsWindows())
        {
            AssertEx.Equal(ownerOnly, File.GetUnixFileMode(destination));
        }
    }

    [Test]
    public async Task CreateFromTemplate_RejectsALinkedParentBeforeCloning()
    {
        SymlinkSupport.EnsureSupported();
        var template = await CreateTemplateRepositoryAsync();
        var actual = Directory.CreateDirectory(Path.Combine(_root, "actual"));
        var link = Directory.CreateSymbolicLink(Path.Combine(_root, "parent"), actual.FullName);
        var destination = Path.Combine(link.FullName, "child");
        var service = CreateService(template);

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "linked", "main"));
        AssertEx.False(actual.EnumerateFileSystemInfos().Any());
    }

    [Test]
    public async Task UnbornTemplate_IsUnavailableUntilItsFirstCommit()
    {
        var template = Directory.CreateDirectory(Path.Combine(_root, "template")).FullName;
        _ = await TestGit.RunAsync(template, "init", "--initial-branch=main");
        var service = CreateService(template);

        AssertEx.Equal("Unavailable", (await service.AddTemplateAsync("fixture-template", template)).Availability);
        AssertEx.Equal("Unavailable", (await service.ListTemplatesAsync()).Single().Availability);
        var destination = Path.Combine(_root, "unborn");
        _ = await AssertEx.ThrowsAsync<DevelopmentTemplateMaterializationException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "unborn", "main"));
        AssertEx.False(Directory.Exists(destination));

        _ = await CreateTemplateRepositoryAsync();
        AssertEx.Equal("Available", (await service.ListTemplatesAsync()).Single().Availability);
    }

    [Test]
    public async Task CreateFromTemplate_AnEntryAddedDuringRegistrationSurvives()
    {
        var template = await CreateTemplateRepositoryAsync();
        var destination = Directory.CreateDirectory(Path.Combine(_root, "concurrent")).FullName;
        var marker = Path.Combine(destination, "README.md");
        var service = CreateService(template, beforePublish: () => File.WriteAllText(marker, "operator content"));

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "concurrent", "main"));
        AssertEx.Equal(marker, Directory.EnumerateFileSystemEntries(destination).Single());
        AssertEx.Equal("operator content", await File.ReadAllTextAsync(marker));
    }

    [Test]
    public async Task CreateFromTemplate_RejectsRelativeSegmentsBeforeNormalizingThePath()
    {
        var template = await CreateTemplateRepositoryAsync();
        var service = CreateService(template);
        var destination = Path.Combine(_root, "template", "..", "relative");

        _ = await AssertEx.ThrowsAsync<SelectedFolderValidationException>(() => service.CreateFromTemplateAsync(TemplateId, destination, "relative", "main"));
        AssertEx.False(Directory.Exists(Path.Combine(_root, "relative")));
    }

    [Test]
    public async Task CreateFromTemplate_RejectsReservedSelectedFolderAliases()
    {
        var template = await CreateTemplateRepositoryAsync();
        var service = CreateService(template);
        var destination = Path.Combine(_root, "reserved");

        _ = await AssertEx.ThrowsAsync<SelectedFolderValidationException>(() => service.CreateFromTemplateAsync(TemplateId, destination, " Attachments ", "main"));
        AssertEx.False(Directory.Exists(destination));
    }

    private static readonly Guid TemplateId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private string NodeDataRoot() =>
        Path.Combine(_root, "nodedata");

    private DevelopmentTemplateService CreateService(string templateRoot, IDevelopmentTemplateStore? store = null, Action? beforePublish = null)
    {
        Directory.CreateDirectory(NodeDataRoot());
        var template = new DevelopmentTemplateSnapshot
        {
            Id = TemplateId,
            Alias = "fixture-template",
            HostPath = templateRoot,
            CreatedAtUtc = 0,
            Version = 1
        };
        store ??= Substitute.For<IDevelopmentTemplateStore>();
        store.GetAsync(TemplateId, Arg.Any<CancellationToken>()).Returns(template);
        store.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            template
        });
        store.AddAsync(template.Alias, templateRoot, Arg.Any<CancellationToken>()).Returns(template);
        store.RegisterMaterializationAsync(Arg.Any<string>(), Arg.Any<string>(), template, Arg.Any<string>(), Arg.Any<Action>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 beforePublish?.Invoke();
                 call.Arg<Action>()();
                 return Guid.NewGuid();
             });
        return new DevelopmentTemplateService(store, new FakeNodeDataDirectory(NodeDataRoot()), Options.Create(new DevelopmentOptions()));
    }

    /// <summary>
    ///     A real Git repository standing in for a template. Deliberately not <c>XE-Framework</c>: that repository does
    ///     not restore at HEAD (NU1903 on a pinned transitive package), and this test is about clone, identity and
    ///     registration rather than about building the result.
    /// </summary>
    private async Task<string> CreateTemplateRepositoryAsync()
    {
        var templateRoot = Path.Combine(_root, "template");
        Directory.CreateDirectory(Path.Combine(templateRoot, ".xe-dev"));
        await File.WriteAllTextAsync(Path.Combine(templateRoot, "Fixture.slnx"), "<Solution />");
        await File.WriteAllTextAsync(Path.Combine(templateRoot, "README.md"), "template");
        await File.WriteAllTextAsync(Path.Combine(templateRoot, ".xe-dev", "profile.json"),
            """{"profileId":"dotnet-slnx","buildTarget":"Fixture.slnx"}""");

        _ = await TestGit.RunAsync(templateRoot, "init", "--initial-branch=main");
        _ = await TestGit.RunAsync(templateRoot, "config", "user.email", "template@example.invalid");
        _ = await TestGit.RunAsync(templateRoot, "config", "user.name", "Template Fixture");
        _ = await TestGit.RunAsync(templateRoot, "add", "-A", "--", ".");
        _ = await TestGit.RunAsync(templateRoot, "commit", "-m", "template baseline");

        // A template is a living repository with real history; one more commit makes "the commit sha is the version"
        // observable rather than incidental.
        await File.WriteAllTextAsync(Path.Combine(templateRoot, "README.md"), "template v2");
        _ = await TestGit.RunAsync(templateRoot, "commit", "-am", "template second commit");
        return templateRoot;
    }
}
