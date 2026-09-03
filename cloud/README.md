# FactLineage Cloud

FactLineage Cloud is the .NET 10 HTTP and MCP service described in the Azure three-day MVP design. PostgreSQL remains the system of record, while Azure AI Search provides keyword, vector, and semantic retrieval.

Agents new to the product should start with [docs/agent-introduction.md](docs/agent-introduction.md).

Agents deploying or operating the service should start with [docs/agent-deployment/00-index.md](docs/agent-deployment/00-index.md). That package contains machine-oriented invariants, decision routes, failure recovery, verification, and MCP knowledge-upload procedures.

For local VS Code installation with Microsoft Entra authentication, use [docs/local-vscode-mcp-configuration.md](docs/local-vscode-mcp-configuration.md).

## Identity model

The service has one user-assigned managed identity. Runtime calls use that identity end to end:

| Dependency | Authentication and authorization |
| --- | --- |
| Azure Database for PostgreSQL | Microsoft Entra database administrator; Npgsql refreshes an Entra token |
| Azure AI Search | Search Service Contributor and Search Index Data Contributor |
| Azure OpenAI | Cognitive Services OpenAI User |
| Azure Container Registry | AcrPull |

PostgreSQL password authentication and local authentication for Azure AI Search and Azure OpenAI are disabled in Bicep. The deployment contains no static cloud credentials or Container Apps secrets.

Inbound HTTP and MCP requests require a Microsoft Entra bearer token whose audience matches `apiAudience`. Create an Entra application registration that exposes this audience; the service validates tokens but does not need a client credential. A local developer can authenticate with `az login`, while another Azure workload should obtain the token through its own managed identity.

Memory writes persist two author dimensions: `actorId` is derived from trusted Entra `tid` plus `oid` (or `sub` fallback), while `agentName` is the caller-supplied display label. Legacy `createdBy` remains accepted and returned as an alias for `agentName`; it is not an authenticated identity.

## Projects

```text
cloud
  src/FactLineage.Cloud.Api       ASP.NET Core HTTP and MCP service
  tests/FactLineage.Cloud.Api.Tests
  infra/foundation.bicep    Azure resources and RBAC
  infra/postgres-administrator.bicep
  infra/app.bicep           Container App and runtime configuration
  infra/deploy.ps1          Phased deployment
```

## Configurable names

Edit [infra/deploy.parameters.json](infra/deploy.parameters.json) before deployment. Every Azure resource name and application-level Azure name is configurable:

- resource group and region
- managed identity
- Container Registry, Container Apps environment, and Container App
- Log Analytics workspace
- PostgreSQL server and database
- Azure AI Search service, index, and semantic configuration
- Azure OpenAI account, embedding deployment, SKU, and capacity
- image repository and tag
- Entra API audience
- global FactLineage administrator actor IDs in `<tenantId>:<subjectId>` format

Registry, PostgreSQL, Search, and Azure OpenAI account names must be globally unique. The embedding model version must be available in the selected region.

## Deploy

Prerequisites are .NET 10, Azure CLI with Bicep, and an Azure identity that can create resources and role assignments in the target subscription.

```powershell
az login
Set-Location cloud
.\infra\deploy.ps1
```

The script performs four steps and stops immediately when an Azure CLI operation fails:

1. Deploys the foundation resources and managed identity role assignments.
2. Waits for PostgreSQL to become ready and configures the managed identity as its Entra administrator.
3. Builds the container remotely in ACR using the caller's Entra session.
4. Deploys the Container App with the managed identity and configuration values.

No local Docker daemon is required. Role assignment propagation can take several minutes after the first deployment; restart the Container App revision if startup initially receives an authorization response from an Azure dependency.

## Local build and test

```powershell
dotnet build cloud/FactLineage.Cloud.slnx
dotnet test cloud/FactLineage.Cloud.slnx
```

Running the API locally requires the `Cloud__*` configuration values used in [app.bicep](infra/app.bicep). `DefaultAzureCredential` uses the signed-in developer identity outside Azure.

## Endpoints

> **Authorization status:** the service enforces the reader/editor/project-admin/global-admin model specified in [Project Authorization and Access Request Design](docs/project-authorization-design.md), including no-role access requests, project-admin deletion, role management, and global-only reindex.

Access requests, approvals, project role changes, project deletion, and full reindex are human-operated Web workflows. MCP only performs project-memory operations using permissions that have already been granted; it never requests or changes access.

Any authenticated delegated user can create a project from `/projects/`; the creator becomes its initial project administrator. Project creation is intentionally absent from MCP.

| Operation | Endpoint |
| --- | --- |
| Browse registered projects | `GET /projects/` |
| Discover MCP and Entra configuration | `GET /.well-known/factlineage-mcp.json` |
| Discover OAuth protected-resource metadata | `GET /.well-known/oauth-protected-resource/mcp` |
| Process health | `GET /health` |
| Create project | `POST /v1/projects` |
| List projects | `GET /v1/projects` |
| Delete project | `DELETE /v1/projects/{projectId}` |
| Add project administrator | `POST /v1/projects/{projectId}/administrators` |
| Remove project administrator | `DELETE /v1/projects/{projectId}/administrators?actorId={actorId}` |
| Report memory | `POST /v1/projects/{projectId}/memories` |
| Revise memory | `POST /v1/memories/{memoryId}/versions` |
| Get memory | `GET /v1/memories/{memoryId}` |
| Delete memory | `DELETE /v1/memories/{memoryId}?reason={optionalReason}` |
| Find exact title matches | `GET /v1/projects/{projectId}/memories/by-title?title={title}` |
| Search memories | `POST /v1/projects/{projectId}/search` |
| Submit or replace feedback | `PUT /v1/memories/{memoryId}/versions/{version}/feedback` |
| Delete caller feedback | `DELETE /v1/memories/{memoryId}/versions/{version}/feedback` |
| Get feedback summary | `GET /v1/memories/{memoryId}/versions/{version}/feedback-summary` |
| Rebuild search index | `POST /internal/reindex` |
| MCP Streamable HTTP | `/mcp` |

