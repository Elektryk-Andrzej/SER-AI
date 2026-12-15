# Find SER symbols

The AI and MCP tool `ser_find` accepts `query` and an optional `limit` (default 10,
maximum 50). It searches the installed SER catalogue and returns structured
records with names, descriptions, help queries, owners and integration needs.
Local search works without any additional key.

To enable Jev relevance scoring, set these fields in your private `ser-ai.json`:

```json
{
  "JevApiKey": "your TypeSafe key",
  "JevModel": "jev-latest",
  "JevBatchSize": 32,
  "JevTimeoutSeconds": 12
}
```

Keep the key out of source control. Leave it empty to use local search. Enabling
Jev sends the query and candidate catalogue metadata to TypeSafe and incurs that
provider's usage charges. It does not send chat history, scripts or live game
values. Usage logs include input/output token counts, but no key or response body.
These separate Jev tokens are not charged to the bot's existing per-user chat quota.

Scoring uses independent Score questions, each explicitly containing its candidate.
SER retains exact matches and supplies every returned record. Jev never writes SER
syntax. Failure, invalid responses, rate limiting and timeouts return local matches.
The result includes `UsedScorer` and `FallbackReason` so callers can tell which path ran.

Requests contain 1–64 candidates, with at most four HTTP requests in flight and
8192 candidates per search. One deadline covers all batches (1–60 seconds). Large
catalogues or slow responses can fall back to local search. There are no automatic
retries within a search. Responses are capped at 512 KB per batch. Scores, level
descriptions, probabilities, confidence, answer IDs and usage are validated before
use. Confidence is uncertainty metadata, not proof that a match is correct.

Contract checked against the official [API reference](https://docs.typesafe.ai/api)
and [Score documentation](https://docs.typesafe.ai/primitives/score) on 2026-09-22.
The API documents 2–10 Score levels; this adapter uses three. The batching and
concurrency caps above are client limits, not claims about account rate limits.

Build against a specific freshly built SER assembly with
`-p:SerAssemblyPath=<absolute path to SER.dll>`, or keep `SER.dll` in your
`SL_REFERENCES` directory on the same version for offline runtime loading and
tests. The shared tool calls
SER with a null scorer when unconfigured and creates the Jev adapter per call
when configured. It does not register a global handler.

Tests use mocked HTTP and the actual SER assembly for offline catalogue and tool
integration checks. They do not measure live Jev relevance quality or latency.
