## Architectural principles

- Prefer native protocol contracts and raw provider passthrough wherever possible.
- Keep the gateway stateless. Preserve provider metadata and session references for lossless replay.
- Maximize provider coverage across applicable endpoints. Reuse shared adapters and provider implementations without duplicating provider-specific logic.
- Maximize model and capability coverage on /api/chat and, wherever supported by the respective protocols, on /v1/chat/completions, /v1/messages and /v1/responses, using protocol-native request and response structures for all model types.
- Default to inline media output (Base64 where applicable), downloading provider-hosted output URLs when necessary, unless explicitly requested otherwise by the client and within the applicable protocol contracts.
- Always reuse existing architectural patterns, adapters and transport mechanisms. Never introduce new endpoints, custom HTTP headers, proprietary protocol extensions or alternative state management mechanisms without explicit approval. New provider capabilities must fit within the existing architecture.
- Do not update the readme unless explicitly requested.
