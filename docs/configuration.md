# Configuration, Hosting & Operations

This guide covers full configuration keys, container hosting, grounded-knowledge internals, free specialist scouts, and Discord portal setup for **SER AI**.

For symbol search (`ser_find` / TypeSafe Jev), see [ser-find.md](ser-find.md).  
For Raspberry Pi 4 (ARM64 Linux) packaging and `systemd` setup, see [../deploy/pi/DEPLOYMENT.md](../deploy/pi/DEPLOYMENT.md).

---

## Building & References (`SL_REFERENCES`)

Game and plugin assemblies (`SER.dll`, `LabApi.dll`, `Assembly-CSharp.dll`, Unity modules, Harmony, UCR) are **not tracked in Git**. Builds resolve them in the following order:

1. `SL_REFERENCES` environment variable (standard *SCP: Secret Laboratory* plugin convention),
2. `SL_DEV_REFERENCES` environment variable (legacy fallback),
3. Optional local `SER-AI/references/` directory.

To build against a specific `SER.dll` without replacing the one in `SL_REFERENCES`, pass `-p:SerAssemblyPath=<absolute path to SER.dll>`.

`SER language specification.md` is a required runtime asset copied next to the executable and injected into every AI conversation alongside the complete method catalogue generated from the deployed `SER.dll`. The bot refuses to start with a clear diagnostic if the specification is missing or the deployed assembly produces an empty catalogue.

---

## Hosting on `/home/container` (Docker / Pterodactyl)

1. Copy `ser-ai.example.json` to **exactly** `ser-ai.json`, fill in `DiscordToken` and `AiApiKey`, and place it in `/home/container` or `/home/container/SER-AI` (both locations are searched). Keep this file private (`chmod 600 ser-ai.json`).
2. Ensure runtime assemblies are available (either via a locally published self-contained build, `SL_REFERENCES`, or by placing them into `SER-AI/references/` on the host).
3. Start the bot:

```bash
cd /home/container
dotnet restore
dotnet run --project SER-AI/SER-AI.csproj --configuration Release
```

With no application argument, the Release build starts Discord mode and stays in the foreground so a container supervisor can restart it on exit (`-- discord` is also supported).

---

## `ser-ai.json` Reference

- **Credentials & Main Model**
  - `DiscordToken`, `AiApiKey`, `AiEndpoint` (default OpenRouter `https://openrouter.ai/api/v1`)
  - `AiModel` (default `openai/gpt-5.6-luna`)
  - `JevApiKey`, `JevModel`, `JevBatchSize`, `JevTimeoutSeconds`: optional TypeSafe relevance reranker for `ser_find` (see [ser-find.md](ser-find.md))
- **Free Specialist Scouts**
  - `EnableFreeSpecialists`, `FreeSpecialistModel` (default `openrouter/free`), `FreeSpecialistMaxCallsPerRequest` (default `2`), `FreeSpecialistTimeoutSeconds` (default `20`)
- **Pricing & FinOps Budgets**
  - `AiInputPricePerMillionTokensUsd`, `AiOutputPricePerMillionTokensUsd`
  - Per-user `DailyTokenLimit` and `DailyCostLimitUsd` (`0` = unlimited)
  - `WeeklyLimitMultiplier` (default `7`) and `MonthlyLimitMultiplier` (default `30`) for UTC calendar-week and calendar-month caps
  - `UsageLimitExemptRoleIds` (guild roles exempt from limits; not applicable in DMs)
  - `UsageFilePath` (default `data/discord-ai-usage.json`)
- **Access & Public-Use Limits**
  - `OwnerUserIds` (enables owner-only commands and trusted-user prompt)
  - `AllowedUserIds`, `AllowedGuildIds` (empty = public use)
  - `MaxQuestionCharacters`, `MaxResponseCharacters`, `MaxConversationTurns`, `SessionLifetimeMinutes`, `RequestCooldownSeconds`
  - `EnableMessageCommands` (off by default), `RegisterCommandsGlobally`
- **Logging**
  - `LogFilePath` (default `logs/ser-ai.log`, resolved relative to `ser-ai.json`; printed as `LOG_FILE_READY` at startup)
  - Rotates at 25 MB and retains 5 older files. Logs contain full prompts, answers, tool arguments, and results. Treat them as private data.
- **Proactive Question Suggestions**
  - `EnableAutomaticQuestionSuggestions`, `AutomaticSuggestionDelaySeconds` (default `20`), `AutomaticSuggestionQuietWindowSeconds`, `AutomaticSuggestionMaxMessagesInWindow`, `AutomaticSuggestionChannelCooldownMinutes`
