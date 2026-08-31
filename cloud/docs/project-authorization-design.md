# Project Authorization and Access Request Design

## Status

**Implemented in FactLineage Cloud.**

This document is the authoritative contract for FactLineage Cloud project authorization. Source code and deployed runtime verification remain authoritative for operational details.

## Goals

- Make each project a real authorization boundary, not only a data partition.
- Let project administrators control project membership and delete their project.
- Restrict readers to retrieval and feedback workflows.
- Give authenticated users with no project role no project-data access while preserving an explicit access-request path.
- Restrict full index rebuilds to configured global administrators.
- Keep every authorization decision based on trusted Entra actor identity, never display names or caller-supplied role flags.

## Identity and role model

An actor ID is derived from the validated Entra token as `<tenantId>:<oid-or-sub>`. Display names are labels only.

Roles are evaluated per request from current state:

| Role | Source | Scope |
| --- | --- | --- |
| Global administrator | `Cloud:Authorization:GlobalAdministratorActorIds` | Add project administrators and run system operations |
| Project administrator | `project_members.role = 'owner'` | One project |
| Editor | `project_members.role = 'editor'` | One project |
| Reader | `project_members.role = 'reader'` | One project |
| No role | No current membership row | Access bootstrap only |

`memory_versions.actor_id` is provenance, not an authorization role. The original reporter does not retain write or delete access after being downgraded to reader or removed from the project.

## Permission matrix

The matrix describes the enforced policy. Global administrator status grants a read-only overview of every project, including metadata, activity statistics, and administrator identities. It does not grant memory access or bypass an explicit project role for project operations, except adding a project administrator.

| Operation | No role | Reader | Editor | Project administrator | Global administrator |
| --- | ---: | ---: | ---: | ---: | ---: |
| Create a new project | Yes | Yes | Yes | Yes | Yes |
| Discover project name and ID for access request | Yes | Yes | Yes | Yes | Yes |
| View own access request | Yes | Yes | Yes | Yes | Yes |
| Submit or withdraw own pending access request | Yes | No | No | No | No |
| View project metadata, activity statistics, and administrator identities | No | Yes | Yes | Yes | Yes |
| Get, search, and exact-title lookup | No | Yes | Yes | Yes | No |
| Submit, replace, or remove own feedback | No | Yes | Yes | Yes | No |
| Report a new memory | No | No | Yes | Yes | No |
| Revise an active memory | No | No | Yes | Yes | No |
| Delete a memory | No | No | No | Yes | No |
| Review access requests | No | No | No | Yes | No |
| Add project administrator | No | No | No | Yes | Yes |
| Remove members or change project roles | No | No | No | Yes | No |
| Delete the project | No | No | No | Yes | No |
| Full system reindex | No | No | No | No | Yes |

### Project creation

Any authenticated delegated user may create a project through the Web UI. The creator becomes the initial explicit project administrator. Project creation is intentionally absent from MCP because it is a human governance action. The initial one-administrator bootstrap state is allowed.

### Editor deletion policy

Editors can report and revise memories but cannot delete them. Deletion is destructive lifecycle administration and requires an explicit project administrator role.

### Reader downgrade semantics

A role change takes effect immediately on the next authorization check. A reader cannot report, revise, or delete a memory even if that actor originally created it while holding editor or administrator privileges.

## Access bootstrap for actors with no role

A no-role, non-global actor has no project metadata, memory, search, statistics, feedback, or mutation permission. Two narrow bootstrap surfaces are allowed:

1. A minimal project directory containing only project ID, project name, and the caller's access-request state.
2. The caller's own access-request lifecycle.

Repository URL, administrators, activity counts, memory counts, and project content are not returned to a no-role, non-global actor. A configured global administrator is the exception for project overview data only; memory content remains inaccessible without a project role.

These bootstrap surfaces are human-facing Web workflows. They are not exposed as MCP tools. An agent that encounters missing project access must stop the project operation and ask the user to request access through the projects Web UI.

### Requestable roles

A user may request `reader` or `editor`. A user cannot request project administrator directly. Project administrator promotion is an explicit administrator role-management action.

### Access request states

- `pending`: waiting for review.
- `approved`: membership was created or updated atomically.
- `rejected`: no membership change.
- `withdrawn`: requester cancelled while pending.

