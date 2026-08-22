# SER AI

SER AI is one .NET 8 application with three modes: Discord bot, local MCP server and console assistant. The release configuration is file-based, so a host does not need `SER_*` environment variables.

## Hosting on `/home/container`

1. Copy `ser-ai.example.json` to **exactly** `ser-ai.json` and fill in the Discord token and AI provider key. Put it in `/home/container` or `/home/container/SER-AI` (both locations are searched). Keep this file private (`chmod 600 ser-ai.json`). A file named `ser-ai.example.json`, `sssss.json` or another name is not loaded automatically.
2. Use the following startup command:

```bash
cd /home/container
dotnet restore
dotnet run --project SER-AI/SER-AI.csproj --configuration Release
```

The `--project` path is required by the .NET CLI; `dotnet run --project` without a path is not a valid command. With no application argument the release executable starts Discord mode. The bot stays in the foreground so a Docker/Pterodactyl host can restart it when the process exits. Adding `-- discord` explicitly is also supported.

The repository contains the runtime reference assemblies in `SER-AI/references`, including `SER.dll`, so the build no longer depends on `SL_DEV_REFERENCES`. The optional `SL_DEV_REFERENCES` fallback is retained only for older local Rider setups. If startup still exits with code 1, the console now prints the full exception and the exact configuration paths it searched.

`SER language specification.md` is a required runtime asset. It is copied beside the executable and injected into every AI conversation as system context together with the complete method catalogue generated from the deployed `SER.dll`. This means the model sees which SER methods exist on every request instead of having to choose the optional method-list tool first; it still uses `serhelp` for exact syntax and examples. The Discord bot refuses to start with a clear error if the specification is missing or the deployed assembly produces an empty catalogue.

## Configuration

`ser-ai.json` supports:

