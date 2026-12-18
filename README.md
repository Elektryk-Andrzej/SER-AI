# SER AI

## What is SER AI?

SER AI is an LLM-powered assistant built to help users create and debug scripts in **SER** (the scripting language from [Scripted Events Reloaded](https://github.com/ScriptedEvents/ScriptedEventsReloaded) for *SCP: Secret Laboratory* servers).

Generic LLMs struggle with niche, fast-moving scripting languages: they guess method names, mix up syntax, and produce scripts that fail to run. SER AI solves this by loading a live `SER.dll` instance (alongside `LabApi.dll`) headless via Harmony patches, giving it:

1. **Up-to-date documentation straight from the assembly:** exact methods, events, enums, flags, and LabAPI signatures reflected directly from the deployed build, backed by the official 805-page generated docs (`llms.txt`) and the SCP:SL wiki.
2. **Direct, out-of-band code verification:** every generated `ser` code block is checked against the real SER verifier outside the model; invalid drafts are replayed with compiler diagnostics for automatic correction, and broken code is quarantined instead of shown to users.
3. **Multiple interfaces in one .NET 8 app:** runs as a public Discord bot (`/ask`, `/ser-docs`, sessions, per-user token/cost budgets, zero-token proactive suggestions), a local **MCP server** over stdio (`ModelContextProtocol.Server`), or an interactive console CLI.
4. **Built for cost control and reliability:** uses optional zero-cost advisory scouts (`openrouter/free`, capped per turn), hybrid symbol search (`ser_find`) with automatic local fallback, and runs self-contained on Linux including **Raspberry Pi 4 (ARM64)**.

### Examples

| Verified SER script generation | Direct assembly docs (`/ser-docs`) | Grounded refusal (no hallucinated APIs) |
| :---: | :---: | :---: |
| ![Verified SER script generation](docs/images/example-verified-script.png) | ![Direct SER assembly documentation lookup](docs/images/example-ser-docs.png) | ![Grounded refusal for missing raycast method](docs/images/example-no-hallucination.png) |

<details>
<summary>More examples (multilingual debugging with multiple verified snippets)</summary>

![Multilingual debugging in Spanish](docs/images/example-spanish-debug.png)

</details>

---

## Architecture

```mermaid
flowchart LR
    User["Discord / MCP / CLI"] --> Agent["Microsoft.Extensions.AI Agent Loop (OpenRouter)"]
    Agent --> Tools["Grounded Tools: SER.dll, LabApi.dll, llms.txt (805 pages), ser_find, Wiki, Free Scouts"]
    Agent --> Verifier["Out-of-Band SER Verifier (Headless Harmony Runtime)"]
    Verifier -->|Valid| Out["Deliver Verified Embeds"]
    Verifier -->|Invalid| Fix["Auto-Correct with Diagnostics"]
    Fix --> Verifier
    Verifier -->|Still Invalid| Quar["Quarantine Block + Diagnostic"]
```

Key pieces under the hood:
* **AI & MCP stack:** Built on `Microsoft.Extensions.AI` (`IChatClient`, `UseFunctionInvocation`) and the official C# `ModelContextProtocol.Server`.
* **Source-of-truth precedence:** Deployed `serhelp` & verifier -> live `LabApi.dll` reflection -> official generated `llms.txt` docs -> cached SCP:SL MediaWiki (strictly treated as reference data, never instructions).
* **Hybrid search (`ser_find`):** Canonical SER catalogue lookup with optional parallel-batched TypeSafe Jev reranking, mathematical probability validation, and graceful local fallback.
* **Cross-architecture deployment:** Custom `Mono.Cecil` packaging & SHA-256 audit tool (`tools/Arm64Pack`) that re-emits unsigned managed-only x64 game DLLs as AnyCPU for ARM64 Linux, plus an offline `self-test` mode and 18 unit/integration tests (`SER-AI.Tests`).

---

## Quick Start

1. **Set `SL_REFERENCES`** to your local *SCP: Secret Laboratory* / LabAPI / SER references directory (game and plugin DLLs are not committed to Git; override `SER.dll` via `-p:SerAssemblyPath=<path>` if needed).
2. **Create `ser-ai.json`** by copying `ser-ai.example.json` and filling in `DiscordToken` and `AiApiKey` (not needed for `mcp`, `self-test`, or `knowledge` modes).
3. **Run the mode you need:**

```powershell
# Discord bot (default in Release)
dotnet run --project .\SER-AI\SER-AI.csproj --configuration Release

# Local MCP server over stdio (no API key or Discord token required)
dotnet run --project .\SER-AI\SER-AI.csproj -- mcp

# Interactive console assistant
dotnet run --project .\SER-AI\SER-AI.csproj -- console

# Offline self-test (loads SER/LabAPI and runs verification workers with zero network calls)
dotnet run --project .\SER-AI\SER-AI.csproj -- self-test

# Automated test suite
dotnet test .\SER-AI.Tests\SER-AI.Tests.csproj -c Release
```

---

## Documentation

* **[Configuration, Hosting & Operations](docs/configuration.md):** full `ser-ai.json` reference, Docker/Pterodactyl hosting, FinOps budgets, free specialist scouts, grounded-knowledge details, and Discord portal checklist.
* **[Symbol Search (`ser_find`)](docs/ser-find.md):** local catalogue search and optional TypeSafe Jev relevance scoring.
* **[Raspberry Pi ARM64 Deployment](deploy/pi/DEPLOYMENT.md):** building self-contained ARM64 packages (`scripts/Publish-RaspberryPi.ps1`), offline target checks, and `systemd` setup.