Only one pending request may exist for one `(project_id, actor_id)` pair. A new request after rejection or withdrawal creates a new immutable request record.

An actor with an existing reader, editor, or project-administrator membership cannot create an access request. Role changes for existing members use project-administrator role management.

## Project administrator management

Project administrators can:

- Review pending requests.
- Approve as reader or editor.
- Reject requests with an optional reason.
- Add a member directly by trusted actor ID.
- Change a member among reader, editor, and project administrator.
- Remove a member.

Configured global administrators are configuration-owned. Project membership APIs cannot remove global authorization, although the same actor may also have an explicit project role.

A configured global administrator without a project role can view project metadata, activity statistics, and administrator identities; request reader/editor access; search administrator candidates; and add a project administrator. If an active project has no explicit owner, startup assigns the configured global administrators as explicit owners; from that point their additional project permissions come from those `owner` membership rows.

### Minimum project administrators

- Project creation may bootstrap with one project administrator.
- No operation may remove or demote a project administrator when the current explicit project-administrator count is one or two.
- With three or more project administrators, one removal or demotion may proceed if at least two remain.
- Configured global administrators do not count toward the project minimum unless they also have an explicit `owner` membership row.
- Project deletion is the only operation that intentionally removes all memberships.

The project row must be locked before counting and changing administrators so concurrent requests cannot violate the invariant.

## Project deletion

A project administrator may request project deletion. Global administrator status alone does not authorize deletion.

Deletion retains the existing two-phase lifecycle:

1. Lock the project and record the trusted requesting actor.
2. Hide the project and reject new project operations.
3. Mark all current memory versions `delete_pending`.
4. Let durable workers remove Azure AI Search documents with retry behavior.
5. Hard-delete PostgreSQL project data only after all Search deletions complete.

## Data model

### `project_members`

Keep the current table and role constraint:

```text
(project_id, actor_id) primary key
role: owner | editor | reader
added_by_actor_id
created_at
updated_at
```

Add role-change auditing rather than inferring history from the current row.

### `project_access_requests`

```text
id UUID primary key
project_id UUID not null references projects(id) on delete cascade
actor_id TEXT not null
requested_role TEXT not null check reader | editor
message TEXT null
status TEXT not null check pending | approved | rejected | withdrawn
reviewed_role TEXT null check reader | editor
reviewed_by_actor_id TEXT null
review_comment TEXT null
created_at TIMESTAMPTZ not null
updated_at TIMESTAMPTZ not null
reviewed_at TIMESTAMPTZ null
```

Indexes and constraints:

- Partial unique index on `(project_id, actor_id)` where `status = 'pending'`.
- Index on `(project_id, status, created_at)` for administrator queues.
- Index on `(actor_id, created_at)` for caller request history.

### `project_membership_events`

Append-only audit records:

```text
id UUID primary key
project_id UUID not null
subject_actor_id TEXT not null
previous_role TEXT null
new_role TEXT null
action TEXT not null check granted | changed | removed | request_approved
performed_by_actor_id TEXT not null
access_request_id UUID null
created_at TIMESTAMPTZ not null
```

A null `new_role` means membership removal. Events survive normal role changes and are deleted only with the project.

## HTTP API design

### Project discovery and current caller state

```http
GET /v1/projects
```

Response is caller-aware:

- No role: `id`, `name`, `accessRequestStatus` only.
- Member: existing project metadata and capabilities allowed by role.
- Global administrator without a role: project metadata, activity statistics, administrator identities, own access-request state, and administrator-add bootstrap; no memory content.

A dedicated directory endpoint is acceptable if preserving the current response shape is more important than one-route negotiation.

### Access requests

```http
POST   /v1/projects/{projectId}/access-requests
GET    /v1/projects/{projectId}/access-requests/me
DELETE /v1/projects/{projectId}/access-requests/{requestId}
GET    /v1/projects/{projectId}/access-requests?status=pending
PUT    /v1/projects/{projectId}/access-requests/{requestId}
```

Create request:

```json
{
  "requestedRole": "reader",
  "message": "Need access to investigate deployment failures."
}
```

Review request:

```json
{
  "decision": "approved",
  "role": "editor",
  "comment": "Approved for the current incident."
}
```

Approval locks the request and project, confirms it is still pending, upserts membership, appends a membership event, and marks the request approved in one transaction.

