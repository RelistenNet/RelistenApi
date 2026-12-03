# Archive collections and artist normalization

**Proposed · December 3, 2026**

Bring Archive.org’s Taper’s Section recordings into ordinary Relisten artist and show pages. Give the
Aadam Jacobs Collection a dedicated page that plays the recordings Jacobs collected, even when a show
has other sources. Use `relisten-admin` to resolve performer identities and control publication.
Published recordings use the same playback, venue and song normalization, search, and popularity as the
rest of the catalog.

Start with two checks in an isolated catalog. Preview an Aadam collection made from reviewed links to
existing recordings, and import one approved Taper’s Section artist who is new to Relisten through the
current ingestion worker. The first public rollout can expose the reviewed Aadam subset and a small
cohort of new Taper’s Section artists. Add missing recordings to existing artists after proving that
native refresh and deletion respect recording ownership.

## What the catalog owns

- **Artist.** `public.artists` remains the Relisten performer registry. Artist normalization resolves
  imported billing and aliases to these IDs. Preserve existing artist IDs, slugs, provider mappings and
  saved references. A dedicated provider artist ID is an identity signal. Membership in a mixed Archive
  collection is discovery evidence.
- **Archive item.** A provider-qualified item identifier owns the observed metadata and file manifest.
  Each observation has a retrieval time, content digest and source reference. Store the fields used by
  decisions in PostgreSQL. Keep original responses and text attachments in the retained corpus with
  checksummed references when a decision uses them. One item can belong to multiple upstream
  collections.
- **Recording.** A Relisten source and its ordered sets and tracks own playback. Keep their current IDs
  and URLs. A review can resolve an unimported item to a performer, and publication attaches it to the
  appropriate show under that performer. Once published, reassignment needs a separate catalog repair
  with an explicit impact preview for saved references and play attribution.
- **Collection.** A named, publishable public catalog resource with a stable ID and slug. Aadam includes
  selected recordings. Its performer list is derived from those recordings, so one Aadam recording by an
  artist contributes only that recording to the collection. Taper’s Section starts as a discovery
  selector whose recordings appear in ordinary artist browsing. Membership and source ownership are
  independent.

