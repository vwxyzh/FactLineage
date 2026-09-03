# Configure FactLineage MCP Locally in VS Code

## Agent contract

Use this document to install or repair the FactLineage Cloud MCP connection in a developer's VS Code profile. The preferred configuration obtains a fresh Microsoft Entra token whenever the MCP process starts. Never persist bearer tokens, Azure access keys, client secrets, or database credentials.

This document is local repository guidance only. Do not upload it to FactLineage memory unless explicitly requested.

## Expected result

After configuration, VS Code dynamically exposes these tools:

- `list_projects`
- `report_memory`
- `find_memories_by_title`
- `search_memories`
- `get_memory`
- `revise_memory`
- `delete_memory`
- `submit_memory_feedback`
- `get_memory_feedback_summary`

Project creation, access requests, approvals, role changes, project deletion, and full reindex are human Web workflows and do not appear as MCP tools.

Tool names shown to an agent may include a sanitized server prefix, for example `mcp_factlineage_cloud_a_list_projects`.

## Standard HTTP authentication

FactLineage Cloud exposes Streamable HTTP at:

```text
https://<container-app-fqdn>/mcp
```

The endpoint requires an Entra delegated access token and exposes standard MCP OAuth protected-resource metadata. An unauthenticated request receives:

```http
HTTP/1.1 401 Unauthorized
WWW-Authenticate: Bearer resource_metadata="https://<container-app-fqdn>/.well-known/oauth-protected-resource/mcp", authority="https://login.microsoftonline.com/<tenant-id>/v2.0", authorization_uri="https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/authorize", scope="api://<client-id>/access_as_user"
```

The metadata URL returns `resource`, `authorization_servers`, `scopes_supported`, `bearer_methods_supported`, and documentation fields. Entra-aware MCP clients such as Agency can discover the authority and scope, acquire a token, and retry `/mcp` automatically. Their OAuth client ID and redirect URI must already be accepted by Entra, and tenant policy may require consent or preauthorization.

## Preferred local stdio proxy

VS Code can run `mcp-entra-auth-proxy` as a local stdio server when the client does not support this HTTP OAuth flow directly:

```mermaid
flowchart LR
  C[VS Code MCP client] -->|stdio| P[mcp-entra-auth-proxy]
  P -->|az account get-access-token| E[Microsoft Entra]
  P -->|Bearer token + Streamable HTTP| M[FactLineage Cloud /mcp]
```

The proxy caches the token only in process memory and refreshes it before expiry. Pin the package version instead of using `@latest`, and do not configure multiple bridges for the same server.

## Prerequisites

- VS Code with MCP support. The validated version was 1.134.
- PowerShell 7 available as `pwsh`.
- Node.js 18 or later.
- npm.
- Azure CLI.
- An Entra App Registration exposing `access_as_user`.
- Microsoft Azure CLI client ID `04b07795-8ddb-461a-bbee-02f9e1bf7b46` preauthorized for the delegated scope.
- The signed-in user has consent.
- The FactLineage Cloud endpoint is healthy.

Check prerequisites:

```powershell
code --version
pwsh --version
node --version
npm --version
az account show --query '{tenantId:tenantId,user:user.name}' -o json
```

## Required local values

For manual or bridge setup, the only required deployment-specific input is the FactLineage instance origin or its discovery URL:

```text
https://<container-app-fqdn>/.well-known/factlineage-mcp.json
```

Read the public, non-secret metadata:

```powershell
$origin = 'https://<container-app-fqdn>'
$discovery = Invoke-RestMethod "$origin/.well-known/factlineage-mcp.json"
$discovery | Select-Object tenantId, clientId, delegatedScope, mcpEndpoint, documentation, llms
```

The discovery response supplies:

| Value | Format |
| --- | --- |
| Tenant ID | UUID |
| API client ID | UUID |
| Delegated scope | `api://<client-id>/access_as_user` |
| MCP endpoint | `https://<container-app-fqdn>/mcp` |

These values identify the deployed API and are not secrets. The response intentionally excludes tokens, client secrets, access keys, database credentials, and the Container App managed identity client ID.

Agents should rediscover these values per environment rather than copying IDs from another deployment.

## 1. Verify Entra token acquisition

```powershell
$discovery = Invoke-RestMethod 'https://<container-app-fqdn>/.well-known/factlineage-mcp.json'
az account get-access-token `
  --scope $discovery.delegatedScope `
  --query '{expiresOn:expiresOn,tenant:tenant}' `
  --output json `
  --only-show-errors
```

This command intentionally does not print the token. If it returns `consent_required`, verify that the API exposes `access_as_user` and that Azure CLI is preauthorized or consented.

When interactive login is required:

```powershell
az login `
  --tenant $discovery.tenantId `
  --scope $discovery.delegatedScope
```

Never ask a user to paste an access token into chat.

## 2. Register the preferred proxy

`mcp-entra-auth-proxy` reads the remote endpoint and Entra identifiers from environment variables. Version `0.3.0` does not accept `--url`, `--resource`, or `--tenant` as proxy command-line flags. Its internal Azure CLI call uses `az account get-access-token --resource ... --tenant ...`.