### Role management

Replace administrator-only mutation naming with generic member-role operations:

```http
GET    /v1/projects/{projectId}/members
PUT    /v1/projects/{projectId}/members/{actorId}
DELETE /v1/projects/{projectId}/members/{actorId}
```

Role update:

```json
{
  "role": "editor"
}
```

The existing administrator add/remove endpoints may remain as compatibility wrappers that call the generic role service with `owner`.

### Project deletion

```http
DELETE /v1/projects/{projectId}
```

Authorize an explicit project administrator. Preserve `202 pending` and `200 complete` behavior.

### Full reindex

```http
POST /internal/reindex
```

Derive the caller actor ID from validated claims and require `GlobalAdministratorPolicy.IsAdministrator`. Authentication alone is insufficient.

The endpoint queues every active current version by resetting its durable indexing status to `pending` and returns immediately. Background workers perform embedding and Search updates with the existing lease and retry behavior; the HTTP request does not wait for the rebuild.

## MCP design

MCP is a project-memory execution surface, not an access-governance surface.

MCP exposes only operations that consume permissions already granted to the authenticated actor, such as authorized project discovery, memory retrieval, search, reporting, revision, deletion, and feedback. It does not expose tools to:

- Request or withdraw project access.
- Review, approve, or reject access requests.
- List project members for governance.
- Add, remove, promote, or demote project members.
- Delete a project.
- Run a full system reindex.

Access requests, request review, role management, and project deletion are completed by people through the authenticated Web UI. Their supporting HTTP endpoints require a delegated user identity and are documented as Web-application APIs, not agent tools. Global reindex remains an explicitly invoked human operations endpoint.

For no-role actors, MCP `list_projects` returns only projects for which the actor already has reader-or-higher access; it does not return the minimal access-request directory. Existing memory tools return a structured authorization error when the actor lacks the required project role. The error may include a non-sensitive Web URL for the user, but the agent must not submit an access request or change membership on the user's behalf.

Tool descriptions state their minimum role:

- Retrieval, search, exact-title lookup, and feedback: reader or higher.
- Report and revise: editor or higher.
- Memory delete: project administrator.

## Authorization architecture

Introduce one project authorization abstraction instead of scattering role checks across endpoints:

```text
ProjectAuthorizationService
  GetAccessAsync(projectId, actorId)
  RequireReadAsync(...)
  RequireWriteAsync(...)
  RequireAdminAsync(...)
  RequireGlobalAdmin(...)
```

The access result contains:

```text
isGlobalAdministrator
projectRole: owner | editor | reader | null
canRead
canWrite
canAdminister
```

Rules:

- Endpoints derive actor ID; clients never submit caller roles.
- Read paths authorize before returning project existence or project data.
- Write paths repeat authorization inside the same PostgreSQL transaction as mutation to prevent time-of-check/time-of-use role changes.
- Global administrator bootstrap is limited to adding a project administrator; project read, write, and administration checks use explicit membership.
- Background workers use service identity and internal interfaces, not user-role bypasses exposed over HTTP.

## Error contract

| Code | HTTP | Meaning |
| --- | ---: | --- |
| `PROJECT_ACCESS_REQUIRED` | 403 | Authenticated actor has no role for project content |
| `PROJECT_READER_WRITE_FORBIDDEN` | 403 | Reader attempted report, revision, or deletion |
| `PROJECT_ADMINISTRATOR_FORBIDDEN` | 403 | Actor cannot manage membership or requests |
| `PROJECT_DELETE_FORBIDDEN` | 403 | Actor is not a project administrator |
| `ACCESS_REQUEST_ALREADY_PENDING` | 409 | Actor already has a pending request |
| `ACCESS_REQUEST_MEMBERSHIP_EXISTS` | 409 | Actor already has a project role and must use role management |
| `ACCESS_REQUEST_NOT_PENDING` | 409 | Review/withdraw raced with another decision |
| `PROJECT_MINIMUM_ADMINISTRATORS` | 409 | Removal or demotion would leave fewer than two explicit admins |
| `INVALID_PROJECT_ROLE` | 400 | Role is outside owner/editor/reader or invalid for operation |

Return 404 rather than leaking project existence when a non-member calls a project-content endpoint by guessed ID. Access-request bootstrap endpoints are the exception because project discovery is intentional there.

