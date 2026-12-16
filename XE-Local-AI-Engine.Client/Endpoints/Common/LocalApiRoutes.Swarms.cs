namespace XE_Local_AI_Engine.Client.Endpoints.Common;

public static partial class LocalApiRoutes
{
    public static class Swarms
    {
        public const string Root = "swarms";
        public const string ById = "swarms/{workspaceId}";
        public const string Commands = "swarms/{workspaceId}/commands";
        public const string Events = "swarms/{workspaceId}/events";
        public const string Artifact = "swarms/{workspaceId}/revisions/{revisionId}";
        public const string Hub = "/api/local/v1/swarms/hub";
    }
}