Register the pinned proxy in the VS Code user profile:

```powershell
$definition = @{
    name = 'factlineage-cloud-entra'
    command = 'npx'
    args = @('-y', 'mcp-entra-auth-proxy@0.3.0')
    env = @{
        MCP_ENTRA_SERVER_URL = $discovery.mcpEndpoint
        MCP_ENTRA_RESOURCE = "api://$($discovery.clientId)"
        MCP_ENTRA_TENANT = $discovery.tenantId
    }
} | ConvertTo-Json -Compress

$escapedDefinition = $definition.Replace('"', '\"')
code.cmd --add-mcp $escapedDefinition
```

The resulting user-profile entry has this shape:

```json
{
  "servers": {
    "factlineage-cloud-entra": {
      "command": "npx",
      "args": ["-y", "mcp-entra-auth-proxy@0.3.0"],
      "env": {
        "MCP_ENTRA_SERVER_URL": "https://<container-app-fqdn>/mcp",
        "MCP_ENTRA_RESOURCE": "api://<client-id>",
        "MCP_ENTRA_TENANT": "<tenant-id>"
      }
    }
  }
}
```

Tenant ID, resource URI, and server URL are public identifiers, not credentials. Never persist `MCP_ENTRA_TOKEN` in VS Code configuration.

Run **Developer: Reload Window**, then require all nine tools from `tools/list`. Call `list_projects`, `find_memories_by_title`, and `search_memories` to verify authentication and real tool forwarding. The sanitized tool prefix can change after replacing the MCP command, so discover current names instead of relying on an old prefix.

## Fallback: custom `mcp-remote` launcher

Use this fallback only if `mcp-entra-auth-proxy` is unavailable or incompatible with a future server change.

### Install the pinned bridge

Install under a Git-ignored local directory:

```powershell
npm install `
  --prefix .local/factlineage-cloud/mcp-client `
  --save-exact `
  mcp-remote@0.1.38
```

Verify:

```powershell
npm list `
  --prefix .local/factlineage-cloud/mcp-client `
  mcp-remote `
  --depth=0
```

Pin the version. Do not depend on `npx ...@latest` during every VS Code startup.

### Create the launcher

Create `.local/factlineage-cloud/start-mcp.ps1`:

```powershell
$ErrorActionPreference = 'Stop'

$discoveryUrl = 'https://<container-app-fqdn>/.well-known/factlineage-mcp.json'
$proxy = Join-Path $PSScriptRoot 'mcp-client/node_modules/mcp-remote/dist/proxy.js'

if (-not (Test-Path $proxy)) {
    throw "mcp-remote is not installed at '$proxy'."
}

$discovery = Invoke-RestMethod $discoveryUrl
$tokenResult = az account get-access-token `
  --scope $discovery.delegatedScope `
  --query '{accessToken:accessToken,expiresOn:expires_on}' `
  --output json `
  --only-show-errors | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($tokenResult.accessToken)) {
  throw "Unable to acquire an Entra token. Run 'az login --tenant $($discovery.tenantId) --scope $($discovery.delegatedScope)'."
}

$restartAt = [DateTimeOffset]::FromUnixTimeSeconds([long]$tokenResult.expiresOn).AddMinutes(-5)
if ($restartAt -le [DateTimeOffset]::UtcNow) {
  throw 'The acquired Entra token expires too soon to start an MCP session.'
}

$startInfo = [Diagnostics.ProcessStartInfo]::new()
$startInfo.FileName = (Get-Command node -ErrorAction Stop).Source
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.ArgumentList.Add($proxy)
$startInfo.ArgumentList.Add($discovery.mcpEndpoint)
$startInfo.ArgumentList.Add('--transport')
$startInfo.ArgumentList.Add('http-only')
$startInfo.ArgumentList.Add('--header')
$startInfo.ArgumentList.Add('Authorization:${FACTLINEAGE_ENTRA_AUTH_HEADER}')
$startInfo.ArgumentList.Add('--silent')
$startInfo.Environment['FACTLINEAGE_ENTRA_AUTH_HEADER'] = "Bearer $($tokenResult.accessToken)"

$proxyProcess = [Diagnostics.Process]::new()
$proxyProcess.StartInfo = $startInfo
try {
  if (-not $proxyProcess.Start()) {
    throw 'Unable to start the MCP proxy process.'
  }

  $inputCopy = [Console]::OpenStandardInput().CopyToAsync($proxyProcess.StandardInput.BaseStream)
  $outputCopy = $proxyProcess.StandardOutput.BaseStream.CopyToAsync([Console]::OpenStandardOutput())
  $errorCopy = $proxyProcess.StandardError.BaseStream.CopyToAsync([Console]::OpenStandardError())

  while (-not $proxyProcess.WaitForExit(1000)) {
    if ([DateTimeOffset]::UtcNow -ge $restartAt) {
      $proxyProcess.Kill($true)
      $proxyProcess.WaitForExit()
      exit 0
    }
  }

  $exitCode = $proxyProcess.ExitCode
  $null = [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($outputCopy, $errorCopy), 5000)
  exit $exitCode
}
finally {
  if (-not $proxyProcess.HasExited) {
    $proxyProcess.Kill($true)
  }
  $proxyProcess.Dispose()
}
```