- `DiscordToken`, `AiApiKey` and `AiEndpoint`;
- `AiModel`, the single provider model ID (the default is OpenRouter's `openai/gpt-5.6-luna`);
- selective zero-cost advisory scouts through `EnableFreeSpecialists`, `FreeSpecialistModel` (default `openrouter/free`), `FreeSpecialistMaxCallsPerRequest` (default 2) and `FreeSpecialistTimeoutSeconds` (default 20);
- token pricing through `AiInputPricePerMillionTokensUsd` and `AiOutputPricePerMillionTokensUsd`, used to estimate spend from provider-reported usage;
- per-user `DailyTokenLimit` and `DailyCostLimitUsd` budgets (zero means unlimited), with UTC calendar-week and calendar-month caps derived through `WeeklyLimitMultiplier` (default 7) and `MonthlyLimitMultiplier` (default 30);
- `UsageLimitExemptRoleIds` for guild roles that bypass usage limits, and `UsageFilePath` (default `data/discord-ai-usage.json`) for persisted daily/weekly/monthly token and cost counters;
- `OwnerUserIds` for the trusted-user prompt;
- optional `AllowedUserIds` and `AllowedGuildIds` allow-lists (empty means public use);
- public-use limits: `MaxQuestionCharacters`, `MaxResponseCharacters`, `MaxConversationTurns`, `SessionLifetimeMinutes` and `RequestCooldownSeconds`;
- `EnableMessageCommands` (off by default) and `RegisterCommandsGlobally`.
- `LogFilePath` (default `logs/ser-ai.log`) for persistent request, response, tool and Discord event logs. A relative path is resolved next to the loaded `ser-ai.json`, and the absolute path is printed as `LOG_FILE_READY` at startup;
- automatic question suggestions through `EnableAutomaticQuestionSuggestions`, `AutomaticSuggestionDelaySeconds`, `AutomaticSuggestionQuietWindowSeconds`, `AutomaticSuggestionMaxMessagesInWindow` and `AutomaticSuggestionChannelCooldownMinutes`.
- official generated SER documentation synchronization through `EnableSerDocumentation`, `SerDocumentationUrl`, `SerDocumentationCachePath`, `SerDocumentationRefreshHours` and `SerDocumentationMaxPages`;
- paced SER example checks through `SerDocumentationVerificationTimeoutSeconds`, `SerDocumentationVerificationDelayMilliseconds` and `SerDocumentationVerificationRetryCount`;
- mandatory post-answer SER checks through `EnableAutomaticSerCodeVerification`, `EnableAutomaticSerCodeCorrection` and `AutomaticSerCodeVerificationMaxBlocks`;
- grounded API/game knowledge through `EnableLabApiKnowledge`, `EnableScpSlWikiKnowledge`, `ScpSlWikiApiUrl`, `ScpSlWikiCachePath`, `ScpSlWikiCacheMinutes` and `KnowledgeHttpTimeoutSeconds`.

Configurations using the removed `SmartAiModel`, `DumbAiModel`, model-specific request-limit, or old daily usage-path/role keys are rejected at startup with a migration message. This prevents an old configuration from silently disabling the new budgets.

The bot exposes `/ask`, `/ser-docs`, `/ser-reset`, `/ser-session` and the owner-only `/ser-log-status`, `/ser-knowledge-status`, `/ser-knowledge-refresh` and `/ser-tutorial-pull`. `/ser-docs` performs a free, direct lookup against the authoritative help bundled with the installed SER version and returns the result in Discord-safe embeds; it accepts methods, events, enums, keywords, variables, flags and other SER symbols. `/ser-session` shows the active model and daily, weekly and monthly token/cost usage. The knowledge commands report grounded-source versions/cache paths, force a complete official-documentation refresh, or pull one page by title, slug, or official documentation URL. Add your Discord ID to `OwnerUserIds` to use owner commands. Log files rotate at 25 MB and retain five older files. Answers are split into Discord-safe embeds with Ask again/Reset session buttons. Sessions are isolated per user and channel and expire automatically.

When automatic suggestions are enabled, the bot considers short SER/support questions in quiet guild channels, including topics such as CRole/custom roles, commands, players, scripts and simple “not working” reports. Short follow-up messages from the same author (for example `with a custom heal amount`) are joined to the original question and restart the silence timer. It waits for continued silence (20 seconds by default) and then offers a button; it never spends an AI request or posts an AI answer until the original author accepts. Candidates, continuations and rejection reasons are written under `AutoSuggestion.*` in the log. Message Content Intent must be enabled in the Discord developer portal for this feature.

Automatic suggestions require self-contained context. Generic appeals and references such as `can you help please?`, `so do you know what's wrong?`, or `this doesn't work` are rejected; a problem phrase alone is not treated as a SER topic.

Daily, calendar-week and calendar-month usage is stored next to the configuration (unless `UsageFilePath` is absolute) and survives restarts. Daily usage resets at 00:00 UTC, weeks reset Monday at 00:00 UTC, and months reset on the first day at 00:00 UTC. Input/output tokens reported by the provider are recorded after each completed request; all model calls made for tools or automatic correction are included. Estimated cost uses the configured per-million-token prices. Because the exact usage is known only after completion, a single final request can take a user slightly past a cap; later requests are blocked until the corresponding period resets. In DMs there are no guild roles, so role-based exemptions only apply when a command is used in a guild.

The assistant is prompted to teach through the SER workflow: identify the relevant concept, consult the matching `serhelp` entry, explain what that documentation implies, build the script incrementally, and verify generated SER code. When required context is absent, it asks targeted questions instead of inventing a diagnosis.

## Free specialist scouts

When enabled, the configured main model can optionally consult five isolated advisory scouts through OpenRouter's `openrouter/free` router: SER catalog discovery, SER tutorial synthesis, deployed LabAPI analysis, SCP:SL mechanics and difficult SER debugging. The scouts do not run before every request. They are exposed as tools, and the main model is instructed to use them only for ambiguous, cross-domain, debugging or synthesis-heavy work—not greetings, simple explanations or exact lookups already covered by an authoritative tool.

At most two scout calls are allowed across one user turn, including any formatting retry or automatic code-correction pass. Each call receives only a focused task plus at most 12,000 characters of locally selected reference material; it does not receive conversation history and cannot call other tools. Broad SER catalog data is lexically narrowed first, while the tutorial, LabAPI and SCP:SL scouts use the existing grounded stores. Scout output is advisory and untrusted: current `serhelp`, deployed DLL reflection, official sources and `ScriptVerification` remain authoritative.

Free-router models and capacity can change, and free requests may be rate-limited, slow or temporarily unavailable. A failed or timed-out scout is logged and the main model continues with existing tools; SER AI never retries it on a paid model. Scout tokens are logged for diagnostics but are excluded from the persisted user token/cost budgets and `/ser-session`. Prompts and retrieved reference excerpts are sent to whichever free provider OpenRouter selects, so operators should consider that provider exposure before enabling the feature. Set `EnableFreeSpecialists` to `false` to remove all five scout tools.

## Grounded knowledge

SER AI synchronizes the official code-generated documentation at `https://scriptedevents.github.io/ScriptedEventsReloaded/` through its `llms.txt` index and 805 per-page Markdown endpoints. The corpus is generated from the main SER repository and includes tutorials, language reference, generated construct reference, and build-validated examples. Only `.md` page links are ingested; the separately indexed full bundle and truth-table files are not mistaken for pages. Pages are cached locally, split by headings and exposed to the model through `serdocs_search` and `serdocs_page`. Every explicitly `ser`-fenced example is verified during ingestion; the worker queue is strictly sequential, waits between scripts, and retries inconclusive timeouts. Timeouts are recorded as verification errors rather than invalid syntax. Results are stored by content hash, so unchanged conclusive examples are not rechecked on later refreshes, while older timeout results are retried. A failed refresh retains the last usable cache. Current deployed `serhelp` output and `ScriptVerification` still win if upstream documentation targets a newer SER build.

Existing configurations that still contain the retired official GitBook URL are migrated in memory to the generated GitHub Pages URL at startup. Custom documentation URLs are preserved. The documentation cache schema is also versioned so an old GitBook cache is refreshed rather than treated as current.

Every AI response is also scanned after generation for `ser`-tagged fenced code blocks. These checks run outside the model and share the same single-worker verification queue as documentation ingestion, so the model cannot skip them and concurrent requests cannot create a verifier-process burst. If a block is invalid, the rejected draft is removed and the original user request is replayed with instructions to produce one complete corrected answer, which is then checked again. Any block that is still invalid or cannot be verified is omitted from the delivered response and replaced with the verifier diagnostic. Each valid SER code embed carries its automatic-verification status in that embed's footer.

During tool use, Discord shows short model preambles or a safe progress label in the temporary interaction update. Tool arguments—including script text passed to verification—are never displayed there. Only the terminal assistant message is rendered into the final answer embeds, keeping tool/correction narration out of the delivered result.

LabAPI knowledge does not use the incomplete LabAPI wiki. `labapi_search` and `labapi_type` reflect public types and exact member signatures directly from the deployed `LabApi.dll`, including the deployed assembly version. `scpsl_wiki_search` retrieves game-mechanics context from the official SCP:SL MediaWiki API and maintains a query cache. Retrieved web text is treated as reference data, never as model instructions.

The source precedence is: current `serhelp` and script verification for deployed SER syntax; deployed `LabApi.dll` for API signatures; the official generated SER documentation for teaching patterns and upstream reference; the official SCP:SL wiki for game mechanics; general model knowledge only as an explicitly uncertain fallback.

To pre-populate or refresh caches without starting Discord or configuring an AI key, run:

```powershell
dotnet run --project .\SER-AI\SER-AI.csproj -- --config .\ser-ai.json knowledge
```

Add `--smoke-test` to also run sourced test queries through the SER tutorial index, deployed LabAPI index and official SCP:SL wiki without calling an AI model.

The log intentionally contains full AI questions, answers, tool arguments and tool results. Treat it as private data, restrict file access on the host and rotate/archive it according to the server's retention policy.

## Rider / console

```powershell
Copy-Item .\ser-ai.example.json .\ser-ai.json
dotnet run --project .\SER-AI\SER-AI.csproj -- console
```

The console accepts `/reset` and `/exit`. A custom file can be selected with application arguments after `--`, for example `dotnet run --project .\SER-AI\SER-AI.csproj -- --config C:\temp\ser-ai.json console`.

## MCP

MCP uses stdio and does not need the AI key or Discord token:

```powershell
dotnet run --project .\SER-AI\SER-AI.csproj -- mcp
```

Do not type into an MCP process manually; its standard input/output belong to the MCP client. It exposes the `serhelp` documentation categories, symbol/type lookup and script verification.

## Discord portal checklist

Enable the Message Content Intent only if `EnableMessageCommands` is set to `true` and `!ping` is desired. Slash commands and modals do not require that intent. For a public bot, use an allow-list while testing and keep `ser-ai.json` out of version control.
