# Hosted tools

API Chat, Responses, Messages, and Chat Completions use their existing `tools` array. Supported hosted names are `mcp`, `skills`, `tool_search`, `resource_search`, and `select_model`.

**Direct API Chat** uses the Vercel tool shape. Put hosted options inside `inputSchema`, under a key matching the tool's `name`. The gateway consumes that entry; it is not a model-facing function argument. A browser function named `mcp` with an ordinary schema and no hosted options remains a browser function.

```json
{
  "tools": [{
    "name": "mcp",
    "inputSchema": {
      "type": "object",
      "mcp": {
        "server_label": "inventory",
        "server_url": "https://inventory.example.com/mcp",
        "headers": { "Authorization": "Bearer <MCP access token>" },
        "allowed_tools": ["lookup"],
        "defer_loading": false,
        "require_approval": "never"
      }
    }
  }, {
    "name": "resource_search",
    "inputSchema": { "type": "object", "resource_search": {} }
  }]
}
```

**Responses** uses a matching `name` and `type` to identify a Streaik descriptor. Ordinary provider-native entries such as `{ "type": "mcp", ... }` without the name still follow their existing provider route. For gateway-hosted tools, the gateway removes hosted configuration before inference and sends only the exposed function declarations and relevant instructions.

```json
{
  "tools": [{
    "type": "mcp",
    "name": "mcp",
    "server_label": "inventory",
    "server_url": "https://inventory.example.com/mcp",
    "execution": "server",
    "headers": { "Authorization": "Bearer <MCP access token>" }
  }]
}
```

## Messages and Chat Completions

**Messages (`POST /v1/messages`):** Use a regular custom tool with `name` and `input_schema`. Put the hosted options directly in the object schema, under a key matching the tool name (not under `properties`).

```json
{
  "tools": [{
    "name": "mcp",
    "input_schema": {
      "type": "object",
      "mcp": {
        "server_label": "inventory",
        "server_url": "https://inventory.example.com/mcp",
        "allowed_tools": ["lookup"],
        "require_approval": "never"
      }
    }
  }]
}
```

**Chat Completions (`POST /v1/chat/completions`):** Use a regular function tool with the same options under `function.parameters`.

```json
{
  "tools": [{
    "type": "function",
    "function": {
      "name": "mcp",
      "parameters": {
        "type": "object",
        "mcp": {
          "server_label": "inventory",
          "server_url": "https://inventory.example.com/mcp",
          "allowed_tools": ["lookup"],
          "require_approval": "never"
        }
      }
    }
  }]
}
```

No additional fields are needed on the request or on the tool object itself. An unmarked function named `mcp` is still a client function. Use automatic or required tool choice to let the model call the functions exposed by a descriptor; the descriptor name itself is not a callable function. Required tool choice is satisfied once a hosted call completes. Chat Completions hosted turns support one choice and use the `tools` API, not legacy `functions`.

Gateway-generated functions sent to the model have no `streaik_` prefix. Remote MCP tools have stable names of the form `mcp_<tool>_<hash>`. The gateway rejects a request if one of its generated function names collides with a client function or client-supplied call history. This does not rename wire-level approval or continuation fields.

Gateway-hosted options and intermediate gateway function calls are not sent back to the caller. Streaming responses keep the endpoint's normal SSE framing and emit only the final inference round, so output may not begin until the hosted tools finish. Native provider options and output stay native when the selected route supports them; protocol bridges still have their usual translation limits. Named provider-executed MCP requires a compatible Responses, Anthropic Messages, or Google Interactions connector. Native Messages can show Anthropic's MCP blocks; Responses MCP activity and Anthropic MCP blocks translated into Chat Completions do not appear in the client response.

## Gateway model selection

On any of the four endpoints, add one `select_model` entry to have the gateway select the inference model before starting the response. Enable it with `AddStreaikHostedTools`. The top-level `model` must identify an available Decisions model, and `models` is the only selector option. It must contain at least two distinct `provider/model` IDs. Other tool declarations still go through the normal routing and execution path.

