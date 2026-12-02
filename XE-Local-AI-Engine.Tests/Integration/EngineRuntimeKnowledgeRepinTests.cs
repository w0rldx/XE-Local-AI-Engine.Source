namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Endpoints.NodeSettings.V1;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A kept knowledge base whose pin is the pre-routing-id bare name (PLAN 5 A3a item 5): the operator re-pins the same
///     model by its routing id and the kept vectors stay current, with no document re-embedded.
/// </summary>
/// <remarks>
///     The document is uploaded through the real endpoint and indexed by the host's own ingestion service (the ingestion
///     worker is a hosted service the test host removes); the re-pin goes through the real settings PUT.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeKnowledgeRepinTests
{
    private const string EmbedKey = "nomic-embed-text-v1.5:Q8_0";

    private const string EmbedModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + EmbedKey;

    private const string DocumentsRoute = "/api/local/v1/knowledge-base/documents";

    private const string SearchRoute = "/api/local/v1/knowledge-base/search";

    [Test]
    public async Task RePinningTheSameModelByItsRoutingId_KeepsTheVectorIdentity_AndReembedsNothing()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([EmbedKey],
            gatewayOptions: new FakeOpenAiGatewayOptions
            {
                Models = FakeGatewayLocalModelProvider.DefaultModels,
                AllowUnlistedModels = true,
                EchoPrefix = FakeGatewayLocalModelProvider.EchoPrefix,

                // Wide enough for the Matryoshka transform, as a real embedder is.
                EmbeddingDimensions = 768
            });
        using var client = host.Factory.CreateClient();
        var documentId = await UploadAsync(host, client);
        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            AssertEx.Equal(KnowledgeIngestionRunOutcome.Completed,
                await scope.ServiceProvider.GetRequiredService<IKnowledgeIngestionService>().RunAsync(documentId, CancellationToken.None));
        }

        using var indexed = await ListAsync(host, client);
        AssertEx.Equal("Indexed", Document(indexed, documentId).GetProperty("status").GetString());

        // The vector stamp is the artifact key, the bytes a node stamped before routing ids, never the routing id.
        AssertEx.Equal(EmbedKey, Document(indexed, documentId).GetProperty("embeddingModel").GetString());
        var identityBeforeRepin = await VectorIdentityAsync(host, documentId);
        AssertEx.True(identityBeforeRepin.StartsWith(EmbedKey + "@", StringComparison.Ordinal), identityBeforeRepin);

        // Kept data: the pin as a node stored it before routing ids. It routes nothing, and is not replaced on its own.
        var settings = host.Factory.Services.GetRequiredService<INodeSettingsStore>();
        _ = await settings.UpdateAsync(static stored => stored with
        {
            KnowledgeEmbeddingModelName = EmbedKey
        }, CancellationToken.None);
        var embeddingsBeforeRepin = EmbeddingRequests(host);

        using (var save = await host.SendAsync(client, HttpMethod.Put, "/api/local/v1/node-settings",
                   NodeSettingsRequestContent.Create(new SaveNodeSettingsRequest
                   {
                       KnowledgeEmbeddingModelName = EmbedModel
                   })))
        {
            AssertEx.Equal(HttpStatusCode.OK, save.StatusCode, await save.Content.ReadAsStringAsync());
        }

        AssertEx.Equal(EmbedModel, (await settings.LoadAsync(CancellationToken.None)).KnowledgeEmbeddingModelName);
        using var repinned = await ListAsync(host, client);
        AssertEx.False(repinned.RootElement.GetProperty("hasStaleDocuments").GetBoolean(), repinned.RootElement.GetRawText());
        AssertEx.False(Document(repinned, documentId).GetProperty("staleModel").GetBoolean());
        AssertEx.Equal("Indexed", Document(repinned, documentId).GetProperty("status").GetString());
        AssertEx.Equal(EmbedKey, Document(repinned, documentId).GetProperty("embeddingModel").GetString());
        AssertEx.Equal(identityBeforeRepin, await VectorIdentityAsync(host, documentId));
        AssertEx.Equal(embeddingsBeforeRepin, EmbeddingRequests(host), "A re-pin of the same model re-embeds no document.");

        // The kept vectors answer a search under the new pin: one query embedding, the document's own chunk back.
        using var search = await host.SendAsync(client, HttpMethod.Post, SearchRoute, JsonContent.Create(new
        {
            query = "routing ids keep their vectors",
            limit = 5
        }));
        var body = await search.Content.ReadAsStringAsync();
        AssertEx.Equal(HttpStatusCode.OK, search.StatusCode, body);
        using var hits = JsonDocument.Parse(body);
        AssertEx.Empty(hits.RootElement.GetProperty("degradations").EnumerateArray().ToArray(), body);
        AssertEx.True(hits.RootElement.GetProperty("results").EnumerateArray().Any(hit => hit.GetProperty("documentId").GetGuid() == documentId), body);
        AssertEx.Equal(embeddingsBeforeRepin + 1, EmbeddingRequests(host), "The search embeds its query only.");
    }

    private static async Task<Guid> UploadAsync(EngineRuntimeTestHost host, HttpClient client)
    {
#pragma warning disable CA2000 // MultipartFormDataContent owns the part content and disposes it when the `using form` scope ends.
        using var form = new MultipartFormDataContent
        {
            {
                new ByteArrayContent(Encoding.UTF8.GetBytes("# Routing ids\n\nKept vectors keep their identity when the same model is re-pinned by its routing id.\n")), "file", "routing-ids.md"
            }
        };
#pragma warning restore CA2000
        using var response = await host.SendAsync(client, HttpMethod.Post, DocumentsRoute, form);
        var body = await response.Content.ReadAsStringAsync();
        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, body);
        using var uploaded = JsonDocument.Parse(body);
        return uploaded.RootElement.GetProperty("documentId").GetGuid();
    }

    private static Task<JsonDocument> ListAsync(EngineRuntimeTestHost host, HttpClient client)
    {
        return host.GetJsonAsync(client, DocumentsRoute);
    }

    private static JsonElement Document(JsonDocument listing, Guid documentId)
    {
        return listing.RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("documentId").GetGuid() == documentId);
    }

    private static async Task<string> VectorIdentityAsync(EngineRuntimeTestHost host, Guid documentId)
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NodeChatDbContext>()
                          .Database.SqlQuery<string>($"SELECT vector_identity AS \"Value\" FROM knowledge_documents WHERE document_id = {documentId}")
                          .SingleAsync();
    }

    private static int EmbeddingRequests(EngineRuntimeTestHost host)
    {
        return host.Gateway.RecordedRequests.Count(static request => request.Path.EndsWith("/embeddings", StringComparison.Ordinal));
    }
}
