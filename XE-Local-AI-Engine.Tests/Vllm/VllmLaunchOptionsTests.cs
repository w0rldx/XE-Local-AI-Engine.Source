namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmFacetRig;
using OS = TUnit.Core.Enums.OS;

/// <summary>The vLLM launch-options facet over an added model in a real store (<see cref="VllmFacetRig" />): the edit path, its verification effect and the automatic GPU share.</summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmLaunchOptionsTests
{
    private static readonly string CustomId = VllmCustomModelDefinition.DeriveId(CustomRepo);

    [Test]
    public async Task AChangedOption_ClearsTheVerification_AndWarns_WhileAnUnchangedSetKeepsIt()
    {
        await using var rig = await AddedAndVerifiedAsync();
        var current = await rig.Options.GetAsync(CustomId, CancellationToken.None);

        var unchanged = await rig.Options.SetAsync(CustomId, current, CancellationToken.None);

        AssertEx.Empty(unchanged.Errors);
        AssertEx.Empty(unchanged.Warnings);
        AssertEx.True((await rig.Verification.GetAsync(CustomId, CancellationToken.None)).Verified, "An unchanged set cleared the verification.");

        var context = current.Values[VllmLaunchOptions.MaxModelLen].WholeNumber!.Value / 2;
        var changed = await rig.Options.SetAsync(CustomId, With(current, VllmLaunchOptions.MaxModelLen, new LaunchOptionValue
        {
            WholeNumber = context
        }), CancellationToken.None);

        AssertEx.Empty(changed.Errors);
        AssertEx.Contains(changed.Warnings.Single().Message, "no longer verified");
        AssertEx.False((await rig.Verification.GetAsync(CustomId, CancellationToken.None)).Verified);
        AssertEx.Equal<long?>(context, (await rig.Options.GetAsync(CustomId, CancellationToken.None)).Values[VllmLaunchOptions.MaxModelLen].WholeNumber);
    }

    [Test]
    public async Task TheGpuMemoryShare_RoundTripsBetweenAutomaticAndExplicit_AndResetMakesItAutomatic()
    {
        await using var rig = await AddedAndVerifiedAsync();
        var automatic = await rig.Options.GetAsync(CustomId, CancellationToken.None);
        AssertEx.False(automatic.Values.ContainsKey(VllmLaunchOptions.GpuMemoryGiB), "An inspected model starts with the estimate.");

        AssertEx.Empty((await rig.Options.SetAsync(CustomId, With(automatic, VllmLaunchOptions.GpuMemoryGiB, new LaunchOptionValue
        {
            DecimalNumber = 3.0
        }), CancellationToken.None)).Errors);
        var explicitShare = await rig.Options.GetAsync(CustomId, CancellationToken.None);

        AssertEx.Equal<double?>(3.0, explicitShare.Values[VllmLaunchOptions.GpuMemoryGiB].DecimalNumber);

        AssertEx.Empty((await rig.Options.SetAsync(CustomId, automatic, CancellationToken.None)).Errors);
        AssertEx.False((await rig.Options.GetAsync(CustomId, CancellationToken.None)).Values.ContainsKey(VllmLaunchOptions.GpuMemoryGiB));

        AssertEx.Empty((await rig.Options.SetAsync(CustomId, explicitShare, CancellationToken.None)).Errors);
        await rig.Options.ResetAsync(CustomId, CancellationToken.None);
        var reset = await rig.Options.GetAsync(CustomId, CancellationToken.None);
        AssertEx.False(reset.Values.ContainsKey(VllmLaunchOptions.GpuMemoryGiB));
        AssertEx.Equal(automatic.Values[VllmLaunchOptions.MaxModelLen].WholeNumber, reset.Values[VllmLaunchOptions.MaxModelLen].WholeNumber);
    }

    [Test]
    public async Task AnUnknownKey_AWrongChoice_AndAMissingRequiredValue_AreRefused_AndNothingChanges()
    {
        await using var rig = await AddedAndVerifiedAsync();
        var current = await rig.Options.GetAsync(CustomId, CancellationToken.None);
        var values = new Dictionary<string, LaunchOptionValue>(current.Values, StringComparer.Ordinal)
        {
            ["threads"] = new()
            {
                WholeNumber = 2
            },
            [VllmLaunchOptions.ToolParser] = new()
            {
                Choice = "--trust-remote-code"
            }
        };
        _ = values.Remove(VllmLaunchOptions.MaxNumSeqs);

        var refused = await rig.Options.SetAsync(CustomId, new LaunchOptionValues
        {
            Values = values
        }, CancellationToken.None);

        AssertEx.Equal("max-num-seqs,threads,tool-parser", string.Join(',', refused.Errors.Select(static error => error.Key).Order(StringComparer.Ordinal)));
        AssertEx.True((await rig.Verification.GetAsync(CustomId, CancellationToken.None)).Verified);
    }

    /// <summary>A value in the wrong kind's member is refused, never read as the automatic value: the explicit share and the verification stay.</summary>
    [Test]
    public async Task AValueOfTheWrongKind_IsRefused_AndKeepsTheSettingAndTheVerification()
    {
        await using var rig = await AddedAndVerifiedAsync();
        var automatic = await rig.Options.GetAsync(CustomId, CancellationToken.None);
        AssertEx.Empty((await rig.Options.SetAsync(CustomId, With(automatic, VllmLaunchOptions.GpuMemoryGiB, new LaunchOptionValue
        {
            DecimalNumber = 3.0
        }), CancellationToken.None)).Errors);
        await VllmCoordinatorHarness.VerifyAsync(rig.Store, CustomId);
        var explicitShare = await rig.Options.GetAsync(CustomId, CancellationToken.None);

        var refused = await rig.Options.SetAsync(CustomId, With(explicitShare, VllmLaunchOptions.GpuMemoryGiB, new LaunchOptionValue
        {
            WholeNumber = 3
        }), CancellationToken.None);

        AssertEx.Equal(VllmLaunchOptions.GpuMemoryGiB, refused.Errors.Single().Key);
        AssertEx.Equal<double?>(3.0, (await rig.Options.GetAsync(CustomId, CancellationToken.None)).Values[VllmLaunchOptions.GpuMemoryGiB].DecimalNumber);
        AssertEx.True((await rig.Verification.GetAsync(CustomId, CancellationToken.None)).Verified, "A refused write cleared the verification.");
    }

    [Test]
    public async Task ACatalogModel_IsListedNotEditable_AndASetIsRefused()
    {
        await using var rig = await CreateAsync();

        var values = await rig.Options.GetAsync(Curated.Id, CancellationToken.None);
        var refused = await rig.Options.SetAsync(Curated.Id, values, CancellationToken.None);

        AssertEx.False(values.Editable);
        AssertEx.Equal<double?>(Curated.GpuMemoryGiB, values.Values[VllmLaunchOptions.GpuMemoryGiB].DecimalNumber);
        AssertEx.Contains(refused.Errors.Single().Message, "catalog model");
    }

    private static async Task<VllmFacetRig> AddedAndVerifiedAsync()
    {
        var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        var added = await rig.Artifacts.AddAsync(new RuntimeAddRequest
        {
            Repo = inspection.Repo,
            Revision = inspection.Revision,
            ManifestDigest = inspection.ManifestDigest,
            ConfirmedDownloadBytes = inspection.Variants.Single().SizeBytes,
            ConfirmUnverifiedPublisher = true
        }, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Started, added.Outcome, added.Message);
        await rig.WaitForDownloadAsync(CustomId);
        await VllmCoordinatorHarness.VerifyAsync(rig.Store, CustomId);
        return rig;
    }

    private static LaunchOptionValues With(LaunchOptionValues values, string key, LaunchOptionValue value) =>
        new()
        {
            Values = new Dictionary<string, LaunchOptionValue>(values.Values, StringComparer.Ordinal)
            {
                [key] = value
            }
        };
}
