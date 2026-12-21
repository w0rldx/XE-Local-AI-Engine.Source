namespace XE_Local_AI_Engine.Providers.Strata.Contracts;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Strata.Implementation;

/// <summary>Exact GGUF and derived tree pairs tested with this Control ABI. GGUF names and architecture tags alone cannot qualify an arbitrary repack.</summary>
public sealed class StrataRecipe
{
    private readonly StrataTree _tree = new();

    private StrataRecipe(string wireId, string artifactKey, string name, string source, long sourceBytes, string output, int files, long bytes)
    {
        WireId = wireId;
        ArtifactKey = artifactKey;
        Name = name;
        SourceSha256 = source;
        SourceBytes = sourceBytes;
        TreeSha256 = output;
        Files = files;
        DerivedBytes = bytes;
        StorageKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{StrataProfile.RecipeAbi}/{source}/{output}")));
    }

    public static StrataRecipe Qwen36 { get; } = new("xe-q36", "Qwen3.6-35B-A3B-UD-Q4_K_M", "Qwen3.6 35B A3B · UD-Q4_K_M",
        "ac0e2c1189e055faa36eff361580e79c5bd6f8e76bffb4ce547f167d53e31a61", 22134528992,
        "dd24d5d2dd60f6662d4f8aed7dc891b673c4728b43810c2a1689073a8eaedb8f", 5, 9843846);

    public static StrataRecipe Qwen4 { get; } = new("xe-q4", "Qwen4-35B-A3B-UD-Q4_K_M", "Qwen4 35B A3B · UD-Q4_K_M",
        "fbf94e8f0e216dc5dabb9e630b3f35b754569e8cf44e5c15d6e51bfd9eac5953", 35184586912,
        "e0335a9d9f79de7ae7aef6542d8f23f52015ebef7a6f903fc55f3c78b2adaee2", 12, 23890270764);

    public static IReadOnlyList<StrataRecipe> All { get; } = [Qwen36, Qwen4];
    public string WireId { get; }

    public string Name { get; }

    // Routing stays readable and stable when the recipe or its derived files change.
    public string ArtifactKey { get; }
    public string StorageKey { get; }
    public string SourceSha256 { get; }
    public long SourceBytes { get; }
    public long DerivedBytes { get; }
    public string TreeSha256 { get; }
    public long PreparationDiskBytes => (this == Qwen4 ? 54L : 2L) << 30;
    public long PreparationRamBytes => (this == Qwen4 ? 8L : 4L) << 30;
    public long RequiredVramBytes => (this == Qwen4 ? 25088L : 27392L) << 20;
    public const int DefaultContext = 16384;
    public IReadOnlyList<int> Contexts => this == Qwen4 ? [4096, DefaultContext, 32768, 65536, 131072] : [4096, DefaultContext, 32768];
    public int MaxContext => Contexts[^1];
    private int Files { get; }

    public static StrataRecipe? Find(string artifactKey) =>
        All.FirstOrDefault(recipe => recipe.ArtifactKey == artifactKey);

    public bool SupportsContext(int context) =>
        Contexts.Contains(context);

    public bool OwnsOutput(string relativePath, bool interrupted)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = interrupted && relativePath.EndsWith(".tmp", StringComparison.Ordinal) ? relativePath[..^4] : relativePath;
        return path is "pack/tokenizer/chat_template.jinja" or "pack/tokenizer/merges.txt" or "pack/tokenizer/token_type.json"
                   or "pack/tokenizer/tokenizer.json" or "pack/tokenizer/vocab.json"
               || this == Qwen4 && path is "trunk40.gguf" or "profile.bin" or "pack/compat-bf16.json" or "pack/conversions.json"
                   or "pack/dense.bin" or "pack/index.txt" or "pack/native_experts.txt";
    }

    public Task VerifyAsync(string directory, bool force, CancellationToken ct) =>
        _tree.VerifyAsync(directory, Files, DerivedBytes, TreeSha256, force, ct);
}
