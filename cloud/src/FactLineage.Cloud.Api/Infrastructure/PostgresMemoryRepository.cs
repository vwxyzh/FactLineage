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
    private const string AccessRequestColumns = """
        SELECT ar.id, ar.project_id, ar.actor_id, ap.display_name, ar.requested_role,
               ar.message, ar.status, ar.reviewed_role, ar.reviewed_by_actor_id,
               ar.review_comment, ar.created_at, ar.updated_at, ar.reviewed_at
        FROM project_access_requests ar
        LEFT JOIN actor_profiles ap ON ap.actor_id = ar.actor_id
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
            CREATE TABLE IF NOT EXISTS actor_profiles (
                actor_id TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL
            );
            CREATE TABLE IF NOT EXISTS project_members (
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                actor_id TEXT NOT NULL,
                role TEXT NOT NULL CHECK (role IN ('owner', 'editor', 'reader')),
                added_by_actor_id TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (project_id, actor_id)
            );
            CREATE TABLE IF NOT EXISTS project_access_requests (
                id UUID PRIMARY KEY,
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                actor_id TEXT NOT NULL,
                requested_role TEXT NOT NULL CHECK (requested_role IN ('reader', 'editor')),
                message TEXT NULL,
                status TEXT NOT NULL CHECK (status IN ('pending', 'approved', 'rejected', 'withdrawn')),
                reviewed_role TEXT NULL CHECK (reviewed_role IS NULL OR reviewed_role IN ('reader', 'editor')),
                reviewed_by_actor_id TEXT NULL,
                review_comment TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL,
                reviewed_at TIMESTAMPTZ NULL
            );
            CREATE TABLE IF NOT EXISTS project_membership_events (
                id UUID PRIMARY KEY,
                project_id UUID NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                subject_actor_id TEXT NOT NULL,
                previous_role TEXT NULL,
                new_role TEXT NULL,
                action TEXT NOT NULL CHECK (action IN ('granted', 'changed', 'removed', 'request_approved')),
                performed_by_actor_id TEXT NOT NULL,
                access_request_id UUID NULL REFERENCES project_access_requests(id) ON DELETE SET NULL,
                created_at TIMESTAMPTZ NOT NULL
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
            CREATE UNIQUE INDEX IF NOT EXISTS ux_project_access_requests_pending
                ON project_access_requests(project_id, actor_id)
                WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS ix_project_access_requests_project_status
                ON project_access_requests(project_id, status, created_at);
            CREATE INDEX IF NOT EXISTS ix_project_access_requests_actor
                ON project_access_requests(actor_id, created_at);
            CREATE INDEX IF NOT EXISTS ix_project_membership_events_project
                ON project_membership_events(project_id, created_at);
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

    public async Task EnsureProjectOwnersAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        if (actorIds.Count == 0)
        {
            await using var count = new NpgsqlCommand("""
                SELECT COUNT(*)::int
                FROM projects p
                WHERE p.deletion_requested_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM project_members pm WHERE pm.project_id = p.id AND pm.role = 'owner');
                """, connection);
            if ((int)(await count.ExecuteScalarAsync(cancellationToken) ?? 0) > 0)
            {
                throw new InvalidOperationException("Strict project authorization requires explicit global administrator actor IDs to backfill ownerless projects.");
            }
            return;
        }

        await using var command = new NpgsqlCommand("""
            WITH ownerless AS (
                SELECT p.id
                FROM projects p
                WHERE p.deletion_requested_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM project_members pm WHERE pm.project_id = p.id AND pm.role = 'owner')
                FOR UPDATE OF p
            ), inserted AS (
                INSERT INTO project_members (project_id, actor_id, role, added_by_actor_id, created_at, updated_at)
                SELECT o.id, actor_id, 'owner', actor_id, NOW(), NOW()
                FROM ownerless o
                CROSS JOIN unnest($1::text[]) AS actor_id
                ON CONFLICT (project_id, actor_id) DO UPDATE SET
                    role = 'owner',
                    updated_at = EXCLUDED.updated_at
                RETURNING project_id, actor_id
            )
            INSERT INTO project_membership_events
                (id, project_id, subject_actor_id, previous_role, new_role, action, performed_by_actor_id, created_at)
            SELECT gen_random_uuid(), project_id, actor_id, NULL, 'owner', 'granted', actor_id, NOW()
            FROM inserted;
            """, connection);
        command.Parameters.AddWithValue(actorIds.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> GetProjectRoleAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT pm.role
            FROM projects p
            LEFT JOIN project_members pm ON pm.project_id = p.id AND pm.actor_id = $2
            WHERE p.id = $1 AND p.deletion_requested_at IS NULL;
            """);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<IReadOnlyList<ProjectDirectoryRecord>> ListProjectDirectoryAsync(string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
                 SELECT p.id, p.name, pm.role,
                     (SELECT ar.id
                      FROM project_access_requests ar
                      WHERE ar.project_id = p.id AND ar.actor_id = $1
                      ORDER BY ar.created_at DESC
                      LIMIT 1),
                   (SELECT ar.status
                    FROM project_access_requests ar
                    WHERE ar.project_id = p.id AND ar.actor_id = $1
                    ORDER BY ar.created_at DESC
                    LIMIT 1),
                   CASE WHEN pm.role = 'owner' THEN
                       (SELECT COUNT(*)::int
                        FROM project_access_requests pending_ar
                        WHERE pending_ar.project_id = p.id AND pending_ar.status = 'pending')
                   ELSE 0 END
            FROM projects p
            LEFT JOIN project_members pm ON pm.project_id = p.id AND pm.actor_id = $1
            WHERE p.deletion_requested_at IS NULL
            ORDER BY p.name;
            """);
        command.Parameters.AddWithValue(actorId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var projects = new List<ProjectDirectoryRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            projects.Add(new ProjectDirectoryRecord(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                isGlobalAdministrator,
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5)));
        }

        return projects;
    }

    public async Task<ProjectAccessRequestRecord> CreateProjectAccessRequestAsync(Guid projectId, string actorId, string requestedRole, string? message, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        if (await HasAnyProjectRoleAsync(connection, transaction, projectId, actorId, cancellationToken))
        {
            throw new DomainException("ACCESS_REQUEST_MEMBERSHIP_EXISTS", "The actor already has a project role. A project administrator must change existing roles.");
        }

        var requestId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO project_access_requests
                    (id, project_id, actor_id, requested_role, message, status, created_at, updated_at)
                VALUES ($1, $2, $3, $4, $5, 'pending', $6, $6);
                """, connection, transaction);
            insert.Parameters.AddWithValue(requestId);
            insert.Parameters.AddWithValue(projectId);
            insert.Parameters.AddWithValue(actorId);
            insert.Parameters.AddWithValue(requestedRole);
            insert.Parameters.AddWithValue((object?)message ?? DBNull.Value);
            insert.Parameters.AddWithValue(now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DomainException("ACCESS_REQUEST_ALREADY_PENDING", "The actor already has a pending access request for this project.");
        }

        var displayName = await GetActorDisplayNameAsync(connection, transaction, actorId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ProjectAccessRequestRecord(requestId, projectId, actorId, displayName, requestedRole, message, "pending", null, null, null, now, now, null);
    }

    public async Task<ProjectAccessRequestRecord?> GetMyProjectAccessRequestAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            {AccessRequestColumns}
            WHERE ar.project_id = $1 AND ar.actor_id = $2
            ORDER BY ar.created_at DESC
            LIMIT 1;
            """);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccessRequest(reader) : null;
    }

    public async Task WithdrawProjectAccessRequestAsync(Guid projectId, Guid requestId, string actorId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        string? status;
        await using (var read = new NpgsqlCommand("SELECT status FROM project_access_requests WHERE id = $1 AND project_id = $2 AND actor_id = $3 FOR UPDATE;", connection, transaction))
        {
            read.Parameters.AddWithValue(requestId);
            read.Parameters.AddWithValue(projectId);
            read.Parameters.AddWithValue(actorId);
            status = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (status is null) throw new DomainException("ACCESS_REQUEST_NOT_FOUND", $"Access request '{requestId}' was not found.");
        if (status != "pending") throw new DomainException("ACCESS_REQUEST_NOT_PENDING", "Only a pending access request can be withdrawn.");
        await using var update = new NpgsqlCommand("UPDATE project_access_requests SET status = 'withdrawn', updated_at = $2 WHERE id = $1;", connection, transaction);
        update.Parameters.AddWithValue(requestId);
        update.Parameters.AddWithValue(DateTimeOffset.UtcNow);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProjectAccessRequestRecord>> ListProjectAccessRequestsAsync(Guid projectId, string status, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        await RequireProjectAdministratorAsync(connection, transaction, projectId, reviewedByActorId, isGlobalAdministrator, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            {AccessRequestColumns}
            WHERE ar.project_id = $1 AND ar.status = $2
            ORDER BY ar.created_at;
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(status);
        var requests = new List<ProjectAccessRequestRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) requests.Add(ReadAccessRequest(reader));
        }
        await transaction.CommitAsync(cancellationToken);
        return requests;
    }

    public async Task<ProjectAccessRequestRecord> ReviewProjectAccessRequestAsync(Guid projectId, Guid requestId, string decision, string? role, string? comment, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        await RequireProjectAdministratorAsync(connection, transaction, projectId, reviewedByActorId, isGlobalAdministrator, cancellationToken);
        ProjectAccessRequestRecord request;
        await using (var read = new NpgsqlCommand($"{AccessRequestColumns} WHERE ar.id = $1 AND ar.project_id = $2 FOR UPDATE OF ar;", connection, transaction))
        {
            read.Parameters.AddWithValue(requestId);
            read.Parameters.AddWithValue(projectId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new DomainException("ACCESS_REQUEST_NOT_FOUND", $"Access request '{requestId}' was not found.");
            request = ReadAccessRequest(reader);
        }

        if (request.Status != "pending") throw new DomainException("ACCESS_REQUEST_NOT_PENDING", "The access request has already been resolved.");
        var now = DateTimeOffset.UtcNow;
        if (decision == "approved")
        {
            await UpsertProjectMemberAsync(connection, transaction, projectId, request.ActorId, role!, reviewedByActorId, now, cancellationToken);
            await InsertMembershipEventAsync(connection, transaction, projectId, request.ActorId, null, role, "request_approved", reviewedByActorId, requestId, now, cancellationToken);
        }

        await using (var update = new NpgsqlCommand("""
            UPDATE project_access_requests
            SET status = $2,
                reviewed_role = $3,
                reviewed_by_actor_id = $4,
                review_comment = $5,
                updated_at = $6,
                reviewed_at = $6
            WHERE id = $1;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(requestId);
            update.Parameters.AddWithValue(decision);
            update.Parameters.AddWithValue((object?)role ?? DBNull.Value);
            update.Parameters.AddWithValue(reviewedByActorId);
            update.Parameters.AddWithValue((object?)comment ?? DBNull.Value);
            update.Parameters.AddWithValue(now);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return request with { Status = decision, ReviewedRole = role, ReviewedByActorId = reviewedByActorId, ReviewComment = comment, UpdatedAt = now, ReviewedAt = now };
    }

    public async Task<IReadOnlyList<ProjectMemberRecord>> ListProjectMembersAsync(Guid projectId, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        await RequireProjectAdministratorAsync(connection, transaction, projectId, requestedByActorId, isGlobalAdministrator, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT pm.actor_id, ap.display_name, pm.role, pm.updated_at
            FROM project_members pm
            LEFT JOIN actor_profiles ap ON ap.actor_id = pm.actor_id
            WHERE pm.project_id = $1
            ORDER BY CASE pm.role WHEN 'owner' THEN 0 WHEN 'editor' THEN 1 ELSE 2 END, ap.display_name, pm.actor_id;
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        var members = new List<ProjectMemberRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                members.Add(new ProjectMemberRecord(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3)));
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return members;
    }

    public async Task<ProjectMemberRecord> SetProjectMemberRoleAsync(Guid projectId, string actorId, string role, string changedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        await RequireProjectAdministratorAsync(connection, transaction, projectId, changedByActorId, isGlobalAdministrator, cancellationToken);
        string? previousRole;
        await using (var read = new NpgsqlCommand("SELECT role FROM project_members WHERE project_id = $1 AND actor_id = $2;", connection, transaction))
        {
            read.Parameters.AddWithValue(projectId);
            read.Parameters.AddWithValue(actorId);
            previousRole = await read.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (previousRole == ProjectRoles.Owner && role != ProjectRoles.Owner) await RequireOwnerCanBeRemovedAsync(connection, transaction, projectId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await UpsertProjectMemberAsync(connection, transaction, projectId, actorId, role, changedByActorId, now, cancellationToken);
        await InsertMembershipEventAsync(connection, transaction, projectId, actorId, previousRole, role, previousRole is null ? "granted" : "changed", changedByActorId, null, now, cancellationToken);
        var displayName = await GetActorDisplayNameAsync(connection, transaction, actorId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ProjectMemberRecord(actorId, displayName, role, now);
    }

    public async Task RemoveProjectMemberAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        await RequireProjectAdministratorAsync(connection, transaction, projectId, removedByActorId, isGlobalAdministrator, cancellationToken);
        string? previousRole;
        await using (var read = new NpgsqlCommand("SELECT role FROM project_members WHERE project_id = $1 AND actor_id = $2;", connection, transaction))
        {
            read.Parameters.AddWithValue(projectId);
            read.Parameters.AddWithValue(actorId);
            previousRole = await read.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (previousRole is null) throw new DomainException("PROJECT_MEMBER_NOT_FOUND", $"Actor '{actorId}' is not a project member.");
        if (previousRole == ProjectRoles.Owner) await RequireOwnerCanBeRemovedAsync(connection, transaction, projectId, cancellationToken);
        await using var delete = new NpgsqlCommand("DELETE FROM project_members WHERE project_id = $1 AND actor_id = $2;", connection, transaction);
        delete.Parameters.AddWithValue(projectId);
        delete.Parameters.AddWithValue(actorId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await InsertMembershipEventAsync(connection, transaction, projectId, actorId, previousRole, null, "removed", removedByActorId, null, DateTimeOffset.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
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

    public async Task UpsertActorProfileAsync(string actorId, string displayName, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO actor_profiles (actor_id, display_name, updated_at)
            VALUES ($1, $2, $3)
            ON CONFLICT (actor_id) DO UPDATE SET
                display_name = EXCLUDED.display_name,
                updated_at = EXCLUDED.updated_at;
            """);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(displayName);
        command.Parameters.AddWithValue(observedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetActorDisplayNamesAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken)
    {
        if (actorIds.Count == 0) return new Dictionary<string, string>();
        await using var command = dataSource.CreateCommand("SELECT actor_id, display_name FROM actor_profiles WHERE actor_id = ANY($1);");
        command.Parameters.AddWithValue(actorIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var displayNames = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            displayNames[reader.GetString(0)] = reader.GetString(1);
        }

        return displayNames;
    }

    public async Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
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

        await RequireProjectAdministratorAsync(connection, transaction, projectId, actorId, isGlobalAdministrator, cancellationToken);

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

    public async Task<ProjectAdministrator> AddProjectAdministratorAsync(Guid projectId, string actorId, string addedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasProjectRoleAsync(connection, transaction, projectId, addedByActorId, ["owner"], cancellationToken))
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Only a project administrator or global FactLineage administrator can manage project administrators.");
        }

        string? existingRole;
        await using (var read = new NpgsqlCommand("SELECT role FROM project_members WHERE project_id = $1 AND actor_id = $2;", connection, transaction))
        {
            read.Parameters.AddWithValue(projectId);
            read.Parameters.AddWithValue(actorId);
            existingRole = await read.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (existingRole == "owner")
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_ALREADY_EXISTS", $"Actor '{actorId}' is already a project administrator.");
        }

        var now = DateTimeOffset.UtcNow;
        await using (var upsert = new NpgsqlCommand("""
            INSERT INTO project_members (project_id, actor_id, role, added_by_actor_id, created_at, updated_at)
            VALUES ($1, $2, 'owner', $3, $4, $4)
            ON CONFLICT (project_id, actor_id) DO UPDATE SET
                role = 'owner',
                added_by_actor_id = EXCLUDED.added_by_actor_id,
                updated_at = EXCLUDED.updated_at;
            """, connection, transaction))
        {
            upsert.Parameters.AddWithValue(projectId);
            upsert.Parameters.AddWithValue(actorId);
            upsert.Parameters.AddWithValue(addedByActorId);
            upsert.Parameters.AddWithValue(now);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        string? displayName;
        await using (var profile = new NpgsqlCommand("SELECT display_name FROM actor_profiles WHERE actor_id = $1;", connection, transaction))
        {
            profile.Parameters.AddWithValue(actorId);
            displayName = await profile.ExecuteScalarAsync(cancellationToken) as string;
        }

        await transaction.CommitAsync(cancellationToken);
        return new ProjectAdministrator(actorId, displayName, true, false);
    }

    public async Task RemoveProjectAdministratorAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasProjectRoleAsync(connection, transaction, projectId, removedByActorId, ["owner"], cancellationToken))
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Only a project administrator or global FactLineage administrator can manage project administrators.");
        }

        bool targetIsOwner;
        await using (var target = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM project_members WHERE project_id = $1 AND actor_id = $2 AND role = 'owner');", connection, transaction))
        {
            target.Parameters.AddWithValue(projectId);
            target.Parameters.AddWithValue(actorId);
            targetIsOwner = await target.ExecuteScalarAsync(cancellationToken) is true;
        }

        if (!targetIsOwner)
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_NOT_FOUND", $"Actor '{actorId}' is not a project administrator.");
        }

        int ownerCount;
        await using (var count = new NpgsqlCommand("SELECT COUNT(*)::int FROM project_members WHERE project_id = $1 AND role = 'owner';", connection, transaction))
        {
            count.Parameters.AddWithValue(projectId);
            ownerCount = (int)(await count.ExecuteScalarAsync(cancellationToken) ?? 0);
        }

        if (ownerCount <= 2)
        {
            throw new DomainException("PROJECT_MINIMUM_ADMINISTRATORS", "A project must retain at least two project administrators. Add another administrator before removing one.");
        }

        await using var delete = new NpgsqlCommand("DELETE FROM project_members WHERE project_id = $1 AND actor_id = $2 AND role = 'owner';", connection, transaction);
        delete.Parameters.AddWithValue(projectId);
        delete.Parameters.AddWithValue(actorId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProjectAdministratorCandidate>> SearchProjectAdministratorCandidatesAsync(Guid projectId, string query, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasProjectRoleAsync(connection, transaction, projectId, requestedByActorId, ["owner"], cancellationToken))
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Only a project administrator or global FactLineage administrator can search for administrator candidates.");
        }

        await using var command = new NpgsqlCommand("""
            SELECT ap.actor_id, ap.display_name
            FROM actor_profiles ap
            WHERE (ap.display_name ILIKE '%' || $2 || '%' OR ap.actor_id ILIKE '%' || $2 || '%')
              AND NOT EXISTS (
                  SELECT 1
                  FROM project_members pm
                  WHERE pm.project_id = $1 AND pm.actor_id = ap.actor_id AND pm.role = 'owner'
              )
            ORDER BY
                CASE WHEN lower(ap.display_name) = lower($2) THEN 0 ELSE 1 END,
                ap.display_name,
                ap.actor_id
            LIMIT 20;
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(query);
        var candidates = new List<ProjectAdministratorCandidate>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new ProjectAdministratorCandidate(reader.GetString(0), reader.GetString(1)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return candidates;
    }

    public async Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT p.id, p.name, p.repository_url, p.created_at,
                     (SELECT COUNT(*)::bigint FROM memories m WHERE m.project_id = p.id AND m.deleted_at IS NULL),
                   COALESCE(SUM(c.memories_reported), 0)::bigint,
                     COALESCE(SUM(c.memories_revised), 0)::bigint,
                     COALESCE(SUM(c.searches), 0)::bigint,
                                         COALESCE(SUM(c.feedback_submitted), 0)::bigint,
                                         COALESCE((
                                             SELECT jsonb_agg(
                                                 jsonb_build_object('actorId', pm.actor_id, 'displayName', ap.display_name)
                                                 ORDER BY pm.created_at, pm.actor_id)
                                                 FROM project_members pm
                                             LEFT JOIN actor_profiles ap ON ap.actor_id = pm.actor_id
                                                 WHERE pm.project_id = p.id AND pm.role = 'owner'
                                         ), '[]'::jsonb)::text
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
                reader.GetInt64(8),
                false,
                false,
                (JsonSerializer.Deserialize<List<ProjectAdministratorProjection>>(reader.GetString(9), JsonOptions) ?? [])
                    .Select(administrator => new ProjectAdministrator(administrator.ActorId, administrator.DisplayName, true, false))
                    .ToList()));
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

    public async Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasProjectRoleAsync(connection, transaction, projectId, actorId, [ProjectRoles.Owner, ProjectRoles.Editor], cancellationToken))
        {
            throw new DomainException("PROJECT_READER_WRITE_FORBIDDEN", "Editor or administrator access is required to report memory.");
        }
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
        var projectId = await GetActiveMemoryProjectIdAsync(connection, transaction, memoryId, cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        string type;
        string title;
        int version;
        await using (var read = new NpgsqlCommand("""
            SELECT m.type, m.title, m.current_version
            FROM memories m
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

            type = reader.GetString(0);
            title = reader.GetString(1);
            version = reader.GetInt32(2) + 1;
        }

        var canEditProject = await HasProjectRoleAsync(connection, transaction, projectId, actorId, ["owner", "editor"], cancellationToken);
        if (!canEditProject && !isGlobalAdministrator)
        {
            throw new DomainException("PROJECT_READER_WRITE_FORBIDDEN", "Editor or administrator access is required to revise memory.");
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
        var projectId = await GetActiveMemoryProjectIdAsync(connection, transaction, memoryId, cancellationToken);
        await LockActiveProjectAsync(connection, transaction, projectId, cancellationToken);
        int version;
        await using (var read = new NpgsqlCommand("""
            SELECT m.current_version
            FROM memories m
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

            version = reader.GetInt32(0);
        }

        var isProjectOwner = await HasProjectRoleAsync(connection, transaction, projectId, actorId, ["owner"], cancellationToken);
        if (!isProjectOwner && !isGlobalAdministrator)
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Project administrator access is required to delete memory.");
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

    public async Task<int> QueueCurrentMemoriesForIndexingAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE memory_versions v
            SET indexing_status = 'pending',
                indexing_attempts = 0,
                indexing_next_attempt_at = NOW(),
                indexing_lease_until = NULL,
                indexing_last_error = NULL
            FROM memories m
            WHERE v.memory_id = m.id
              AND v.version = m.current_version
              AND m.deleted_at IS NULL;
            """);
        return await command.ExecuteNonQueryAsync(cancellationToken);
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

    public async Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, MemoryFeedbackRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var versionContext = await GetVersionContextAsync(connection, transaction, memoryId, version, cancellationToken);
        await LockActiveProjectAsync(connection, transaction, versionContext.ProjectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasAnyProjectRoleAsync(connection, transaction, versionContext.ProjectId, actorId, cancellationToken))
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{versionContext.ProjectId}' was not found.");
        }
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

    public async Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var versionContext = await GetVersionContextAsync(connection, transaction, memoryId, version, cancellationToken);
        await LockActiveProjectAsync(connection, transaction, versionContext.ProjectId, cancellationToken);
        if (!isGlobalAdministrator && !await HasAnyProjectRoleAsync(connection, transaction, versionContext.ProjectId, actorId, cancellationToken))
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{versionContext.ProjectId}' was not found.");
        }
        await using (var command = new NpgsqlCommand("DELETE FROM memory_feedback WHERE memory_version_id = $1 AND actor_id = $2;", connection, transaction))
        {
            command.Parameters.AddWithValue(versionContext.VersionId);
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

    private static async Task LockActiveProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM projects WHERE id = $1 AND deletion_requested_at IS NULL FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue(projectId);
        if (await command.ExecuteScalarAsync(cancellationToken) is not Guid)
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
        }
    }

    private static async Task<Guid> GetActiveMemoryProjectIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid memoryId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT project_id FROM memories WHERE id = $1 AND deleted_at IS NULL;", connection, transaction);
        command.Parameters.AddWithValue(memoryId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid projectId
            ? projectId
            : throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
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

    private static async Task<bool> HasAnyProjectRoleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM project_members WHERE project_id = $1 AND actor_id = $2);", connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task RequireProjectAdministratorAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string actorId,
        bool isGlobalAdministrator,
        CancellationToken cancellationToken)
    {
        if (!isGlobalAdministrator && !await HasProjectRoleAsync(connection, transaction, projectId, actorId, [ProjectRoles.Owner], cancellationToken))
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Project administrator access is required for this operation.");
        }
    }

    private static async Task RequireOwnerCanBeRemovedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT COUNT(*)::int FROM project_members WHERE project_id = $1 AND role = 'owner';", connection, transaction);
        command.Parameters.AddWithValue(projectId);
        var ownerCount = (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
        if (ownerCount <= 2)
        {
            throw new DomainException("PROJECT_MINIMUM_ADMINISTRATORS", "A project must retain at least two project administrators. Add another administrator before removing or demoting one.");
        }
    }

    private static async Task UpsertProjectMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string actorId,
        string role,
        string changedByActorId,
        DateTimeOffset changedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO project_members (project_id, actor_id, role, added_by_actor_id, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $5)
            ON CONFLICT (project_id, actor_id) DO UPDATE SET
                role = EXCLUDED.role,
                added_by_actor_id = EXCLUDED.added_by_actor_id,
                updated_at = EXCLUDED.updated_at;
            """, connection, transaction);
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue(role);
        command.Parameters.AddWithValue(changedByActorId);
        command.Parameters.AddWithValue(changedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertMembershipEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string actorId,
        string? previousRole,
        string? newRole,
        string action,
        string performedByActorId,
        Guid? accessRequestId,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO project_membership_events
                (id, project_id, subject_actor_id, previous_role, new_role, action, performed_by_actor_id, access_request_id, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9);
            """, connection, transaction);
        command.Parameters.AddWithValue(Guid.NewGuid());
        command.Parameters.AddWithValue(projectId);
        command.Parameters.AddWithValue(actorId);
        command.Parameters.AddWithValue((object?)previousRole ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)newRole ?? DBNull.Value);
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue(performedByActorId);
        command.Parameters.AddWithValue((object?)accessRequestId ?? DBNull.Value);
        command.Parameters.AddWithValue(createdAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> GetActorDisplayNameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string actorId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT display_name FROM actor_profiles WHERE actor_id = $1;", connection, transaction);
        command.Parameters.AddWithValue(actorId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static ProjectAccessRequestRecord ReadAccessRequest(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12));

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
    private sealed record ProjectAdministratorProjection(string ActorId, string? DisplayName);

    private enum ProjectActivityMetric
    {
        MemoriesReported,
        MemoriesRevised,
        Searches,
        FeedbackSubmitted
    }
}