# streaik-gateway

A multi-provider **.NET AI gateway** exposing normalized endpoints for models, media, skills, agents and MCP capabilities.

No smart routing fairy. No shiny admin portal. No hidden logic maze. No code execution.
Just provider capabilities flattened, normalized hard and exposed through open contracts.
Stateless. Boring on purpose.

Access 150k+ models and provider-native capabilities from your favorite client.

**Documentation:** https://ai.streaik.net/scalar  
**Providers:** https://github.com/Streaik/streaik-providers  
**API:** https://ai.streaik.net

## Quick start

```bash
curl "https://ai.streaik.net/v1/chat/completions" \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $OPENAI_API_KEY" \
  -d '{
    "model": "openai/gpt-5.4-mini",
    "messages": [
      { "role": "user", "content": "Say hi" }
    ]
  }'
```

See the [API documentation](https://ai.streaik.net/scalar) for endpoints, authentication, request schemas and examples.

## Hosted tools

Add hosted tools to `tools`:

- `mcp` - connect a remote MCP server.
- `skills` - attach reusable instructions and files.
- `tool_search` / `resource_search` - find tools or MCP resources on demand.
- `resource_read` - optional Streaik MCP resource policy, not a model function. With no descriptor, resource handling is unchanged. Set `enabled: false` to skip new model-facing resource/template catalogs, searches, and reads. `execution: "client"` suppresses gateway resource handling; `"server"` allows it. Ordinary MCP tools and provider-native connectors are unaffected. Previously completed results retain their usual replay eligibility.
- `skill_discovery` - find and activate skills in the caller's Skills v1 catalog without changing configured skills or plugins.
- `select_model` - use a Decisions model to pick from two or more distinct `provider/model` IDs.

**Responses: look up a country with MCP.**

```json
{
  "model": "openai/gpt-5.4-mini",
  "input": "Use the MCP tool to look up Germany by its country code (DE).",
  "tools": [
    {
      "type": "mcp",
      "name": "mcp",
      "server_label": "countries",
      "server_url": "https://mcp.streaik.net/github-restcountries",
      "allowed_tools": ["github_rest_countries_get_detail"]
    }
  ]
}
```

**API Chat: add resource search alongside an MCP server with resources.**

```json
{
  "model": "openai/gpt-5.4-mini",
  "messages": [
    {
      "id": "1",
      "role": "user",
      "parts": [
        {
          "type": "text",
          "text": "Find resources about authentication."
        }
      ]
    }
  ],
  "tools": [
    {
      "name": "mcp",
      "inputSchema": {
        "type": "object",
        "mcp": {
          "server_label": "docs",
          "server_url": "https://your-mcp-server.example/mcp"
        }
      }
    },
    {
      "name": "resource_search",
      "inputSchema": {
        "type": "object",
        "resource_search": {}
      }
    }
  ]
}
```

**Responses: attach a Skill by ID. Replace the example ID with yours.**

```json
{
  "model": "openai/gpt-5.4-mini",
  "input": "Use the attached skill to complete the task.",
  "tools": [
    {
      "type": "skills",
      "name": "skills",
      "skills": [
        {
          "type": "skill_reference",
          "skill_id": "openai/skill_your_id"
        }
      ]
    }
  ]
}
```

**API Chat: enable Skill Discovery independently of configured skills.**

```json
{
  "model": "openai/gpt-5.4-mini",
  "messages": [
    {
      "id": "1",
      "role": "user",
      "parts": [
        {
          "type": "text",
          "text": "Find and activate a skill for creating presentations."
        }
      ]
    }
  ],
  "tools": [
    {
      "name": "skill_discovery",
      "inputSchema": {
        "type": "object",
        "skill_discovery": {}
      }
    }
  ]
}
```

**Responses: let a Decisions model pick the answering model.**

```json
{
  "model": "openai/gpt-6-luna",
  "input": "Explain why leaves change color.",
  "tools": [{
    "type": "select_model",
    "name": "select_model",
    "models": ["openai/gpt-4.1-mini", "openai/gpt-5.4-mini"]
  }]
}
```

## Run standalone on Windows

Run the gateway standalone on your own Windows machine. Download the latest standalone Windows x64 build:
[streaik-gateway-windows-x64.zip](https://github.com/Streaik/streaik-gateway/releases/download/latest/streaik-gateway-windows-x64.zip)

Provider credentials are loaded from: `%LOCALAPPDATA%\streaik\headers.json`  
Example: `{"X-OpenAI-Key":"sk-...","X-Anthropic-Key":"sk-ant-..."}`

Start `streaik.Gateway.Windows.exe` and use the same APIs locally at `http://localhost:5000`.