- **Responses:** `{"type":"select_model","name":"select_model","models":["openai/gpt-4.1-mini","anthropic/claude-sonnet-4-6"]}`
- **API Chat:** `{"name":"select_model","inputSchema":{"type":"object","select_model":{"models":["openai/gpt-4.1-mini","anthropic/claude-sonnet-4-6"]}}}`
- **Messages:** `{"name":"select_model","input_schema":{"type":"object","select_model":{"models":["openai/gpt-4.1-mini","anthropic/claude-sonnet-4-6"]}}}`
- **Chat Completions:** `{"type":"function","function":{"name":"select_model","parameters":{"type":"object","select_model":{"models":["openai/gpt-4.1-mini","anthropic/claude-sonnet-4-6"]}}}}`

The gateway checks only the catalogs for the named providers. It gives the decision model user and assistant conversation text and the candidates' published descriptions, capabilities, and prices where available. It does not send attachments or tool calls and results as selector evidence, or expose the selector as a callable inference tool. If a candidate cannot be found or routed, or the decision model declines or fails to return an offered model, inference does not start. Without the directive there is no extra catalog or Decisions request.

In header-auth mode, the `Authorization` bearer stays with the Decisions provider. For any other candidate provider, supply its usual `X-<provider>-Key` header. The chosen qualified ID is returned in the native `model` field or API Chat finish metadata. To resume a turn that requires the same model, for example an MCP approval, use that returned ID directly and omit `select_model` so the gateway doesn't make a new decision.

## MCP execution and credentials

Only named MCP descriptors accept `execution`. Omit it or use `client` to run MCP in the gateway's hosted harness. In Web, this is **Hosted**; the default **Client** option runs MCP in the browser instead and sends ordinary function definitions. Choose **Provider** in Web to send `execution: "server"`. In this mode, the provider receives the native MCP configuration and connects to the supplied URL. Neither the browser nor the gateway discovers tools, loads MCP resources, or invokes that server for the turn. The URL must be reachable from the provider, not just from the browser or gateway.

Set `headers` inside the MCP descriptor on any route. These are MCP credentials, not inference or gateway sign-in credentials. The gateway's public MCP setup sends caller-supplied headers to the declared endpoint without per-endpoint header allowlists or credential storage. The existing outbound destination checks, redirect restrictions, and reserved transport-header restrictions still apply. Provider execution preserves the headers in the native Responses descriptor. Anthropic Messages can represent a single Bearer token as `authorization_token`, but cannot accept arbitrary headers or explicit approval policies other than `never`. If the selected provider route cannot represent the configuration, the gateway rejects it rather than running it locally or silently dropping credentials.

### Gateway-hosted MCP resources

By default, the gateway adds a bounded catalog of resource and resource-template metadata to the model's instructions for each server that advertises resources and is authorized to provide them. Entries with no audience or with `assistant` in their audience are included; user-only entries are omitted. No resource content is fetched until the model calls `read_resource` with the exact `server_label` and an absolute `uri` (expand any template parameters first). The URI is sent as an identifier to the configured MCP server, not fetched directly by the gateway.

Add a `resource_search` descriptor to use search instead of including the inline catalog. In that mode, `search_resources` discovers matching metadata on demand and `read_resource` still reads content. Deferring a server's tools does not defer resource discovery unless Resource Search is enabled. Provider execution is unchanged.

### Anthropic Messages

All four endpoints can mix named gateway-hosted and provider-executed MCP servers on an Anthropic route. Set execution per descriptor, using `client` (or omitting it) for the gateway and `server` for Anthropic. The gateway sends only the generated function definitions for its own servers. For each provider server, it sends an `mcp_servers` entry and one `mcp_toolset`, mapping the allowlist and deferred loading into toolset configuration. Anthropic connects to those servers itself; the gateway does not invoke their tools. Provider execution requires an Anthropic-reachable HTTPS endpoint, supports tool calls only, and is not eligible for Anthropic zero data retention.

Send `anthropic-version` on all Anthropic routes. API Chat reads `providerMetadata.anthropic.max_tokens`, with `maxOutputTokens` as the fallback. Responses uses `max_output_tokens`; Messages uses `max_tokens`; Chat Completions uses `max_completion_tokens` or `max_tokens`. The gateway preserves this limit and native assistant history during internal hosted-tool rounds, including completed native MCP calls and signed thinking blocks.