Security properties:

- Client ID, tenant, scope, and MCP endpoint are discovered from the target instance.
- Token is requested at process start.
- Token is not passed as a command-line argument.
- Token is not written to disk.
- Child process receives it through one environment variable.
- The proxy exits five minutes before token expiry so VS Code can restart it with a fresh token.
- The token environment variable exists only in the child process and disappears with that process.

Confirm `.local` is ignored:

```powershell
git check-ignore -v .local/factlineage-cloud/start-mcp.ps1
```

### Validate the launcher before VS Code registration

Run as a persistent process:

```powershell
pwsh -NoProfile -File .local/factlineage-cloud/start-mcp.ps1
```

Send one JSON-RPC object per line:

```json
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"local-smoke","version":"1.0"}}}
```

Then:

```json
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
```

Require server name `FactLineage.Cloud.Api` and all nine tools. Keep stdin open while waiting for replies; a one-shot pipeline can terminate the proxy too early.

### Register the fallback in the VS Code user profile

VS Code supports:

```text
code --add-mcp <json>
```

Register a stdio server whose command is:

```text
pwsh -NoProfile -File <absolute-path-to-start-mcp.ps1>
```

PowerShell example:

```powershell
$definition = @{
    name = 'factlineage-cloud-entra'
    command = 'pwsh'
    args = @(
        '-NoProfile',
        '-File',
        '<absolute-path-to-start-mcp.ps1>'
    )
} | ConvertTo-Json -Compress

code --add-mcp $definition
```

On Windows, `code.cmd` may strip JSON quotes. If that occurs, pass explicitly escaped JSON. A successful command prints:

```text
Added MCP servers: factlineage-cloud-entra
```

Use the CLI to write supported profile storage. Do not edit undocumented VS Code profile databases.

## Verify directly in Code

Run **Developer: Reload Window** when tools do not appear immediately.

For an agent session, search the dynamic tool registry for exact tool names. A successful configuration exposes a namespace similar to:

```text
mcp_factlineage_cloud_a_list_projects
mcp_factlineage_cloud_a_find_memories_by_title
mcp_factlineage_cloud_a_search_memories
```

Direct verification sequence:

1. Call `list_projects`; require a JSON project list.
2. Call `find_memories_by_title` with a known project ID and exact title.
3. Call `search_memories` with the same project ID and a behavior-language query.
4. Confirm the expected memory title and ID.

This proves Code is invoking the configured MCP directly. VS Code starts the configured proxy as needed; do not keep a manual smoke-test process running.

## Direct HTTP configuration for temporary debugging

Workspace configuration can point directly to HTTP:

```json
{
  "servers": {
    "factlineage-cloud": {
      "type": "http",
      "url": "${env:FACTLINEAGE_CLOUD_MCP_URL}",
      "headers": {
        "Authorization": "Bearer ${env:FACTLINEAGE_CLOUD_TOKEN}"
      }
    }
  }
}
```

This is not the preferred persistent setup because `FACTLINEAGE_CLOUD_TOKEN` expires and VS Code does not refresh that environment variable automatically. Use it only for short-lived protocol diagnosis.

## Troubleshooting matrix

| Symptom | Check | Recovery |
| --- | --- | --- |
| Dynamic tools absent | VS Code reload, user-profile registration, MCP server log | Reload; rerun `code --add-mcp`; wait for `Discovered 9 tools` |
| Discovery endpoint fails | Instance origin, `/health`, DNS, ingress | Fix instance URL before debugging Entra |
| `consent_required` | Delegated scope and client preauthorization | Fix Entra scope/consent; login again |
| Proxy exits immediately | Azure login, Node/npm path, required environment variables | Run the exact `npx` command in a terminal and inspect stderr |
| MCP returns 401 | Token `aud`, `iss`, `tid`, `scp` | Verify scope, tenant, and API audience validation |
| `tools/list` works but an operation fails | Project ID and tool schema | Call `list_projects`; use returned UUID |
| Old tool surface remains | Active Container App image/revision, VS Code MCP cache | Deploy immutable image tag; reload window |
| One-shot smoke test has no response | stdin closed before proxy response | Use persistent process |
| Plain `mcp-remote` reports no dynamic client registration | Entra does not provide OAuth DCR | Use `mcp-entra-auth-proxy`, not unauthenticated `mcp-remote` |

## Removal and reinstall

Remove or disable the server through VS Code's MCP management UI/profile controls. Re-register with the same pinned package version and repeat protocol validation. Delete fallback `.local/factlineage-cloud/mcp-client` files only after no profile entry references them.

## Completion criteria

Configuration is complete only when:

- Token acquisition succeeds without printing or persisting the token.
- Proxy `initialize` and `tools/list` succeed.
- VS Code dynamically exposes all nine tools.
- A direct Code `list_projects` call succeeds.
- A direct Code semantic search returns an expected memory.
