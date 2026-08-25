using System.Text.Json;
using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Domain;
using Npgsql;

namespace FactLineage.Cloud.Api.Infrastructure;

public sealed class PostgresMemoryRepository(NpgsqlDataSource dataSource) : IMemoryRepository, IIndexingWorkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string CurrentMemoryColumns = """
        SELECT m.id, m.project_id, m.type, m.title, v.version, v.summary,
             v.details::text, v.code_references::text, v.content_text, v.created_by, v.created_at, v.actor_id
        FROM memories m
        JOIN memory_versions v ON v.memory_id = m.id AND v.version = m.current_version
        """;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS projects (
                id UUID PRIMARY KEY,
                name TEXT NOT NULL UNIQUE,
                repository_url TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                deletion_requested_at TIMESTAMPTZ NULL,
                deletion_requested_by_actor_id TEXT NULL
            );
            ALTER TABLE projects ADD COLUMN IF NOT EXISTS deletion_requested_at TIMESTAMPTZ NULL;
            ALTER TABLE projects ADD COLUMN IF NOT EXISTS deletion_requested_by_actor_id TEXT NULL;
            CREATE TABLE IF NOT EXISTS project_members (
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                actor_id TEXT NOT NULL,
                role TEXT NOT NULL CHECK (role IN ('owner', 'editor', 'reader')),
                added_by_actor_id TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (project_id, actor_id)
            );
            CREATE TABLE IF NOT EXISTS project_activity_counters (
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                bucket_start TIMESTAMPTZ NOT NULL,
                memories_reported BIGINT NOT NULL DEFAULT 0 CHECK (memories_reported >= 0),
                memories_revised BIGINT NOT NULL DEFAULT 0 CHECK (memories_revised >= 0),
                searches BIGINT NOT NULL DEFAULT 0 CHECK (searches >= 0),
                feedback_submitted BIGINT NOT NULL DEFAULT 0 CHECK (feedback_submitted >= 0),
                updated_at TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (project_id, bucket_start)
            );
            ALTER TABLE project_activity_counters ADD COLUMN IF NOT EXISTS memories_revised BIGINT NOT NULL DEFAULT 0;
            CREATE TABLE IF NOT EXISTS memories (
                id UUID PRIMARY KEY,
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                type TEXT NOT NULL,
                title TEXT NOT NULL,
                current_version INTEGER NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                deleted_at TIMESTAMPTZ NULL,
                deleted_by_actor_id TEXT NULL,
                deletion_reason TEXT NULL
            );
            ALTER TABLE memories ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ NULL;
            ALTER TABLE memories ADD COLUMN IF NOT EXISTS deleted_by_actor_id TEXT NULL;
            ALTER TABLE memories ADD COLUMN IF NOT EXISTS deletion_reason TEXT NULL;
            CREATE TABLE IF NOT EXISTS memory_versions (
                id UUID PRIMARY KEY,
                memory_id UUID NOT NULL REFERENCES memories(id) ON DELETE CASCADE,
                version INTEGER NOT NULL,
                summary TEXT NOT NULL,
                details JSONB NOT NULL,
                code_references JSONB NOT NULL,
                content_text TEXT NOT NULL,
                created_by TEXT NOT NULL,
                actor_id TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                UNIQUE(memory_id, version)
            );
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS actor_id TEXT NULL;
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS indexing_status TEXT NOT NULL DEFAULT 'pending';
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS indexing_attempts INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS indexing_next_attempt_at TIMESTAMPTZ NOT NULL DEFAULT NOW();
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS indexing_lease_until TIMESTAMPTZ NULL;
            ALTER TABLE memory_versions ADD COLUMN IF NOT EXISTS indexing_last_error TEXT NULL;
            CREATE TABLE IF NOT EXISTS memory_feedback (
                id UUID PRIMARY KEY,
                memory_version_id UUID NOT NULL REFERENCES memory_versions(id) ON DELETE CASCADE,
                actor_id TEXT NOT NULL,
                sentiment TEXT NOT NULL CHECK (sentiment IN ('useful', 'not_useful')),
                reason TEXT NOT NULL CHECK (reason IN ('useful', 'incorrect', 'stale', 'irrelevant', 'missing_evidence')),
                comment TEXT NULL,
                search_query TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL,
                CHECK ((sentiment = 'useful' AND reason = 'useful') OR
                       (sentiment = 'not_useful' AND reason IN ('incorrect', 'stale', 'irrelevant', 'missing_evidence'))),
                UNIQUE(memory_version_id, actor_id)
            );
            CREATE INDEX IF NOT EXISTS ix_memories_project_type ON memories(project_id, type);
            CREATE INDEX IF NOT EXISTS ix_memories_project_normalized_title
                ON memories(project_id, lower(btrim(title)))
                WHERE deleted_at IS NULL;
            CREATE INDEX IF NOT EXISTS ix_project_members_actor ON project_members(actor_id);
            CREATE INDEX IF NOT EXISTS ix_memory_feedback_version_reason ON memory_feedback(memory_version_id, reason);
            CREATE INDEX IF NOT EXISTS ix_memory_versions_pending_indexing
                ON memory_versions(indexing_next_attempt_at)
                WHERE indexing_status = 'pending';
            CREATE INDEX IF NOT EXISTS ix_memory_versions_pending_deletion
                ON memory_versions(indexing_next_attempt_at)
                WHERE indexing_status = 'delete_pending';
            INSERT INTO project_activity_counters
                (project_id, bucket_start, memories_reported, searches, feedback_submitted, updated_at)
            SELECT project_id, date_trunc('hour', created_at), COUNT(*), 0, 0, NOW()
            FROM memories
            GROUP BY project_id, date_trunc('hour', created_at)
            ON CONFLICT (project_id, bucket_start) DO UPDATE SET
                memories_reported = GREATEST(project_activity_counters.memories_reported, EXCLUDED.memories_reported),
                updated_at = NOW();
            INSERT INTO project_activity_counters
                (project_id, bucket_start, memories_revised, updated_at)
            SELECT m.project_id, date_trunc('hour', v.created_at), COUNT(*), NOW()
            FROM memory_versions v
            JOIN memories m ON m.id = v.memory_id
            WHERE v.version > 1
            GROUP BY m.project_id, date_trunc('hour', v.created_at)
            ON CONFLICT (project_id, bucket_start) DO UPDATE SET
                memories_revised = GREATEST(project_activity_counters.memories_revised, EXCLUDED.memories_revised),
                updated_at = NOW();
            """;
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken)
    {
        var project = new ProjectRecord(Guid.NewGuid(), request.Name, request.RepositoryUrl, DateTimeOffset.UtcNow);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var projectCommand = new NpgsqlCommand("""
                INSERT INTO projects (id, name, repository_url, created_at)
                VALUES ($1, $2, $3, $4);
                """, connection, transaction))
            {
                projectCommand.Parameters.AddWithValue(project.Id);
                projectCommand.Parameters.AddWithValue(project.Name);
                projectCommand.Parameters.AddWithValue((object?)project.RepositoryUrl ?? DBNull.Value);
                projectCommand.Parameters.AddWithValue(project.CreatedAt);
                await projectCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var memberCommand = new NpgsqlCommand("""
                INSERT INTO project_members (project_id, actor_id, role, added_by_actor_id, created_at, updated_at)
                VALUES ($1, $2, 'owner', $2, $3, $3);
                """, connection, transaction))
            {
                memberCommand.Parameters.AddWithValue(project.Id);
                memberCommand.Parameters.AddWithValue(actorId);
                memberCommand.Parameters.AddWithValue(project.CreatedAt);
                await memberCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DomainException("PROJECT_ALREADY_EXISTS", $"Project '{request.Name}' already exists.");
        }

        return project;
    }

    public async Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT id, name, repository_url, created_at FROM projects WHERE deletion_requested_at IS NULL ORDER BY name;");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var projects = new List<ProjectRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            projects.Add(new ProjectRecord(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3)));
        }

        return projects;
    }

    public async Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        DateTimeOffset requestedAt;
        string requestedByActorId;
        bool deletionAlreadyRequested;
        await using (var read = new NpgsqlCommand("""
            SELECT deletion_requested_at, deletion_requested_by_actor_id
            FROM projects
            WHERE id = $1
            FOR UPDATE;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue(projectId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
            }

            deletionAlreadyRequested = !reader.IsDBNull(0);
            requestedAt = deletionAlreadyRequested ? reader.GetFieldValue<DateTimeOffset>(0) : DateTimeOffset.UtcNow;
            requestedByActorId = reader.IsDBNull(1) ? actorId : reader.GetString(1);
        }

        await using (var projectUpdate = new NpgsqlCommand("""
            UPDATE projects
            SET deletion_requested_at = COALESCE(deletion_requested_at, $2),
                deletion_requested_by_actor_id = COALESCE(deletion_requested_by_actor_id, $3)
            WHERE id = $1;
            """, connection, transaction))
        {
            projectUpdate.Parameters.AddWithValue(projectId);
            projectUpdate.Parameters.AddWithValue(requestedAt);
            projectUpdate.Parameters.AddWithValue(requestedByActorId);
            await projectUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var memoryUpdate = new NpgsqlCommand("""
            UPDATE memories
            SET deleted_at = COALESCE(deleted_at, $2),
                deleted_by_actor_id = COALESCE(deleted_by_actor_id, $3),
                deletion_reason = COALESCE(deletion_reason, 'Project deletion')
            WHERE project_id = $1;
            """, connection, transaction))
        {
            memoryUpdate.Parameters.AddWithValue(projectId);
            memoryUpdate.Parameters.AddWithValue(requestedAt);
            memoryUpdate.Parameters.AddWithValue(requestedByActorId);
            await memoryUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        int memoriesPending;
        await using (var versionUpdate = new NpgsqlCommand("""
            UPDATE memory_versions v
            SET indexing_status = 'delete_pending',
                indexing_next_attempt_at = $2,
                indexing_lease_until = NULL,
                indexing_last_error = NULL
            FROM memories m
            WHERE m.project_id = $1
              AND v.memory_id = m.id
                            AND v.version = m.current_version
                            AND ($3 = FALSE OR v.indexing_status <> 'complete');
            """, connection, transaction))
        {
            versionUpdate.Parameters.AddWithValue(projectId);
            versionUpdate.Parameters.AddWithValue(requestedAt);
                        versionUpdate.Parameters.AddWithValue(deletionAlreadyRequested);
            memoriesPending = await versionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        var status = memoriesPending == 0 ? "complete" : "pending";
        if (memoriesPending == 0)
        {
            await using var delete = new NpgsqlCommand("DELETE FROM projects WHERE id = $1;", connection, transaction);
            delete.Parameters.AddWithValue(projectId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ProjectDeletionResult(projectId, requestedAt, requestedByActorId, memoriesPending, status);
    }

    public async Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT p.id, p.name, p.repository_url, p.created_at,
                     (SELECT COUNT(*)::bigint FROM memories m WHERE m.project_id = p.id AND m.deleted_at IS NULL),
                   COALESCE(SUM(c.memories_reported), 0)::bigint,
                     COALESCE(SUM(c.memories_revised), 0)::bigint,
                     COALESCE(SUM(c.searches), 0)::bigint,
                     COALESCE(SUM(c.feedback_submitted), 0)::bigint
            FROM projects p
            LEFT JOIN project_activity_counters c
              ON c.project_id = p.id AND c.bucket_start >= $1 AND c.bucket_start < $2
                        WHERE p.deletion_requested_at IS NULL
            GROUP BY p.id, p.name, p.repository_url, p.created_at
            ORDER BY p.name;
            """);
        command.Parameters.AddWithValue(from);
        command.Parameters.AddWithValue(to);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var summaries = new List<ProjectActivitySummary>();
        while (await reader.ReadAsync(cancellationToken))
        {
            summaries.Add(new ProjectActivitySummary(
                new ProjectRecord(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetFieldValue<DateTimeOffset>(3)),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8)));
        }

        return summaries;
    }

    public async Task IncrementSearchCountAsync(Guid projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await IncrementActivityCounterAsync(connection, null, projectId, occurredAt, ProjectActivityMetric.Searches, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryTitleMatch>> FindMemoriesByTitleAsync(Guid projectId, string title, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT m.id, m.project_id, m.type, m.title, v.version, v.summary, v.created_at
            FROM memories m
            JOIN memory_versions v ON v.memory_id = m.id AND v.version = m.current_version
            WHERE m.project_id = $1
              AND lower(btrim(m.title)) = lower($2)
              AND m.deleted_at IS NULL
            ORDER BY m.created_at, m.id;
            """);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(title);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var matches = new List<MemoryTitleMatch>();
        while (await reader.ReadAsync(cancellationToken))
        {
            matches.Add(new MemoryTitleMatch(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return matches;
    }

    public async Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await EnsureProjectExistsAsync(connection, transaction, projectId, cancellationToken);
        var memoryId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;

        await using (var memoryCommand = new NpgsqlCommand("""
            INSERT INTO memories (id, project_id, type, title, current_version, created_at)
            VALUES ($1, $2, $3, $4, 1, $5);
            """, connection, transaction))
        {
            memoryCommand.Parameters.AddWithValue(memoryId);
            memoryCommand.Parameters.AddWithValue(projectId);
            memoryCommand.Parameters.AddWithValue(request.Type);
            memoryCommand.Parameters.AddWithValue(request.Title);
            memoryCommand.Parameters.AddWithValue(createdAt);
            await memoryCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertVersionAsync(connection, transaction, memoryId, 1, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, actorId, createdAt, cancellationToken);
        await IncrementActivityCounterAsync(connection, transaction, projectId, createdAt, ProjectActivityMetric.MemoriesReported, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MemoryRecord(memoryId, projectId, request.Type, request.Title, 1, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, createdAt, actorId);
    }

    public async Task<MemoryRecord> ReviseMemoryAsync(Guid memoryId, ReviseMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid projectId;
        string type;
        string title;
        int version;
        string? reporterActorId;
        await using (var read = new NpgsqlCommand("""
            SELECT m.project_id, m.type, m.title, m.current_version, first_version.actor_id
            FROM memories m
            JOIN memory_versions first_version ON first_version.memory_id = m.id AND first_version.version = 1
            WHERE m.id = $1 AND m.deleted_at IS NULL
            FOR UPDATE OF m;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue(memoryId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
            }

            projectId = reader.GetGuid(0);
            type = reader.GetString(1);
            title = reader.GetString(2);
            version = reader.GetInt32(3) + 1;
            reporterActorId = reader.IsDBNull(4) ? null : reader.GetString(4);
        }

        var isReporter = string.Equals(reporterActorId, actorId, StringComparison.Ordinal);
        var canEditProject = await HasProjectRoleAsync(connection, transaction, projectId, actorId, ["owner", "editor"], cancellationToken);
        if (!isReporter && !canEditProject && !isGlobalAdministrator)
        {
            throw new DomainException("MEMORY_REVISE_FORBIDDEN", "Only the original reporter, a project owner or editor, or a global FactLineage administrator can revise this memory.");
        }

        var createdAt = DateTimeOffset.UtcNow;
        await InsertVersionAsync(connection, transaction, memoryId, version, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, actorId, createdAt, cancellationToken);
        await using (var update = new NpgsqlCommand("UPDATE memories SET current_version = $1 WHERE id = $2;", connection, transaction))
        {
            update.Parameters.AddWithValue(version);
            update.Parameters.AddWithValue(memoryId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await IncrementActivityCounterAsync(connection, transaction, projectId, createdAt, ProjectActivityMetric.MemoriesRevised, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MemoryRecord(memoryId, projectId, type, title, version, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, createdAt, actorId);
    }

    public async Task<MemoryDeletionResult> DeleteMemoryAsync(Guid memoryId, string actorId, bool isGlobalAdministrator, string? reason, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid projectId;
        int version;
        string? reporterActorId;
        await using (var read = new NpgsqlCommand("""
            SELECT m.project_id, m.current_version, v.actor_id
            FROM memories m
            JOIN memory_versions v ON v.memory_id = m.id AND v.version = 1
            WHERE m.id = $1 AND m.deleted_at IS NULL
            FOR UPDATE OF m;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue(memoryId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
            }

            projectId = reader.GetGuid(0);
            version = reader.GetInt32(1);
            reporterActorId = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        var isReporter = string.Equals(reporterActorId, actorId, StringComparison.Ordinal);
        var isProjectOwner = await HasProjectRoleAsync(connection, transaction, projectId, actorId, ["owner"], cancellationToken);
        if (!isReporter && !isProjectOwner && !isGlobalAdministrator)
        {
            throw new DomainException("MEMORY_DELETE_FORBIDDEN", "Only the original reporter, a project owner, or a global FactLineage administrator can delete this memory.");
        }

        var deletedAt = DateTimeOffset.UtcNow;
        await using (var memoryUpdate = new NpgsqlCommand("""
            UPDATE memories
            SET deleted_at = $2,
                deleted_by_actor_id = $3,
                deletion_reason = $4
            WHERE id = $1;
            """, connection, transaction))
        {
            memoryUpdate.Parameters.AddWithValue(memoryId);
            memoryUpdate.Parameters.AddWithValue(deletedAt);
            memoryUpdate.Parameters.AddWithValue(actorId);
            memoryUpdate.Parameters.AddWithValue((object?)reason ?? DBNull.Value);
            await memoryUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var versionUpdate = new NpgsqlCommand("""
            UPDATE memory_versions
            SET indexing_status = 'delete_pending',
                indexing_next_attempt_at = $2,
                indexing_lease_until = NULL,
                indexing_last_error = NULL
            WHERE memory_id = $1 AND version = $3;
            """, connection, transaction))
        {
            versionUpdate.Parameters.AddWithValue(memoryId);
            versionUpdate.Parameters.AddWithValue(deletedAt);
            versionUpdate.Parameters.AddWithValue(version);
            await versionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new MemoryDeletionResult(memoryId, deletedAt, actorId, reason, "pending");
    }

    public async Task<MemoryRecord?> GetMemoryAsync(Guid memoryId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"{CurrentMemoryColumns} WHERE m.id = $1 AND m.deleted_at IS NULL;");
        command.Parameters.AddWithValue(memoryId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadMemory(reader) : null;
    }

    public async Task<IReadOnlyList<MemoryRecord>> GetMemoriesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken)
    {
        if (memoryIds.Count == 0) return [];
        await using var command = dataSource.CreateCommand($"{CurrentMemoryColumns} WHERE m.id = ANY($1) AND m.deleted_at IS NULL;");
        command.Parameters.AddWithValue(memoryIds.ToArray());
        return await ReadMemoriesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryRecord>> ListCurrentMemoriesAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"{CurrentMemoryColumns} WHERE m.deleted_at IS NULL;");
        return await ReadMemoriesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<IndexingWorkItem>> ClaimAsync(int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH candidates AS (
                SELECT v.id
                FROM memory_versions v
                JOIN memories m ON m.id = v.memory_id AND m.current_version = v.version
                  WHERE ((v.indexing_status = 'pending' AND m.deleted_at IS NULL)
                      OR (v.indexing_status = 'delete_pending' AND m.deleted_at IS NOT NULL))
                  AND v.indexing_next_attempt_at <= NOW()
                  AND (v.indexing_lease_until IS NULL OR v.indexing_lease_until <= NOW())
                ORDER BY v.indexing_next_attempt_at, v.created_at
                FOR UPDATE OF v SKIP LOCKED
                LIMIT $1
            ), claimed AS (
                UPDATE memory_versions v
                SET indexing_lease_until = NOW() + $2,
                    indexing_attempts = v.indexing_attempts + 1
                FROM candidates c
                WHERE v.id = c.id
                RETURNING v.id, v.indexing_attempts
            )
                 SELECT m.id, m.project_id, m.type, m.title, v.version, v.summary,
                     v.details::text, v.code_references::text, v.content_text, v.created_by, v.created_at, v.actor_id,
                     c.indexing_attempts, v.indexing_status
                 FROM memories m
                 JOIN memory_versions v ON v.memory_id = m.id AND v.version = m.current_version
            JOIN claimed c ON c.id = v.id
            ORDER BY v.created_at;
            """);
        command.Parameters.AddWithValue(batchSize);
        command.Parameters.AddWithValue(leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var workItems = new List<IndexingWorkItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var action = reader.GetString(13) == "delete_pending" ? IndexingWorkAction.Delete : IndexingWorkAction.Upsert;
            workItems.Add(new IndexingWorkItem(ReadMemory(reader), reader.GetInt32(12), action));
        }

        return workItems;
    }

    public async Task CompleteAsync(Guid memoryId, int version, IndexingWorkAction action, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (action == IndexingWorkAction.Delete)
        {
            await using var projectLock = new NpgsqlCommand("""
                SELECT p.id
                FROM projects p
                JOIN memories m ON m.project_id = p.id
                WHERE m.id = $1 AND p.deletion_requested_at IS NOT NULL
                FOR UPDATE OF p;
                """, connection, transaction);
            projectLock.Parameters.AddWithValue(memoryId);
            await projectLock.ExecuteScalarAsync(cancellationToken);
        }

        await using (var completedVersionUpdate = new NpgsqlCommand("""
            UPDATE memory_versions v
            SET indexing_status = 'complete',
                indexing_lease_until = NULL,
                indexing_last_error = NULL
            FROM memories m
            WHERE v.memory_id = $1 AND v.version = $2
              AND m.id = v.memory_id
                AND m.current_version = v.version
                AND (($3 = 'upsert' AND m.deleted_at IS NULL)
                    OR ($3 = 'delete' AND m.deleted_at IS NOT NULL));
            """, connection, transaction))
        {
            completedVersionUpdate.Parameters.AddWithValue(memoryId);
            completedVersionUpdate.Parameters.AddWithValue(version);
            completedVersionUpdate.Parameters.AddWithValue(action == IndexingWorkAction.Delete ? "delete" : "upsert");
            await completedVersionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var currentVersionUpdate = new NpgsqlCommand("""
              UPDATE memory_versions current_version
              SET indexing_status = CASE WHEN m.deleted_at IS NULL THEN 'pending' ELSE 'delete_pending' END,
                 indexing_next_attempt_at = NOW(),
                 indexing_lease_until = NULL
              FROM memories m
              WHERE m.id = $1
                AND current_version.memory_id = m.id
                AND current_version.version = m.current_version
                    AND current_version.indexing_status = 'complete'
                AND (m.current_version <> $2
                    OR ($3 = 'upsert' AND m.deleted_at IS NOT NULL));
            """, connection, transaction))
        {
            currentVersionUpdate.Parameters.AddWithValue(memoryId);
            currentVersionUpdate.Parameters.AddWithValue(version);
            currentVersionUpdate.Parameters.AddWithValue(action == IndexingWorkAction.Delete ? "delete" : "upsert");
            await currentVersionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        if (action == IndexingWorkAction.Delete)
        {
            await using var projectDelete = new NpgsqlCommand("""
                DELETE FROM projects p
                WHERE p.id = (SELECT project_id FROM memories WHERE id = $1)
                  AND p.deletion_requested_at IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM memories m
                      JOIN memory_versions v ON v.memory_id = m.id AND v.version = m.current_version
                      WHERE m.project_id = p.id AND v.indexing_status <> 'complete'
                  );
                """, connection, transaction);
            projectDelete.Parameters.AddWithValue(memoryId);
            await projectDelete.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RetryAsync(Guid memoryId, int version, DateTimeOffset nextAttemptAt, string error, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var retriedVersionUpdate = new NpgsqlCommand("""
            UPDATE memory_versions v
            SET indexing_status = CASE WHEN m.deleted_at IS NULL THEN 'pending' ELSE 'delete_pending' END,
                indexing_next_attempt_at = $3,
                indexing_lease_until = NULL,
                indexing_last_error = $4
            FROM memories m
            WHERE v.memory_id = $1 AND v.version = $2 AND m.id = v.memory_id;
            """, connection, transaction))
        {
            retriedVersionUpdate.Parameters.AddWithValue(memoryId);
            retriedVersionUpdate.Parameters.AddWithValue(version);
            retriedVersionUpdate.Parameters.AddWithValue(nextAttemptAt);
            retriedVersionUpdate.Parameters.AddWithValue(error);
            await retriedVersionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var currentVersionUpdate = new NpgsqlCommand("""
                        UPDATE memory_versions current_version
                        SET indexing_status = CASE WHEN m.deleted_at IS NULL THEN 'pending' ELSE 'delete_pending' END,
                                indexing_next_attempt_at = LEAST(current_version.indexing_next_attempt_at, $3),
                                indexing_lease_until = NULL
                        FROM memories m
                        WHERE m.id = $1
                            AND current_version.memory_id = m.id
                            AND current_version.version = m.current_version
                              AND current_version.indexing_status = 'complete'
                            AND (m.current_version <> $2 OR m.deleted_at IS NOT NULL);
            """, connection, transaction))
        {
            currentVersionUpdate.Parameters.AddWithValue(memoryId);
            currentVersionUpdate.Parameters.AddWithValue(version);
            currentVersionUpdate.Parameters.AddWithValue(nextAttemptAt);
            await currentVersionUpdate.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, MemoryFeedbackRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var versionContext = await GetVersionContextAsync(connection, transaction, memoryId, version, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await using (var command = new NpgsqlCommand("""
            INSERT INTO memory_feedback
                (id, memory_version_id, actor_id, sentiment, reason, comment, search_query, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $8)
            ON CONFLICT (memory_version_id, actor_id) DO UPDATE SET
                sentiment = EXCLUDED.sentiment,
                reason = EXCLUDED.reason,
                comment = EXCLUDED.comment,
                search_query = EXCLUDED.search_query,
                updated_at = EXCLUDED.updated_at;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(Guid.NewGuid());
            command.Parameters.AddWithValue(versionContext.VersionId);
            command.Parameters.AddWithValue(actorId);
            command.Parameters.AddWithValue(request.Sentiment);
            command.Parameters.AddWithValue(request.Reason);
            command.Parameters.AddWithValue((object?)request.Comment ?? DBNull.Value);
            command.Parameters.AddWithValue((object?)request.SearchQuery ?? DBNull.Value);
            command.Parameters.AddWithValue(now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await IncrementActivityCounterAsync(connection, transaction, versionContext.ProjectId, now, ProjectActivityMetric.FeedbackSubmitted, cancellationToken);
        var summary = await GetFeedbackSummaryAsync(connection, transaction, memoryId, version, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MemoryFeedbackResult(memoryId, version, request.Sentiment, request.Reason, request.Comment, now, summary);
    }

    public async Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var versionId = await GetVersionIdAsync(connection, transaction, memoryId, version, cancellationToken);
        await using (var command = new NpgsqlCommand("DELETE FROM memory_feedback WHERE memory_version_id = $1 AND actor_id = $2;", connection, transaction))
        {
            command.Parameters.AddWithValue(versionId);
            command.Parameters.AddWithValue(actorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var summary = await GetFeedbackSummaryAsync(connection, transaction, memoryId, version, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return summary;
    }

    public async Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(Guid memoryId, int version, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await GetFeedbackSummaryAsync(connection, null, memoryId, version, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>> GetCurrentFeedbackSummariesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken)
    {
        if (memoryIds.Count == 0) return new Dictionary<Guid, MemoryFeedbackSummary>();
        await using var command = dataSource.CreateCommand("""
            SELECT m.id, v.version,
                   (COUNT(f.id) FILTER (WHERE f.sentiment = 'useful'))::int,
                   (COUNT(f.id) FILTER (WHERE f.sentiment = 'not_useful'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'incorrect'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'stale'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'irrelevant'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'missing_evidence'))::int
            FROM memories m
            JOIN memory_versions v ON v.memory_id = m.id AND v.version = m.current_version
            LEFT JOIN memory_feedback f ON f.memory_version_id = v.id
            WHERE m.id = ANY($1)
            GROUP BY m.id, v.version;
            """);
        command.Parameters.AddWithValue(memoryIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var summaries = new Dictionary<Guid, MemoryFeedbackSummary>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var summary = ReadFeedbackSummary(reader);
            summaries[summary.MemoryId] = summary;
        }

        return summaries;
    }

    private static async Task EnsureProjectExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM projects WHERE id = $1 AND deletion_requested_at IS NULL);", connection, transaction);
        command.Parameters.AddWithValue(projectId);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
        }
    }

    private static async Task<bool> HasProjectRoleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string actorId,
        string[] roles,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(
                SELECT 1
                FROM project_members
                WHERE project_id = $1 AND actor_id = $2 AND role = ANY($3)
            );
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(roles);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<Guid> GetVersionIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid memoryId, int version, CancellationToken cancellationToken) =>
        (await GetVersionContextAsync(connection, transaction, memoryId, version, cancellationToken)).VersionId;

    private static async Task<MemoryVersionContext> GetVersionContextAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid memoryId, int version, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT v.id, m.project_id
            FROM memory_versions v
            JOIN memories m ON m.id = v.memory_id
            WHERE v.memory_id = $1 AND v.version = $2 AND m.deleted_at IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue(memoryId);
        command.Parameters.AddWithValue(version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainException("MEMORY_VERSION_NOT_FOUND", $"Memory '{memoryId}' version '{version}' was not found.");
        }

        return new MemoryVersionContext(reader.GetGuid(0), reader.GetGuid(1));
    }

    private static async Task IncrementActivityCounterAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid projectId,
        DateTimeOffset occurredAt,
        ProjectActivityMetric metric,
        CancellationToken cancellationToken)
    {
        var column = metric switch
        {
            ProjectActivityMetric.MemoriesReported => "memories_reported",
            ProjectActivityMetric.MemoriesRevised => "memories_revised",
            ProjectActivityMetric.Searches => "searches",
            ProjectActivityMetric.FeedbackSubmitted => "feedback_submitted",
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
        var utc = occurredAt.ToUniversalTime();
        var bucketStart = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO project_activity_counters
                (project_id, bucket_start, {column}, updated_at)
            SELECT $1, $2, 1, $3
            WHERE EXISTS (SELECT 1 FROM projects WHERE id = $1)
            ON CONFLICT (project_id, bucket_start) DO UPDATE SET
                {column} = project_activity_counters.{column} + 1,
                updated_at = EXCLUDED.updated_at;
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(bucketStart);
        command.Parameters.AddWithValue(utc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid memoryId,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT v.memory_id, v.version,
                   (COUNT(f.id) FILTER (WHERE f.sentiment = 'useful'))::int,
                   (COUNT(f.id) FILTER (WHERE f.sentiment = 'not_useful'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'incorrect'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'stale'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'irrelevant'))::int,
                   (COUNT(f.id) FILTER (WHERE f.reason = 'missing_evidence'))::int
            FROM memory_versions v
            JOIN memories m ON m.id = v.memory_id
            LEFT JOIN memory_feedback f ON f.memory_version_id = v.id
            WHERE v.memory_id = $1 AND v.version = $2 AND m.deleted_at IS NULL
            GROUP BY v.memory_id, v.version;
            """, connection, transaction);
        command.Parameters.AddWithValue(memoryId);
        command.Parameters.AddWithValue(version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainException("MEMORY_VERSION_NOT_FOUND", $"Memory '{memoryId}' version '{version}' was not found.");
        }

        return ReadFeedbackSummary(reader);
    }

    private static MemoryFeedbackSummary ReadFeedbackSummary(NpgsqlDataReader reader)
    {
        var incorrectCount = reader.GetInt32(4);
        var staleCount = reader.GetInt32(5);
        var missingEvidenceCount = reader.GetInt32(7);
        return new MemoryFeedbackSummary(
            reader.GetGuid(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            incorrectCount,
            staleCount,
            reader.GetInt32(6),
            missingEvidenceCount,
            incorrectCount + staleCount + missingEvidenceCount > 0);
    }

    private static async Task InsertVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid memoryId,
        int version,
        string summary,
        JsonElement? details,
        IReadOnlyList<CodeReference> references,
        string contentText,
        string agentName,
        string actorId,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO memory_versions
                (id, memory_id, version, summary, details, code_references, content_text, created_by, actor_id, created_at)
            VALUES ($1, $2, $3, $4, $5::jsonb, $6::jsonb, $7, $8, $9, $10);
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(memoryId);
        command.Parameters.AddWithValue(version);
        command.Parameters.AddWithValue(summary);
        command.Parameters.AddWithValue(details?.GetRawText() ?? "null");
        command.Parameters.AddWithValue(JsonSerializer.Serialize(references, JsonOptions));
        command.Parameters.AddWithValue(contentText);
        command.Parameters.AddWithValue(agentName);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(createdAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<MemoryRecord>> ReadMemoriesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var memories = new List<MemoryRecord>();
        while (await reader.ReadAsync(cancellationToken)) memories.Add(ReadMemory(reader));
        return memories;
    }

    private static MemoryRecord ReadMemory(NpgsqlDataReader reader)
    {
        using var details = JsonDocument.Parse(reader.GetString(6));
        var references = JsonSerializer.Deserialize<List<CodeReference>>(reader.GetString(7), JsonOptions) ?? [];
        return new MemoryRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetString(5),
            details.RootElement.ValueKind == JsonValueKind.Null ? null : details.RootElement.Clone(),
            references,
            reader.GetString(8),
            reader.GetString(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private sealed record MemoryVersionContext(Guid VersionId, Guid ProjectId);

    private enum ProjectActivityMetric
    {
        MemoriesReported,
        MemoriesRevised,
        Searches,
        FeedbackSubmitted
    }
}