Today the Archive workflow imports from an artist’s own upstream collection. `relisten-admin` already
reviews venues and songs using `norm.review_items`, `norm.runs` and `norm.changes`. The catalog
already exposes typed recording IDs, artist-scoped normalization, and stored recording play counts.
Extend those components in place. Production’s catalog has migrations through 29 as of December 3. Use
additive migrations allocated at implementation time.
[Archive provider behavior](../ingestion/providers.md#archive-selection-and-independent-deletion-checks)
·
[Admin write contract](https://github.com/RelistenNet/relisten-admin/blob/a7124684ca2655786b1a6f1668e72fcdeaf1d0cd/README.md#how-a-write-works)
· [Catalog identity and saved references](../api/README.md#identity-and-saved-references)

## Normalize the performer before writing a recording

Add artist aliases and performer assignments under `norm`, keyed to existing artist UUIDs. An alias has
a display spelling, a lookup key, its scope and its decision provenance. Scope can be a provider
selector or a reviewed set of observations. Namesakes may share a lookup key. An assignment records the
selected artist, the item or approved group it covers, the supporting observation and fields, and the
author and revision of the decision. Store proposed matches separately from accepted assignments. Keep
negative decisions, including uploader credits and distinct namesakes, so subsequent runs can recognize
the same evidence. Keep the evidence reference provider-qualified so other importers can use the same
resolver when they have comparable performer evidence. Resolving duplicates among already-published
artists needs a separate merge contract for saved references and playback attribution.

Use provider IDs and exact Archive item links where they identify a single compatible artist. For
unresolved items, propose candidates using original creator values, title billing, descriptions, notes
and existing artist aliases. Case folding, punctuation and fuzzy matching help find candidates. An exact
name alone can still be a namesake. A taper, uploader, tribute, compilation or shared bill needs
item-level evidence. If evidence is insufficient, hold the item and show the reason. Grouping by creator
gives reviewers a batch to inspect without approving every item that shares the string. Approve an
explicit grouping rule only when reviewed examples show the evidence that later items must satisfy. An
individual artist with one well-supported recording is eligible.

Extend `norm.review_items` with an `artist` subject and typed scopes for a candidate group or item. The
admin gets an artist tab in the existing review queue, with original field excerpts beside candidate
artist pages, provider mappings and item counts. A moderator can bind to an existing artist, approve
creation of a new artist, record an alias, exclude a misleading credit, or hold for more evidence. The
item view shows the current recording, collection membership, and publication result independently. Bulk
approval previews the exact affected items and separate holds. A submission checks the observed revision
and candidate choices again on the primary, so a stale page or repeat submission cannot silently approve
changed evidence.

Use `adminAction` and `withNormRun` for review writes, with PostgreSQL enforcing shared uniqueness,
revision and locking rules for admin and worker. Keep the existing Tailscale identity checks and
approved-logins list. Grant the admin only the review, membership and publication-control writes it
needs. The worker creates approved artists through the same registry path as native discovery, with a
locked check of the full registry and slug allocation shared by both paths. Creating a new artist, its
capabilities and its accepted binding commits together. An admin approval does not write catalog
sources. Add named ingestion commands for mixed-collection scan and publish, and surface the commands
and Temporal run links in the admin’s existing operator workflow.
[Admin access and roles](https://github.com/RelistenNet/relisten-admin/blob/a7124684ca2655786b1a6f1668e72fcdeaf1d0cd/README.md#access)
· [Normalization review schema](../../Relisten.Normalization/Sql/013_norm.sql)

## Discover, link and publish

1. **Discover.** Give each configured Archive selector an independent Temporal scan and a PostgreSQL
   checkpoint. Commit each page’s identifiers as pending work, its membership evidence and its next
   cursor in one transaction. Settle those attempts before fetching another page, including after
   restart. If metadata retries are exhausted, record the failure against the item and continue the
   scan. Report partial coverage and retry failed items from their retained IDs without rewinding the
   cursor. Deduplicate observations by provider, item and content. A limited, failed or resumed scan
   cannot retire membership through omission. Retirement uses explicit confirmation and retains the
   evidence and source link.
2. **Link existing recordings.** Require an exact provider-qualified item match and a compatible
   performer. Verify that the source is attached to a show and has playable tracks before including it
   in browse. A duplicate match or incompatible assignment stays in review. Linking only writes
   membership and decision records. Aadam can ship a playable subset while unresolved items remain in
   intake.
3. **Publish missing recordings.** Share the Archive metadata validator and recording writer with
   ordinary ingestion. Under the same per-artist admission as native refresh, recheck approval,
   observation revision, item ownership and the source match on the primary. Serialize native and
   collection writes for the same Archive identifier. Commit the recording, ownership, publication
   receipt and pending artist rebuild together. A native source keeps its owner. The mixed-collection
   importer owns sources it creates and keeps refreshing their retained items even when a listing omits
   them. Filter native update and deletion candidates by ownership **before** applying deletion limits.
   Collection membership changes never authorize deleting a recording. Confirm upstream unavailability
   using the existing metadata-based deletion policy and preserve playback event references.
4. **Rebuild and expose.** Use the current artist rebuild for shows, years, cache invalidation, and
   enabled venue and song matching. Acknowledge only the publication revision the rebuild covered. Hide
   newly provisioned artists until their first playable rebuild succeeds. Use the existing
   `--rebuild-artist` operation to repair a pending rebuild without rewriting media. Recompute
   collection eligibility from live playable sources. Track search reindex status separately from
   catalog readiness. Starting a detached reindex does not establish search visibility. Use the existing
   per-artist reindex and daily repair, and show incomplete search updates in operator status. A source
   can remain playable while normalized metadata or search catches up. Artist assignment approval does
   not enable venue or song normalization flags.

Fetch current metadata and apply the relevant Archive playback and permission policy before publishing
from a saved observation. Changed billing that conflicts with a published assignment opens a review and
preserves the last accepted identity. Confirmed unavailability follows the recording owner’s cleanup
policy. Evidence cited by an accepted decision must survive restore alongside the database records.

Preserve the literal date and its precision. Keep venue claims and differences between title, notes and
metadata available to venue normalization. A reliable artist and date can support playback under the
current default show when early/late billing is unclear. Keep the uncertainty on the recording. Track
titles can still support song matches, while the date alone cannot authorize a performance-specific
setlist link. Hold an import that would knowingly combine distinct, confirmed performances until the
catalog supports a split. That migration must preserve one old show ID, retain the moved source and
track IDs, and prove date navigation, search, favorite resolution and popularity attribution after the
move. Conflicting artist or unusable date evidence also holds new publication.
[Current rebuild order](../../RelistenApi/Services/Ingestion/Workflows/CatalogSteps.cs) ·
[Normalization counts and repair](../normalization-counts.md)

## Browse and rank Aadam in v4

Use the shared catalog readers and resource projections. Add `GET /api/v4/collections`, detail by typed
collection ID or explicit `by-slug` lookup, and paged `recordings` and `artists` under collection
detail. Use the same reader for a GraphQL connection when a client needs it. Each recording returns the
existing typed source ID, show ID and artist ID plus summary metadata. Selecting a row opens the source
so another tape of that show cannot replace it. Include a performer filter and date and popularity
sorts. Apply playable membership, filter and deduplication before pagination. Bind cursors to the
collection, filters and sort and use the source ID as a tie-breaker. Counts and performer facets use the
same eligible population. Preview unpublished collections in the admin. Public v4 reads omit unpublished
collections and return `404` for direct lookups. Exercise the public client against a published fixture
in the isolated test catalog.

Rank **Popular in Aadam Jacobs** by the published 30-day recording play count. Join
`recording_popularity` by source UUID and use the existing refresh cadence. Plays of that source from an
ordinary show page count too. Momentum compares recordings of the same show, a different comparison
population. Date browse includes recordings immediately, and popular browse includes sources with
positive 30-day activity. Add collection-wide trend scoring when there is a product need and play
volumes support it.
[Recording popularity and cadence](../popularity/README.md#song-performances-and-recordings)

Index published performers and recordings through the existing artist reindex. Index accepted aliases as
lookup terms when they identify the artist, with the reviewed display name in result cards. Proposals
and unpublished artists stay out of search. Collection-filtered browsing reads PostgreSQL, so membership
changes need no second search index. Start with normal discoverability for approved Taper’s Section
artists. For new artists introduced only through Aadam, use the existing `AutoCreated` flag to omit them
from default artist lists while allowing direct links and search after publication. Verify the behavior
against legacy and v4 lists. Linking a source to an unpublished collection leaves the source available
through its ordinary routes.
[Search refresh and repair](../plans/active/2026-11-22-catalog-search.md#task-3-keep-it-current)

## Delivery and release checks

1. **Replay and review.** Use the retained `RelistenArchiveCorpus` inventory as fixtures. Its October
   `corpus-index.jsonl.gz` contains 30,341 Taper’s Section and 3,570 Aadam items, with two missing
   metadata records. A December 3 replica query matched item identifiers to catalog sources with an
   Archive provider link. It found one source attached to a show for 437 Aadam and 71 Taper’s Section
   items, and multiple Archive sources for 16 Aadam and one Taper’s Section item. These are reuse
   candidates. Review a mix of existing sources, known and new performers, sparse artists, namesakes,
   uploader labels, joint bills and ambiguous dates. Report correct assignments, incorrect assignments
   and holds by cohort, with denominators. Verify that differing item evidence can yield different
   artists under one creator label.
2. **Verify the admin preview and v4 playback.** Review the new grants on disposable databases using the
   actual admin and worker roles. Preview one unpublished Aadam collection in the admin. Publish that
   fixture in the isolated catalog to verify that an artist with other tapes contributes only the
   selected source. Test duplicate memberships, unavailable sources, incorrect and stale approvals,
   pagination, and ranking with played and unscored recordings. Verify exact source playback on a
   consuming client before exposing the collection.
3. **Enable controlled publication.** Import one reviewed Taper’s Section artist in a test catalog,
   retry across a stopped worker and interrupted rebuild, then discover a later eligible item. Verify
   stable IDs and media URLs through the current v4 catalog, search visibility, and the next popularity
   refresh. Separately exercise both orders of a race with the native writer, an ordinary full refresh
   with mixed ownership, and actual verified unavailability. Only then widen to missing recordings for
   existing artists. Apply the same admission rules to Aadam.
4. **Roll out in small cohorts.** Rehearse migrations and restore on a representative catalog copy.
   Deploy compatible API, admin and worker versions. Drain or version incompatible Temporal histories.
   Before writing the first intake-owned source, verify that every worker polling native Archive
   activity queues has the ownership checks, and that older import entry points cannot write. Keep
   discovery, new recording publication, and public collection visibility independently controllable.
   After the pilot, expand approved groups while monitoring held items, failed observations, stale
   approvals, incomplete rebuilds, search freshness and publication counts. To roll back, pause new
   publication and unpublish the collection if needed. Preserve accepted evidence, memberships, playback
   references and IDs. Keep the ownership-compatible worker deployed. If it must be rolled back, suspend
   native Archive writes and drain or stop incompatible pollers before they can touch the affected
   catalog. [Ingestion deployment and recovery](../ingestion/operations.md#deploy-or-update)