Except for `/health`, documentation, and instance discovery, all endpoints require an Entra bearer token. An unauthenticated `/mcp` request returns HTTP 401 with a `WWW-Authenticate` challenge pointing to RFC 9728 protected-resource metadata and directly advertising the Entra authority and delegated scope. `/mcp` accepts only tokens issued by the configured tenant for the configured API audience with `access_as_user`. The MCP server exposes `list_projects`, `report_memory`, `find_memories_by_title`, `search_memories`, `get_memory`, `revise_memory`, `delete_memory`, `submit_memory_feedback`, and `get_memory_feedback_summary`. It exposes no access-governance tools.

Memory search accepts `query`, optional `type`, `limit` from 1 through 100, and optional `minScore` in the JSON request body. `minScore` is an inclusive, non-negative, finite threshold applied to the provider-specific scores within the requested Top-K results. Omit it to preserve all returned results; scores are not normalized across search strategies.

Search retrieves up to three times the requested limit as candidates, then applies a bounded quality-feedback penalty and returns the highest `rankingScore` values. `score` remains the original provider relevance signal. `incorrect`, `stale`, and `missing_evidence` lower ranking with different weights, while `useful` feedback reduces the penalty. Query-specific `irrelevant` feedback does not globally lower a memory's rank.

Memory deletion is a soft delete. Only an explicit project owner may delete a memory. Deleted memories are hidden immediately from reads and search hydration, while Azure AI Search document removal runs through the durable indexing worker.

Project deletion is restricted to explicit project administrators. The project is hidden and blocks new writes immediately, its memories enter the durable Search deletion queue, and PostgreSQL hard-deletes the project through cascading relationships only after every Search document has been removed.

The projects page lists each project's explicit `owner` members as project administrators. A project owner sees an owner-only pending access-request count beside the project name and can open the project detail page to review those requests. When an administrator loads the page, the service records the display-name claim from that validated Entra token and shows it on later reads. Administrators who have not visited yet fall back to a shortened subject ID. The copy action always copies the complete trusted `<tenantId>:<subjectId>` value, and authorization never relies on the display name.

The `/projects/` registry shows project names and activity statistics. Configured global administrators can view this overview for every project even without a project role. Selecting a project opens `/projects/detail/?id={projectId}`, where repository metadata, project ID, creation time, administrator identities, and copy actions are shown.

The `/memories/` page lets authenticated users search current memory versions within projects where they have reader-or-higher access. Results show the memory summary, type, version, relevance score, provenance, structured details, code references, aggregate feedback, and review state. Feedback controls are collapsed by default while the aggregate state remains visible; readers can expand them to submit useful feedback, choose a structured not-useful reason with optional context, or remove their own current feedback.

Project owners and configured global administrators can add project owners by trusted `<tenantId>:<subjectId>` actor ID from the detail page. Global administrator status also grants read-only project overview access, but memory reads and writes, role management, access-request review, and deletion require the actor's explicit project role. At startup, configured global administrators are inserted as explicit owners only for projects that have no owner. Project-owner removal is serialized under a project lock and is rejected unless at least three owners exist, ensuring every successful removal leaves at least two project owners; the initial one-owner bootstrap state must add administrators before any removal.

The detail page supports reader/editor/project-administrator role changes and a human access-request approval queue. See [Project Authorization and Access Request Design](docs/project-authorization-design.md).

The administrator form can search cached `actor_profiles` by display name or actor ID. This finds users who have already authenticated to FactLineage and excludes existing project owners. A complete actor ID can still be entered directly. Searching the full Entra tenant would additionally require Microsoft Graph application permission such as `User.Read.All`, which is intentionally not required by this deployment.

Memory revision appends an immutable version. An explicit project owner or editor may revise a memory; original reporter identity and global administrator status do not bypass the current project role.

Feedback is scoped to an immutable memory version. Actor identity comes from the validated Entra token, not from tool or request input. Negative reasons `incorrect`, `stale`, and `missing_evidence` set `needsReview`; `irrelevant` records query-specific retrieval quality without asserting that the memory is wrong. Quality feedback contributes to the bounded `rankingScore` adjustment described above.

Full reindex is a global-administrator Web operation. The request durably marks every active current memory version `pending` and returns immediately; the existing background indexing worker performs and retries the rebuild.

The Entra application must expose a delegated `access_as_user` scope. A signed-in developer can request a short-lived token with:

```powershell
az account get-access-token `
  --scope "<apiAudience>/access_as_user" `
  --query accessToken `
  --output tsv
```

The legacy `GET /.well-known/aidoc-mcp.json` route remains available during migration.

For VS Code, prefer the pinned `npx -y mcp-entra-auth-proxy@0.3.0` stdio bridge. Configure `MCP_ENTRA_SERVER_URL`, `MCP_ENTRA_RESOURCE`, and `MCP_ENTRA_TENANT`; the proxy obtains and refreshes Azure CLI tokens without persisting them. See [Configure FactLineage MCP Locally in VS Code](docs/local-vscode-mcp-configuration.md).