Named provider MCP defaults to `mcp-client-2025-11-20`. On platforms that support pinned listings, explicitly send `anthropic-beta: mcp-client-2026-09-15` and keep that header on continuations. Preserve the returned assistant message metadata and provider-executed parts in API Chat, or the `mcp_list_tools` and completed `mcp_call` items in Responses inline history. For Anthropic-specific toolset options not represented by the portable descriptor (such as an explicitly pinned `tools` array or individual denylist overrides), use native Messages JSON or raw Anthropic options in API Chat instead of mixing raw and named provider MCP configuration.

Web resolves app-managed MCP credentials before building either request. It uses `descriptorHeaders` when supplied, otherwise it uses the existing per-endpoint headers from adapters that do not require a browser challenge. Challenge-only adapters must supply `descriptorHeaders` for Hosted or Provider execution. The Entra sample reuses the short-lived bearer exchanged for the exact endpoint. In Hosted mode, a headerless Entra endpoint already discovered without authentication is sent without credentials or an OAuth lookup. Manually supplied MCP bearer headers are forwarded as entered, independently of Gateway sign-in and inference credentials.

### Google Interactions

All four endpoints accept named provider MCP on Google models. The gateway maps `server_label`, `server_url`, `headers`, and tool-name allowlists into a native `mcp_server` entry. Legacy `authorization` becomes an MCP `Authorization: Bearer` header; do not supply both. Google executes the remote calls directly and does not support an explicit approval requirement, read-only filter, caller restriction, or server description on these descriptors. Omit those options (or set `require_approval` to `never` for approval). Gateway-hosted servers can run alongside provider servers and keep their own credential and approval policies. Google MCP activity is not exposed as a client tool call.

API Chat supports Gemini's preview tool retrieval through `providerMetadata.google.tools` on supported models. **Hosted** is `{ "type": "tool_search" }`; Google retrieves function schemas marked `defer_loading: true` and can defer named provider MCP servers the same way. **Client** is a native `tool_search` declaration with `execution: "client"`, a function name, description, and optional parameters. Supply the browser's searchable function catalog as ordinary API Chat tools marked `defer_loading: true`. The gateway keeps the catalog off the initial Gemini request in Client mode. After approving the search call, return an array of matching function declarations as the tool output; the gateway uses only the names to choose canonical schemas from the request catalog. Keep the same declarations and assistant replay metadata on continuation. Client retrieval does not defer provider-executed MCP servers.

## Approval order

- **Responses:** The gateway emits a standard `mcp_approval_request` for both hosted and provider-native approvals. It shows the arguments, not a result. Continue with the original item and a matching `mcp_approval_response` in `input`; copy `response.metadata.streaik_mcp_approvals` into the top-level `streaik_mcp_approvals` request field. Keep the same caller, model and tool declarations. The hosted tool runs only on approval. For later history, include the completed `mcp_call`, with any matching receipt from `response.metadata.streaik_mcp_history` in the top-level `streaik_mcp_history` field. Do not include an old approval request or decision in later requests. A direct provider connection does not use the gateway proof fields.
- **API Chat:** A named MCP descriptor with `execution: "server"` asks for approval **before** execution if the provider requires it. Replay the provider-executed approval part once with the same input, tool metadata, decision and signature if supplied. The gateway sends the decision upstream and never runs that MCP tool locally. Gateway-hosted MCP and legacy native MCP declared in API Chat provider metadata retain result review: they execute **before** review and emit the input and completed output. Replay the same tool call and approval IDs, input, decision, signature if supplied, and the **client's output** on approval. Keep the same conversation ID, model, tool declarations, and caller in either case. Denying a result review does not undo execution. Ordinary client tool approvals are unchanged.
- **Messages and Chat Completions:** These endpoints do not accept approval continuations. If a call requires approval, it is not executed and the gateway returns a native error directing clients to Responses. Gateway-hosted MCP can run without approval only when both the descriptor and host policy permit it. Setting `require_approval` to `never` does not override the host's approval requirements.

The gateway keeps no per-approval records or cached outputs. Configure all replicas with the same ASP.NET Core Data Protection application name and key ring; BYOK continuations must also present the same provider credential. Native Responses proof issuance requires Data Protection (enabled by `AddStreaikReferences` or `AddStreaikHostedTools`). Pending execution proofs expire after one hour; completed history receipts remain verifiable while their keys are retained. A valid proof does not indicate whether a call was already dispatched. Clients must submit each active decision at most once and avoid automatically retrying an operation after an ambiguous failure.
