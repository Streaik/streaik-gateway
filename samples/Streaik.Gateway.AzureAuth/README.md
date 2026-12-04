# Azure services in the Entra-authenticated gateway

Azure is opt-in. Configure any combination of the following sections under **AIServices → Azure**. Omit a section entirely to disable that capability. An incomplete configured section fails startup. None of these settings enables Azure in the public/BYOK or standalone Windows host.

| Environment variable | Purpose |
| --- | --- |
| `AIServices__Azure__Speech__Region` | Speech resource region, for example `westeurope`. Use a region supporting Azure Fast Transcription. |
| `AIServices__Azure__Speech__ApiKey` | Server-side Speech resource key. Supply via the deployment's secret configuration, not source control. |
| `AIServices__Azure__Speech__DefaultLocale` | Optional Speech locale; defaults to `en-US`. |
| `AIServices__Azure__Speech__DefaultVoice` | Optional Azure voice name; defaults to `en-US-AvaMultilingualNeural`. |
| `AIServices__Azure__Translator__ApiKey` | Server-side Translator resource key, independently of Speech. |
| `AIServices__Azure__Translator__Region` | Set this for regional or multi-service Translator resources; omit it for a global Translator resource. |
| `AIServices__Azure__SkillsStorage__ServiceUri` | HTTPS Blob service origin, such as `https://exampleaccount.blob.core.windows.net/`. Do not include a container path, SAS, or connection string. |
| `AIServices__Azure__SkillsStorage__ContainerName` | Name of a pre-created private container. Use a dedicated container for the gateway. |
| `AIServices__Azure__SkillsStorage__ManagedIdentityClientId` | Optional user-assigned managed identity client ID. Omit it to use the host's system-assigned identity. |

Grant the gateway identity **Storage Blob Data Contributor** at the container scope. Keep anonymous container access disabled. Skills do not use Speech or Translator credentials, do not receive the caller's Entra token at Blob Storage, and do not accept provider keys sent by clients. The gateway does not create containers or configure RBAC for you.

**This is a trusted-team library.** Every caller admitted by the gateway's Entra policy can list, use, upload, update, and delete every Azure skill. Limit Entra application access to the intended team. Consider enabling Blob soft delete and versioning for recovery before allowing writes.

## Clients

- **Speech:** select `azure/text-to-speech` on the existing OpenAI-compatible audio or Vercel speech endpoint. Use Azure voice names. Output formats are WAV (the default), MP3, Opus, and PCM. This does not add realtime or streaming speech support.
- **Transcription:** select `azure/speech-to-text` on the existing OpenAI-compatible audio or Vercel transcription endpoint. Supply a supported audio file (such as WAV, MP3, FLAC, Ogg, M4A, or WebM) and optionally its locale, for example `nl-NL`. Transcription is a single upload, not a live session.
- **Text translation:** send ordinary user text to `azure/translate-to-<language>` through the existing chat surfaces, for example `azure/translate-to-nl`. The model list discovers targets from Azure Translator. Streaming-compatible clients receive the completed translation in their normal stream format, not a live token stream.
- **Skills:** send multipart `files` to `/v1/skills` with `X-Streaik-Provider: azure`. Use one ZIP or directory files with a single valid `SKILL.md`, including the skill name and description in YAML frontmatter. ZIPs can have a root manifest or one folder named after the skill. JSON filenames and URLs are not accepted as Azure uploads. For later requests, URL-encode the qualified skill ID (including the slash) as one route segment. Hosted skill references take the ordinary, unencoded qualified ID.
- **Versions:** the first version is the default. Uploading another version leaves the default unchanged unless you send the multipart `default` field as `true`. A request for content without a version uses the default; use `latest` to select the most recent remaining version. To delete the current default, first select another default or delete the skill. Mutations that race may return HTTP 409; refresh before retrying.

## Migration and rollout

1. Provision the private container, configure the gateway identity and RBAC, and set only the sections you intend to use.
2. Export each AIHappey skill version as a ZIP or package its Blob files using the original skill root and manifest. Import the first package via the skill create route, then upload the remaining packages in order using the version create route. Set the intended default afterward. Streaik assigns new skill IDs and version numbers; update client references and keep an old-to-new mapping if needed.
3. Use a signed-in client to smoke-test listing, download, and a disposable create/delete round trip. Test media separately if enabled. AIHappey containers are not modified or read in place.

Streaik manages a versioned namespace inside the container. A small index per skill points to immutable version ZIPs and is updated with a Blob ETag. A failed or interrupted mutation can leave an unreferenced ZIP. If storage housekeeping is needed, stop writers first and compare bundles against all current indexes before removing unreferenced data. Do not apply a blanket age-based deletion rule to the bundle prefix: an old ZIP may still be a default version.
