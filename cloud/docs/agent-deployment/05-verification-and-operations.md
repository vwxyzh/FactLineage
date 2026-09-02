# Post-Deployment Verification and Operations

## Agent contract

Do not report success until control-plane, identity, data-plane, and MCP checks pass. Avoid destructive test data; use nonexistent IDs and empty searches.

## 1. Deployment phases

```powershell
az deployment group show -g <rg> -n factlineage-foundation --query properties.provisioningState -o tsv
az deployment group show -g <rg> -n postgres-entra-administrator --query properties.provisioningState -o tsv
az deployment group show -g <rg> -n factlineage-application --query properties.provisioningState -o tsv
```

All must be `Succeeded`.

## 2. Active Container App revision

```powershell
az containerapp show -g <rg> -n <app> --query "{runningStatus:properties.runningStatus,latestRevisionName:properties.latestRevisionName,latestReadyRevisionName:properties.latestReadyRevisionName,image:properties.template.containers[0].image,fqdn:properties.configuration.ingress.fqdn}" -o json
```

Require `Running`, latest equals latest-ready, and image contains the intended immutable tag.

## 3. Local authentication disabled

Query deployed state and require:

- Search `disableLocalAuth == true`.
- OpenAI `properties.disableLocalAuth == true`.
- PostgreSQL `activeDirectoryAuth == Enabled`, `passwordAuth == Disabled`.
- ACR `adminUserEnabled == false`.

Do not infer this only from Bicep.

## 4. Health and auth boundary

`GET /health` must return 200 `Healthy`. A business endpoint without a token must return 401.

Acquire delegated token:

```powershell
$scope = 'api://<client-id>/access_as_user'
$token = az account get-access-token --scope $scope --query accessToken -o tsv --only-show-errors
$headers = @{ Authorization = "Bearer $token" }
```

Call `GET /v1/memories/00000000-0000-0000-0000-000000000000`. Expected: authenticated 404, proving JWT validation without data writes.

## 5. Search index initialization

Acquire an Entra token for `https://search.azure.com`, then GET:

```text
https://<search>.search.windows.net/indexes/<index>?api-version=2025-09-01
```

Require eight fields, one semantic configuration, and one vector profile. Never use a Search admin key.

## 6. No-write semantic search

POST a query to a random project ID. Expected: success with zero results. This proves inbound Entra validation plus outbound managed identity calls to Azure OpenAI and Azure AI Search.

```powershell
$projectId = [guid]::NewGuid()
$body = @{ query = 'managed identity semantic search'; limit = 10 } | ConvertTo-Json
Invoke-RestMethod -Method Post `
  -Uri "$base/v1/projects/$projectId/search" `
  -Headers ($headers + @{ 'Content-Type' = 'application/json' }) `
  -Body $body
```

## 7. MCP handshake

First POST `initialize` without a token. Require HTTP 401 and a `WWW-Authenticate` Bearer challenge containing `resource_metadata`, `authority`, `authorization_uri`, and the delegated `scope`.

GET the advertised `/.well-known/oauth-protected-resource/mcp` URL. Require:

- `resource` exactly matches the externally visible `/mcp` URL.
- `authorization_servers` contains the configured tenant v2 authority.
- `scopes_supported` contains `api://<client-id>/access_as_user`.
- `bearer_methods_supported` contains `header`.

POST authenticated `initialize` to `/mcp` with Accept `application/json, text/event-stream`. Expected: 200, `text/event-stream`, and `protocolVersion`.

Also present an invalid-audience token and require HTTP 401. Present an authenticated token without `access_as_user` and require HTTP 403.

`tools/list` must contain:

- `list_projects`
- `report_memory`
- `find_memories_by_title`
- `search_memories`
- `get_memory`
- `revise_memory`
- `delete_memory`
- `submit_memory_feedback`
- `get_memory_feedback_summary`

It must not contain project creation, access-request, role-management, project-delete, or reindex tools.

## 8. Logs

```powershell
az containerapp logs show -g <rg> -n <app> --tail 100 --format text
```

Require application startup on port 8080 and no PostgreSQL schema, Search initialization, or repeated MSI auth failures. Never log tokens, full memory bodies, or credentials.

## 9. Updates and repair

For code updates: run Release tests, choose a new immutable tag, deploy, verify active image/revision, then repeat health/auth/search/MCP checks.

For index repair, call `POST /internal/reindex`; PostgreSQL remains authoritative. The caller must use a delegated user token for a configured global administrator; an authenticated non-global caller must receive 403. See [Project Authorization and Access Request Design](../project-authorization-design.md).

## 10. Cleanup

Resources are billable. Remove a dedicated instance with:

```powershell
az group delete --name <resource-group> --yes
```

Purge soft-deleted OpenAI only if reusing its global name. Never delete ambiguously owned resources.
