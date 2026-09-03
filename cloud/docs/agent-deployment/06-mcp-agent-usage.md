# MCP Installation and Agent Usage

## Agent contract

Use MCP for FactLineage business operations. Do not write directly to PostgreSQL. Discover project IDs with `list_projects`; do not trust IDs copied from another environment.

MCP consumes permissions already granted to the authenticated actor. It does not request access, review requests, manage project roles, delete projects, or run full reindex. When a project operation is denied, stop and ask the user to complete access governance in the FactLineage Web UI. See [Project Authorization and Access Request Design](../project-authorization-design.md).

## Tool surface

| Tool | Purpose | Inputs |
| --- | --- | --- |
| `list_projects` | Discover project IDs | none |
| `report_memory` | Store immutable memory and search projection | project ID, type, title, summary, details, references, agent display name |
| `find_memories_by_title` | Find active exact-title matches before reporting | project ID, title |
| `search_memories` | Hybrid semantic search in one project | project ID, query, optional type, limit, optional minimum score |
| `get_memory` | Read current memory and references | memory ID |
| `revise_memory` | Append an immutable version | memory ID, revision |
| `delete_memory` | Soft-delete an authorized memory | memory ID, optional reason |
| `submit_memory_feedback` | Submit or replace the caller's version-level quality signal | memory ID, version, sentiment, reason, optional comment/query |
| `get_memory_feedback_summary` | Read aggregate reasons and review state | memory ID, version |

## Standard Entra authentication discovery

The Streamable HTTP endpoint implements MCP OAuth protected-resource discovery:

1. An unauthenticated `/mcp` request returns HTTP 401.
2. `WWW-Authenticate` includes the RFC 9728 `resource_metadata` URL plus direct Entra `authority`, `authorization_uri`, and `scope` hints.
3. `GET /.well-known/oauth-protected-resource/mcp` returns the canonical MCP resource, Entra authorization server, delegated scope, and bearer-header method.
4. The client obtains `api://<client-id>/access_as_user` and retries every MCP request with `Authorization: Bearer <token>`.
5. The service validates Entra issuer, tenant, audience, signature, lifetime, and the exact `access_as_user` scope.

Entra publishes authorization and token endpoints through tenant OpenID Connect discovery at `https://login.microsoftonline.com/<tenant-id>/v2.0/.well-known/openid-configuration`; its RFC 8414 `oauth-authorization-server` alias is not available. Agency and other Entra-aware clients can use the direct challenge hints or OIDC discovery. The OAuth client still needs a registered client ID and a redirect URI accepted by Entra; tenant consent or preauthorization may be required.

## Entra-authenticated local bridge compatibility

Clients that do not support the HTTP OAuth flow can use `mcp-entra-auth-proxy` as a stdio bridge. Pin version `0.3.0`; it acquires Azure CLI tokens, keeps them in process memory, refreshes them before expiry, and forwards requests over Streamable HTTP.

Register `npx -y mcp-entra-auth-proxy@0.3.0` with these environment variables:

- `MCP_ENTRA_SERVER_URL=https://<container-app-fqdn>/mcp`
- `MCP_ENTRA_RESOURCE=api://<client-id>`
- `MCP_ENTRA_TENANT=<tenant-id>`

The API App Registration must preauthorize Microsoft Azure CLI client ID `04b07795-8ddb-461a-bbee-02f9e1bf7b46` for `access_as_user`. Version `0.3.0` reads its proxy configuration from environment variables; `--resource` is used internally by its Azure CLI call and is not a proxy CLI option. Never write tokens to `mcp.json`, `.env`, logs, or shell history.

Use the repository-local PowerShell launcher with pinned `mcp-remote` only as a fallback. Plain `mcp-remote` OAuth fails against Entra because Entra does not expose dynamic client registration.

Do not edit undocumented VS Code profile storage directly.

## Bridge validation

Use a persistent process; a one-shot pipeline may close stdin before the proxy responds. Send:

1. `initialize` with protocol `2025-06-18`.
2. `notifications/initialized`.
3. `tools/list`.

Require local server `mcp-entra-auth-proxy` and all nine forwarded FactLineage tools. Then call `list_projects` to prove authenticated business forwarding.

