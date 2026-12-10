# Native anime integration (SNX-FEAT-001)

## Light fork — upstream first

* Keep the fork's develop branch synchronized with Sonarr/Sonarr, without fork-specific commits.
* Use a separate feature/integration branch based on a recorded upstream revision.
* Rebase or replay only the small native patch set on each upstream update, run upstream and new tests, review conflicts, then promote a versioned candidate.
* Preserve upstream license, API, database, download, quality and import mechanisms. Do not fork unrelated services.
* No deployment or release before review. No external Python service, script, schedule file or extra container is part of the target architecture.

## Native foundation

The existing AniList import-list query builder, native HTTP client, rate limiter, cache manager and metadata identifiers are reused. The new query retrieves paginated airing dates from AniList. A 429 defers subsequent uncached requests rather than shortening Retry-After. Only complete validated pages enter the cache. The existing episode refresh event feeds a conservative candidate cache. The native configuration switch EnableAnimeAiringIntegration defaults to false and is not exposed as a user-facing switch yet.

Initial resolution requires a monitored anime, exactly one positive AniList ID and MAL ID, one regular season with contiguous episode numbering, positive unique TVDB episode IDs, exact source MAL cross-reference, matching known episode count and complete schedule. Specials, multiple seasons/cours, unknown counts, absent dates and ambiguity are not guessed. The resulting data is a candidate, not independently verified season membership.

## Non-goals of this candidate

No persisted TVDB date changes; no RSS, search, monitoring, calendar, media files, or download decisions are changed. No credentials or external data files are needed. This is intentionally a candidate-only foundation. Before use in decision making: verify cross-series ownership and season/part boundaries, protect against out-of-order refreshes, carry source freshness and exact episode identity through consumption, handle expiry during outages and integrate a single effective-date resolver into all relevant native consumers. Add a native configuration UI and full-stack tests. A schedule is not proof of actual broadcasting or authentic publication.

The legacy file-overlay experiment remains isolated on its earlier branch, not in this candidate.
