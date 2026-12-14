namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Sqlite;
using XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>
///     Raw-SQL cohort monitor over the node-local chat database, computed on read — there is no snapshot table.
/// </summary>
/// <remarks>
///     Mirrors <see cref="FeedbackInsightsStore" />: parameterized ADO over the scoped
///     <see cref="NodeChatDbContext" /> connection rather than EF entity materialization, because the aggregate
///     touches only plaintext columns and spans every conversation for the agent, so the per-conversation write key on
///     the persistence writer is irrelevant to it.
/// </remarks>
public sealed class PlaybookMonitorStore : IPlaybookMonitorStore
{
    private const string RatingDown = "down";

    private readonly NodeChatDbContext _dbContext;

    public PlaybookMonitorStore(NodeChatDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        _dbContext = dbContext;
    }

    public async Task<CohortComparison> GetCohortComparisonAsync(Guid agentDefinitionId, long enabledAtUtc, string? toolScope, CancellationToken cancellationToken = default)
    {
        var connection = _dbContext.Database.GetDbConnection();
        await OpenIfNeededAsync(connection, cancellationToken);

        return toolScope is null
            ? await ReadOverallAsync(connection, agentDefinitionId, enabledAtUtc, cancellationToken)
            : await ReadByToolAsync(connection, agentDefinitionId, enabledAtUtc, toolScope, cancellationToken);
    }

    private static async Task<CohortComparison> ReadOverallAsync(DbConnection connection, Guid agentDefinitionId, long enabledAtUtc, CancellationToken cancellationToken)
    {
        // Conditional aggregation splits the two windows in a single pass: <enabledAt is "before", the rest is "after".
        // Probe membership from each vote. A join can scan every message even when almost none were rated.
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT
                                  SUM(CASE WHEN f.created_at_utc < $enabled_at THEN 1 ELSE 0 END) AS before_total,
                                  SUM(CASE WHEN f.created_at_utc < $enabled_at AND f.rating = $down THEN 1 ELSE 0 END) AS before_down,
                                  SUM(CASE WHEN f.created_at_utc >= $enabled_at THEN 1 ELSE 0 END) AS after_total,
                                  SUM(CASE WHEN f.created_at_utc >= $enabled_at AND f.rating = $down THEN 1 ELSE 0 END) AS after_down
                              FROM message_feedback f
                              JOIN conversations c ON c.conversation_id = f.conversation_id
                              WHERE c.agent_definition_id = $agent_id AND c.purged = 0
                                AND EXISTS (SELECT 1 FROM messages m WHERE m.message_id = f.message_id AND m.conversation_id = f.conversation_id);
                              """;
        AddParameter(command, "$agent_id", agentDefinitionId);
        AddParameter(command, "$enabled_at", enabledAtUtc);
        AddParameter(command, "$down", RatingDown);

        return await ReadComparisonAsync(command, cancellationToken);
    }

    private static async Task<CohortComparison> ReadByToolAsync(DbConnection connection, Guid agentDefinitionId, long enabledAtUtc, string toolScope, CancellationToken cancellationToken)
    {
        // Facet path: restrict to conversations that recorded a tool_events row for the scoped tool. tool_events has no message link, so attribution is
        // conversation-level — COUNT(DISTINCT message_id) keeps a tool used many times in a conversation from inflating each rated message beyond one.
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT
                                  COUNT(DISTINCT CASE WHEN f.created_at_utc < $enabled_at THEN f.message_id END) AS before_total,
                                  COUNT(DISTINCT CASE WHEN f.created_at_utc < $enabled_at AND f.rating = $down THEN f.message_id END) AS before_down,
                                  COUNT(DISTINCT CASE WHEN f.created_at_utc >= $enabled_at THEN f.message_id END) AS after_total,
                                  COUNT(DISTINCT CASE WHEN f.created_at_utc >= $enabled_at AND f.rating = $down THEN f.message_id END) AS after_down
                              FROM message_feedback f
                              JOIN conversations c ON c.conversation_id = f.conversation_id
                              JOIN tool_events te ON te.conversation_id = c.conversation_id
                              WHERE c.agent_definition_id = $agent_id AND c.purged = 0 AND te.tool_name = $tool_name
                                AND EXISTS (SELECT 1 FROM messages m WHERE m.message_id = f.message_id AND m.conversation_id = f.conversation_id);
                              """;
        AddParameter(command, "$agent_id", agentDefinitionId);
        AddParameter(command, "$enabled_at", enabledAtUtc);
        AddParameter(command, "$down", RatingDown);
        AddParameter(command, "$tool_name", toolScope);

        return await ReadComparisonAsync(command, cancellationToken);
    }

    private static async Task<CohortComparison> ReadComparisonAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new CohortComparison
            {
                BeforeTotal = 0,
                BeforeDown = 0,
                AfterTotal = 0,
                AfterDown = 0
            };
        }

        // SUM over no rows yields SQL NULL; the aggregate-row read coalesces each column to 0.
        return new CohortComparison
        {
            BeforeTotal = ReadCount(reader, ordinal: 0),
            BeforeDown = ReadCount(reader, ordinal: 1),
            AfterTotal = ReadCount(reader, ordinal: 2),
            AfterDown = ReadCount(reader, ordinal: 3)
        };
    }

    private static int ReadCount(DbDataReader reader, int ordinal)
    {
        // GetValue yields DBNull.Value for a SQL NULL, so the null check needs no separate (blocking) IsDBNull probe.
        var value = reader.GetValue(ordinal);
        return value is DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static Task OpenIfNeededAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        // Open-if-needed AND apply the shared WAL/busy_timeout/synchronous pragmas on the open.
        return NodeSqlitePragmas.OpenAndConfigureAsync(connection, cancellationToken);
    }

    private static void AddParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
