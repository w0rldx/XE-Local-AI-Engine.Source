namespace XE_Local_AI_Engine.Client.Services.Images;

using XE_Local_AI_Engine.Providers.Abstractions.Image;

/// <summary>
///     Shape rules for an image-model file-set, enforced before a multi-gigabyte download is started.
/// </summary>
/// <remarks>
///     <c>ImageServerArgumentBuilder</c> needs a diffusion model and emits one flag per role.
///     Parts from different repositories share a directory and must keep distinct file paths.
/// </remarks>
public static class ImageModelFileSetRules
{
    /// <summary>
    ///     Returns the first violation's operator-facing message, or <see langword="null" /> when the set is usable.
    /// </summary>
    public static string? Validate(IReadOnlyList<ImageModelPartRequest> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);

        if (parts.All(static part => part.Role != ImageModelPartRole.Diffusion))
        {
            return "The file-set must include a diffusion part.";
        }

        // A Diffusers-layout component or shard downloads fine and then kills sd-server at load ("get sd version from file failed").
        if (parts.Any(static part => part.Role == ImageModelPartRole.Diffusion && ImageWeightLayout.IsUnloadableDiffusionFile(part.FileName)))
        {
            return ImageWeightLayout.DiffusersLayoutUnsupportedMessage;
        }

        var duplicateRole = parts.GroupBy(static part => part.Role).FirstOrDefault(static group => group.Count() > 1);

        if (duplicateRole is not null)
        {
            return $"The file-set declares the '{duplicateRole.Key}' part more than once.";
        }

        return ImageWeightLayout.HasConflictingFiles(parts.Select(static part => part.FileName))
            ? ImageWeightLayout.ConflictingFilesMessage
            : null;
    }
}
