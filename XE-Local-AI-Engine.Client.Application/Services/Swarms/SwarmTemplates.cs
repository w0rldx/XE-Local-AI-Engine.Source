namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;

public sealed class SwarmTemplates
{
    private readonly SwarmStore _store;
    private readonly SwarmBindings _bindings;

    public SwarmTemplates(SwarmStore store, SwarmBindings bindings)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(bindings);
        _store = store;
        _bindings = bindings;
    }

    public async Task<IReadOnlyList<SwarmTemplateDetail>> ListAsync(Guid ownerId, int offset, CancellationToken cancellationToken)
    {
        if (offset < 0)
        {
            throw new SwarmValidationException("Invalid template offset.");
        }

        var rows = await _store.TemplatesAsync(ownerId, offset, cancellationToken);
        return [.. rows.Select(Detail)];
    }

    public async Task<SwarmTemplateDetail> SaveAsync(Guid ownerId, SwarmTemplateWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var setup = request.Setup;
        var expected = request.ExpectedVersion == "0" ? 0 : Version(request.ExpectedVersion);
        if (request.Id.HasValue != (expected != 0) || setup?.Roles is not { Count: >= 1 and <= SwarmAssignments.MaxParticipants })
        {
            throw new SwarmValidationException("Review the template version and choose between one and eight roles.");
        }

        _ = SwarmAssignments.Text(setup.Name, 100);
        _ = SwarmBudgets.Validate(setup.Budget);
        var earlier = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<KeyValuePair<Guid, int>>();
        foreach (var role in setup.Roles)
        {
            if (role?.ReadFrom is null || role.ReadFrom.Count > SwarmAssignments.MaxInputs
                                       || role.ReadFrom.Distinct(StringComparer.Ordinal).Count() != role.ReadFrom.Count
                                       || role.ReadFrom.Any(key => !earlier.Contains(key)) || role.DefinitionId.HasValue != role.DefinitionVersion.HasValue
                                       || !ReasoningEffortNormalizer.IsValid(role.ReasoningEffort))
            {
                throw new SwarmValidationException("Review the role definitions, reasoning effort and connections to earlier roles.");
            }

            var label = SwarmAssignments.Text(role.Label, 60);
            if (label != role.Label || earlier.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                throw new SwarmValidationException("Use distinct role names without surrounding whitespace.");
            }

            _ = earlier.Add(label);
            _ = SwarmAssignments.Text(role.Objective, 1500);
            _ = SwarmBudgets.Validate(role.Budget);
            if (role.DefinitionId is { } id)
            {
                var definition = await _bindings.DefinitionAsync(id, role.DefinitionVersion, null, cancellationToken);
                definitions.Add(KeyValuePair.Create(definition.Id, definition.Version));
            }
        }

        var saved = await _store.ChangeTemplateAsync(ownerId, request.Id, expected, JsonSerializer.SerializeToUtf8Bytes(setup), definitions, cancellationToken);
        return Detail(saved!);
    }

    public async Task DeleteAsync(Guid ownerId, Guid templateId, string version, CancellationToken cancellationToken)
    {
        _ = await _store.ChangeTemplateAsync(ownerId, templateId, Version(version), null, [], cancellationToken);
    }

    internal static long Version(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0
            ? version
            : throw new SwarmValidationException("A current template version is required.");

    private static SwarmTemplateDetail Detail(SwarmTemplateSnapshot row) =>
        new()
        {
            Id = row.Id,
            Version = row.Version.ToString(CultureInfo.InvariantCulture),
            UpdatedAtUtc = row.UpdatedAtUtc,
            Setup = JsonSerializer.Deserialize<SwarmTemplateSetup>(row.SetupJson.Span) ?? throw new InvalidDataException("Invalid template.")
        };
}
