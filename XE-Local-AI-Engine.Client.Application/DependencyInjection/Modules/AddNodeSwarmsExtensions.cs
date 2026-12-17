namespace XE_Local_AI_Engine.Client.DependencyInjection.Modules;

using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Services.Swarms;

internal static class AddNodeSwarmsExtensions
{
    public static IHostApplicationBuilder AddNodeSwarms(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton(new SwarmPrivileges
        {
            Enabled = true,
            Automatic = true,
            ComputeEnabled = OperatingSystem.IsLinux(),
            AllowSummaries = builder.Configuration.GetValue<bool>("Swarms:AllowReasoningSummaries")
        });
        builder.Services.AddScoped<SwarmStore>();
        builder.Services.AddScoped<SwarmTemplates>();
        builder.Services.AddScoped<SwarmBindings>();
        builder.Services.AddScoped<SwarmArtifacts>();
        builder.Services.AddScoped<SwarmKnowledge>();
        builder.Services.AddScoped<SwarmMemory>();
        builder.Services.AddScoped<SwarmSources>();
        builder.Services.AddScoped<SwarmFacts>();
        builder.Services.AddScoped<SwarmTools>();
        builder.Services.AddScoped<SwarmEffects>();
        builder.Services.AddScoped<SwarmService>();
        builder.Services.AddScoped<SwarmTurns>();
        builder.Services.AddScoped<SwarmTurnRunner>();
        builder.Services.AddSingleton<SwarmSignals>();
        builder.Services.AddHostedService<SwarmSupervisor>();
        return builder;
    }
}