- **Official SER Documentation & Verification**
  - `EnableSerDocumentation`, `SerDocumentationUrl`, `SerDocumentationCachePath`, `SerDocumentationRefreshHours`, `SerDocumentationMaxPages`
  - `SerDocumentationVerificationTimeoutSeconds`, `SerDocumentationVerificationDelayMilliseconds`, `SerDocumentationVerificationRetryCount`
  - `EnableAutomaticSerCodeVerification`, `EnableAutomaticSerCodeCorrection`, `AutomaticSerCodeVerificationMaxBlocks`
- **LabAPI & SCP:SL Wiki Knowledge**
  - `EnableLabApiKnowledge`, `EnableScpSlWikiKnowledge`, `ScpSlWikiApiUrl`, `ScpSlWikiCachePath`, `ScpSlWikiCacheMinutes`, `KnowledgeHttpTimeoutSeconds`

Legacy keys (`SmartAiModel`, `DumbAiModel`, model-specific request limits, or old usage-path/role keys) are rejected at startup with a migration error so budgets are never silently disabled.

---

## Discord Commands, Sessions & Budgets

- **Public commands:**
  - `/ask`: ask a SER question (isolated per user and channel, expires automatically; splits long responses into Discord-safe embeds with **Ask again** / **Reset session** buttons).
  - `/ser-docs`: free, direct lookup against the bundled `SER.dll` help system (methods, events, enums, keywords, variables, flags).
  - `/ser-reset`: resets the active conversation session.
  - `/ser-session`: displays the active model and daily/weekly/monthly token & cost usage.
- **Owner-only commands (`OwnerUserIds`):**
  - `/ser-log-status`, `/ser-knowledge-status`, `/ser-knowledge-refresh`, `/ser-tutorial-pull`.
- **Quiet-channel suggestions:**
  - Monitors quiet guild channels for self-contained SER/support questions, merges short follow-up messages from the same author, waits for continued silence (20 s default), and posts a confirmation button. Never spends an AI request until the original author clicks accept. Generic appeals (`can you help please?`, `this doesn't work`) are rejected. Logged under `AutoSuggestion.*`.
- **Usage persistence:**
  - Daily caps reset at `00:00 UTC`, weekly on Monday `00:00 UTC`, monthly on day 1 at `00:00 UTC`. Provider-reported input/output tokens across all tool calls and auto-correction passes are counted. Free scout and Jev tokens are logged separately and excluded from user chat quotas.

---

## Free Specialist Scouts

When enabled, the main model can optionally consult five isolated advisory scouts via OpenRouter's `openrouter/free` router:

1. SER catalog discovery
2. SER tutorial synthesis
3. Deployed LabAPI analysis
4. SCP:SL mechanics
5. Difficult SER debugging

Guardrails:
- Capped at **2 calls per user turn** (including formatting retries and auto-correction).
- Receives only a focused task and at most **12,000 characters** of locally narrowed reference material, with no conversation history and no tool access.
- Output is strictly advisory; deployed `serhelp`, DLL reflection, official docs, and `ScriptVerification` remain authoritative.
- Failures or timeouts are logged and skipped without retrying on a paid model. Note that prompts and retrieved excerpts go to whichever free provider OpenRouter selects; disable `EnableFreeSpecialists` in environments with strict provider-exposure requirements.

---

## Grounded Knowledge Pipeline

Source-of-truth precedence:
1. Deployed `serhelp` & `ScriptVerification` (`SER.dll`): authoritative for installed SER syntax.
2. Deployed `LabApi.dll` reflection (`labapi_search`, `labapi_type`): exact public types, member signatures, and assembly version.
3. Official generated SER docs (`https://scriptedevents.github.io/ScriptedEventsReloaded/`) via `llms.txt` and 805 per-page Markdown endpoints (`serdocs_search`, `serdocs_page`). Fenced `ser` examples are verified sequentially during ingestion and cached by content hash; failed refreshes retain the last usable cache. Legacy GitBook URLs are migrated automatically at startup.
4. Official SCP:SL MediaWiki API (`scpsl_wiki_search`): cached game-mechanics context treated strictly as untrusted reference data, never model instructions.
5. General model knowledge: explicitly uncertain fallback only.

Post-answer verification runs outside the model through the same single-worker verification queue as documentation ingestion. Invalid drafts are dropped and replayed with verifier diagnostics; blocks that still fail or cannot be verified are omitted and replaced with the verifier diagnostic. During tool execution, temporary Discord progress updates never expose tool arguments or unverified scripts.

Pre-populate or test caches without a Discord token or AI key:

```powershell
dotnet run --project .\SER-AI\SER-AI.csproj -- --config .\ser-ai.json knowledge --smoke-test
```

---

## Discord Portal Checklist

- Enable **Message Content Intent** only if `EnableAutomaticQuestionSuggestions` or `EnableMessageCommands` is enabled. Slash commands and modals do not require it.
- Keep `ser-ai.json` out of version control and use allow-lists while testing in production guilds.
