# Native anime integration (SNX-FEAT-001)

## Light fork — upstream first

* Keep the fork's develop branch synchronized with Sonarr/Sonarr, without fork-specific commits.
* Use a separate feature/integration branch based on a recorded upstream revision.
* Replay the small native patch set on each upstream update, run upstream and new tests, review conflicts, then promote a versioned candidate.
* Preserve upstream license, API, database, download, quality and import mechanisms. Do not fork unrelated services.
* No deployment or release before review. No external Python service, script, schedule file or extra container is part of the target architecture.

## Native provider and evidence

The existing AniList import-list query builder, native HTTP client, rate limiter, cache manager and metadata identifiers are reused. The new query retrieves paginated airing dates from AniList. A 429 defers subsequent uncached requests rather than shortening Retry-After. Only validated pages enter the cache. Freshness is measured from the start of source retrieval, not from subsequent cache reads. The existing episode refresh event feeds a conservative candidate cache. Candidate data alone never authorizes release decisions.

## Reviewed ranges and effective dates

Two native configuration keys are introduced: EnableAnimeAiringIntegration (false by default) and ReviewedAnimeAiringMappings (empty by default). No UI/API configuration surface is added yet. The internal string format is a semicolon-separated list of six positive integers per row:

    TVDB-series:season:first-target-episode:last-target-episode:AniList-id:MAL-id

Example (synthetic only): 20:2:1:12:41:31;20:2:13:14:40:30

Each row represents an explicitly reviewed complete AniList part with source numbering starting at 1. The source must have a known episode count matching the range. Source IDs must be unique across rows; target ranges must not overlap. The native refresh command (scheduled every 30 minutes, no-op when disabled) validates the whole-library source ownership including unmonitored and non-anime series, cross-references the existing Sonarr series IDs and the exact episode IDs, validates live schedule identity and stores an in-memory evidence snapshot. Missing source dates stay unavailable. Source evidence expires after at most two hours. No network request is performed by the release decision engine. Changed mapping configuration, episode identity or series source IDs invalidates matching evidence. On restart, evidence is unavailable until a refresh completes.

The resolver returns managed/available, managed/unavailable or unmanaged. Managed releases must have current source evidence and cannot be accepted before the schedule, even with negative native grace or when the native air-date release profile is disabled. Positive native grace still applies. The original air-date and full-season specifications and anime season search use the resolver. Unmanaged episodes retain the native path. Unknown evidence within a reviewed range fails closed. Invalid nonempty configuration currently blocks regular anime release decisions while enabled; validation/UI must prevent invalid configuration before deployment.

## Limits and remaining gates

No persisted TVDB dates, monitoring, episode file records, quality or import behavior are modified. Calendar (API/UI/ICS), global Wanted SQL queries, per-series missing search, automatic recovery search and UI configuration are not integrated yet. Forced/manual-grab paths and full RSS pipeline still need isolated integration testing. A published timestamp is not proof of actual broadcasting or authentic release content.

The reviewed range format is not automatic season membership proof; it requires prior operator review. Cross-library ownership is checked at each native refresh. Relevant native series/episode events synchronously invalidate the ownership snapshot; bulk imports invalidate it conservatively because their event contains only IDs. A metadata revision guard prevents a concurrent refresh from publishing superseded evidence. Unrelated series updates preserve the current snapshot. This is intentionally conservative: mapped-series metadata refreshes may temporarily block managed releases until the next successful scheduled refresh. Event coverage and ordering must still be verified in a running Sonarr instance; changes that bypass these events are not covered. In-memory evidence may be unavailable during startup/outage and block otherwise legitimate downloads/upgrades within the selected scope. The previous candidate event cache is diagnostic only and needs consolidation with the reviewed refresh path before release. No production activation is authorized.

The legacy external file-overlay experiment remains isolated on its earlier branch.