## Transaction boundaries

### Approve request

1. Lock project row.
2. Lock access-request row.
3. Verify reviewer is a project administrator.
4. Verify request is pending.
5. Upsert member role.
6. Check minimum-admin invariant if replacing an existing owner with a non-owner role.
7. Append membership event.
8. Mark request approved.
9. Commit.

### Change or remove role

1. Lock project row.
2. Verify caller is a project administrator.
3. Read target membership.
4. If removing/demoting owner, count explicit owners and require at least three before mutation.
5. Update/delete membership.
6. Append membership event.
7. Commit.

## UI design

### No-role user

The human-facing projects page shows a minimal project directory. A project row exposes request state:

- `Request access`
- `Pending`
- `Rejected` with ability to submit a new request
- `Withdraw request` while pending

No project statistics or detail metadata are rendered.

MCP does not expose this directory or request controls. Agents tell the user to complete the Web workflow.

### Reader/editor

Project list and detail pages are visible. Mutation controls are role-aware:

- Reader: retrieval and feedback controls only.
- Editor: reader controls plus memory report and revision.

### Project administrator

Project detail adds:

- An owner-only pending access-request count in the project registry.
- Pending access-request queue.
- Approve as reader/editor and reject actions.
- Member list with role selector.
- Remove member action.
- Project deletion danger zone.

Owner demotion/removal controls explain and enforce the minimum-two rule.

### Global administrator

Without an explicit project role, the project surface exposes:

- Project metadata and activity statistics.
- Project administrator identities.
- The caller's access-request action and state.
- Project-administrator candidate search.
- Add-project-administrator action.

With an explicit role, the actor receives exactly that role's project controls. Separately, global administrators have:

- Full reindex control in a system operations surface.
- Global actor-ID configuration remains deployment-owned, not editable through project UI.

## Migration and rollout

Strict enforcement must not be enabled before existing projects have explicit administrators.

1. Add access-request and membership-event tables and indexes.
2. Introduce the authorization service and tests without changing endpoint behavior.
3. Identify projects with zero explicit owners.
4. Assign at least one explicit owner to every existing project using an audited migration input. Do not silently infer ownership from memory authors or display names.
5. Add access-request and role-management APIs/UI.
6. Enforce project read filtering and no-role denial.
7. Enforce reader/editor/admin write boundaries; remove original-reporter bypass.
8. Allow only project-admin deletion through the existing durable cleanup lifecycle.
9. Restrict full reindex to global administrators.
10. Filter MCP project discovery to already-authorized projects, add structured authorization errors, and verify that governance tools are absent.
11. Run authorization matrix smoke tests with separate reader, editor, project-admin, global-admin, and no-role identities.

## Test plan

### Application tests

- Every matrix cell has an allow/deny test.
- Reader who originally reported a memory cannot revise or delete after downgrade.
- Editor can report/revise but cannot delete memory.
- Project administrator can delete memory and project.
- Global administrator without a project role can view project overview data and add a project administrator, but cannot read or mutate memories or perform other project governance.
- Only global administrator can run full reindex.

### Repository concurrency tests

- Two simultaneous owner removals cannot leave fewer than two owners.
- Request approval races result in one terminal decision.
- Role downgrade racing with memory revision cannot authorize after downgrade commits.
- Project deletion racing with access approval rejects approval once deletion starts.

### API and MCP tests

- No-role project-content calls do not reveal project existence.
- No-role actors can create/read/withdraw only their own requests.
- Project administrators can review only their project's requests.
- Feedback remains actor-scoped for replacement and deletion.
- MCP project discovery returns only reader-or-higher projects.
- MCP returns structured role errors for unauthorized business operations.
- MCP tool discovery does not contain access-request, request-review, member-role, project-delete, or reindex tools.
- Web governance endpoints reject app-only/service-principal tokens and require a delegated user identity.

### UI tests

- No-role view contains no project statistics or metadata.
- Global-administrator no-role view contains project overview statistics, metadata, administrator identities, access request, and add-administrator controls, but no memory content or other governance controls.
- Reader view contains no write controls.
- Editor view contains report/revise but no delete/admin controls.
- Project-admin view contains membership, request-review, and project-delete controls.
- Global-admin system operations expose reindex.