## Project bootstrap

1. Call `list_projects`.
2. Reuse an exact existing project match.
3. If the project is absent, stop and ask the user to request access or create the project in the Web UI.
4. After the user confirms completion, call `list_projects` again and persist the returned ID only as local environment metadata.

Validated evidence, not a portable default:

```json
{
  "id": "8b851503-a6ed-4de6-ab75-5798e005c764",
  "name": "FactLineage",
  "repositoryUrl": "https://github.com/vwxyzh/FactLineage.git"
}
```

## Uploading agent knowledge

The MCP does not upload file attachments. `report_memory.details` accepts arbitrary JSON, so upload the complete Markdown body explicitly:

```json
{
  "type": "decision",
  "title": "FactLineage Cloud identity contract",
  "summary": "Separates inbound Entra authentication from outbound managed identity and disables local Azure authentication.",
  "details": {
    "format": "markdown",
    "documentPath": "cloud/docs/agent-deployment/01-identity-and-entra.md",
    "markdown": "<complete Markdown document>",
    "keywords": ["managed identity", "Entra", "RBAC", "no access keys"]
  },
  "codeReferences": [
    {
      "path": "cloud/docs/agent-deployment/01-identity-and-entra.md",
      "symbol": "Agent contract",
      "startLine": 1,
      "endLine": 20
    }
  ],
  "agentName": "<agent-name>"
}
```

This stores the body in PostgreSQL JSONB and includes it in normalized text and embeddings. A code reference alone does not upload the file because the cloud service cannot read the caller's filesystem.

## Memory boundaries

One memory should represent one independently searchable unit:

- Use `decision` for invariants and architecture choices.
- Use `feature` for executable workflows and operational capabilities.
- Include exact error codes, resource types, role names, and commands in `details`.
- Include the document and controlling source files as code references.
- Use project-relative paths and valid line ranges.
- Prefer `agentName` for the Agent display label. Legacy `createdBy` is accepted as an alias, but trusted `actorId` is always derived from the Entra token and cannot be supplied by the tool caller.

## Search before report

Search the cloud project using behavior and error language before reporting. If a memory already owns the concept, use `revise_memory`. Otherwise choose a title and boundary that do not duplicate an existing unit.

## Feedback workflow

Feedback applies to an immutable version. Use `submit_memory_feedback` with `useful/useful` for a helpful result. For not-useful results, choose one structured reason:

- `incorrect`: factual claim is wrong.
- `stale`: no longer matches current source or runtime.
- `irrelevant`: did not match this search intent; does not prove the memory is wrong.
- `missing_evidence`: references are absent or insufficient.

Search `score` is a provider-specific relevance signal, not a normalized quality rating. Semantic reranker scores and fallback search scores do not share a reliable threshold. Results are ordered by `rankingScore`, which applies a bounded global penalty for `incorrect`, `stale`, and `missing_evidence`; `useful` feedback reduces that penalty, and query-specific `irrelevant` does not affect it. The optional `minScore` parameter is inclusive and must be non-negative and finite; use it only when the caller has calibrated a threshold for the active search strategy. Never submit `irrelevant` only because a score is low. Inspect the result first and use `irrelevant` only when its content does not match the submitted search intent. Do not submit feedback for an unused low-score result.

`incorrect`, `stale`, and `missing_evidence` contribute to `needsReview`. Comments are suggestions until source verification. Feedback does not edit memory content, delete versions, or change the provider `score`; quality feedback can change result order through `rankingScore`. Use HTTP DELETE when the caller must remove its own current feedback.

## Upload verification

Before `report_memory`, call `find_memories_by_title` with the intended title. Matching is project-scoped, trims the requested title, ignores case, and excludes soft-deleted memories. If matches exist, inspect and revise or reuse the appropriate memory instead of creating a wording-only duplicate.

After each `report_memory`:

1. Capture returned memory ID and version.
2. Call `get_memory` and verify `details.markdown` is complete.
3. Run a semantic query using terminology not present in the title.
4. Confirm the memory and code references are returned.

## Session recovery

If startup reports `consent_required`, verify scope and Azure CLI preauthorization. If login expired, perform interactive `az login` for the tenant and scope. Never ask a user to paste an access token into chat.
