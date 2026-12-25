# Relisten documentation

Start with the task you need to do:

- [Run locally](../local-dev/README.md): databases, services, dummy/Google sign-in and tests.
- [Integrate the catalog](api/README.md): concert/recording identity, imported versus canonical data and ranking context.
- [Implement Show Finder](plans/active/2026-12-24-show-finder.md) for concert search and playlist selection across the API, mobile and MCP.
- [Roll out v4 client keys](plans/active/2026-12-23-v4-api-keys.md) to register apps in Admin and identify high-volume callers from origin logs.
- [Use the catalog graph](api/graphql/README.md): full V4 GraphQL reads, shared REST mappings, pagination, consistency, and execution budgets.
- [Persist catalog responses](api/mobile-sync.md): collection ownership, shared records and ETag limitations.
- [Work on accounts](api/accounts.md): personal membership, catalog references and authentication ownership.
- [Operate private playlists](api/private-playlists.md): private API, local verification, restore generations and compatible rollout/rollback.
- [Plan playlists](plans/active/2026-11-06-v4-playlists.md): v4-only typed contracts, staged delivery and open product decisions; not yet implemented.
- [Maintain derived counts](normalization-counts.md): writer responsibilities, concurrency and repair.
- [Maintain popularity](popularity/README.md): score publication, demand refresh and recovery.
- [Work on ingestion](ingestion/README.md): provider contracts and operator procedures.
- [Work on normalization](../Relisten.Normalization/README.md): shared vocabulary and storage contracts.
- [Index Archive artists](archive-org-artist-indexing.md): collection discovery.

[Swagger](http://localhost:3823/api-docs/index.html) is the catalog route and
payload reference. The docs above explain domain meaning, responsibilities and
operational procedures that span multiple components.

Use the account and private-playlist guides above for implemented behavior.
Dated documents under `architecture/`, `design/` and `plans/active/` also describe
later public playlists, collaboration, history and Sonos work.
