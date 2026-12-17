namespace XE_Local_AI_Engine.Client.Endpoints.Common;

public static partial class LocalApiRoutes
{
    public static class Swarms
    {
        public const string Root = "swarms";
        public const string ById = "swarms/{workspaceId}";
        public const string Templates = "swarms/templates";
        public const string Template = "swarms/templates/{templateId}/versions/{version}";
        public const string Commands = "swarms/{workspaceId}/commands";
        public const string Events = "swarms/{workspaceId}/events";
        public const string Upload = "swarms/{workspaceId}/sources/{operationId}/{expectedVersion}";
        public const string Fact = "swarms/{workspaceId}/facts/{factId}/versions/{version}";
        public const string Part = "swarms/{workspaceId}/sources/{sourceId}/parts/{index}";
        public const string Memory = "swarms/{workspaceId}/memory/{participantId}";
        public const string Round = "swarms/{workspaceId}/rounds/{ordinal}";
        public const string Artifact = "swarms/{workspaceId}/revisions/{revisionId}";
        public const string Hub = "/api/local/v1/swarms/hub";
    }
}
