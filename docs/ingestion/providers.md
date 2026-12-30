# Provider behavior

Relisten combines recordings and setlists from seven providers. A catalog
**source** is a recording with its tracks and reviews. A **setlist** describes
the songs performed, venue, and tour. The artist rebuild joins that information
into the shows, years, and cached responses used by the app.

Use this guide when changing selection, parsing, or catalog writes. The
[overview](README.md) explains the worker and workflow structure;
[operations](operations.md) covers commands, diagnostics, and recovery.

The overview defines [result meanings](README.md#requests-admission-and-results),
[write and retry rules](README.md#writes-retries-and-failure-recovery), and
[durable progress](README.md#durable-progress-and-payloads). The sections below
explain where each provider needs different selection or cleanup behavior.

## Provider map

Each provider directory contains its contracts, activities, and workflow. The
linked importer adapter handles I/O and calls parser and catalog methods shared
with the legacy Hangfire importer.

| Provider | Item selection and key | Successful result | Entry points |
| --- | --- | --- | --- |
| Archive | Selected recordings, keyed by Archive identifier; also accepts one requested identifier | Source ID | [Workflow](../../RelistenApi/Services/Ingestion/Providers/Archive/ArchiveWorkflows.cs), [importer](../../RelistenApi/Services/Importers/ArchiveOrgImporter.Ingestion.cs) |
| Phish.in | Show pages, keyed by upstream numeric show ID | Source and setlist IDs | [Workflow](../../RelistenApi/Services/Ingestion/Providers/PhishIn/PhishInWorkflows.cs), [importer](../../RelistenApi/Services/Importers/PhishinImporter.Ingestion.cs) |
| Phish.net | Existing catalog recordings matched to show metadata, keyed by catalog source ID | The same source ID | [Workflow](../../RelistenApi/Services/Ingestion/Providers/PhishNet/PhishNetWorkflows.cs), [importer](../../RelistenApi/Services/Importers/PhishNetImporter.Ingestion.cs) |
| Setlist.fm | Paged setlists containing sets, keyed by upstream setlist ID | Setlist ID | [Workflow](../../RelistenApi/Services/Ingestion/Providers/SetlistFm/SetlistFmWorkflows.cs), [importer](../../RelistenApi/Services/Importers/SetlistFmImporter.Ingestion.cs) |
| Phantasy Tour | Missing past shows from listing pages, keyed by upstream numeric show ID | Setlist ID | [Workflow](../../RelistenApi/Services/Ingestion/Providers/PhantasyTour/PhantasyTourWorkflows.cs), [importer](../../RelistenApi/Services/Importers/PhantasyTourImporter.Ingestion.cs) |
| Jerry Garcia | Missing mirror pages for refresh; existing pages for venue repair; keyed by mirror show identifier | Setlist ID | [Workflows](../../RelistenApi/Services/Ingestion/Providers/Jerry/JerryWorkflows.cs), [importer](../../RelistenApi/Services/Importers/JerryGarciaComImporter.Ingestion.cs) |
| Local | Changed date entries from the metadata root, keyed by the upstream date string | One source ID per date | [Workflow](../../RelistenApi/Services/Ingestion/Providers/Local/LocalWorkflows.cs), [importer](../../RelistenApi/Services/Importers/LocalImporter.Ingestion.cs) |

Archive and Phish.net year filters select an exact year. Phish.in treats the year
as a lower bound. The other providers have no year option. An artist-wide
year-filtered command still runs those other providers without filtering.
Only Archive accepts a single-item command. PanicStream is not enabled for
Temporal ingestion.

## Archive: selection and independent deletion checks

Discovery records selected documents, their selection reasons, and all observed
identifiers. Item activities share metadata validation and date repair with
Hangfire through [ArchiveOrgImporter.Item.cs](../../RelistenApi/Services/Importers/ArchiveOrgImporter.Item.cs).
Skip reasons distinguish missing or invalid metadata, a dark item, an unrepaired
date, and no VBR MP3 files. Dark items are upstream recordings unavailable to
listeners. An explicit boolean `is_dark: true` from direct metadata verification
authorizes catalog cleanup, while preserving track rows and playback events.

A full refresh reconciles only recordings with an archive.org source link.
Search can omit a playable tape, including one imported from a different
collection. The same rules apply to Temporal and Hangfire.

- If search omits more than 50 stored recordings for an artist, skip cleanup
  for that artist and alert operators. Make no verification requests. A higher
  removal limit cannot override this protection against incomplete listings.
- Otherwise check each missing identifier at archive.org, five at a time.
  Error code 104 confirms deletion. Boolean `is_dark: true` confirms public
  unavailability. Matching or conflicting metadata, HTTP 404, timeouts and
  empty responses all keep the recording. A server error also keeps the recording
  without retrying the batch. On HTTP 429 or an error with `Retry-After`,
  defer further requests until a later refresh.
- A successfully parsed item with no VBR MP3s also qualifies for removal.
  Reuse that result without another request. New unplayable items, missing
  file lists and failed imports supply no removal evidence.
- Count only verified removals against `ArchiveDeletionLimit`. If the count
  exceeds the limit, keep everything and alert operators. Temporal retains at
  most one more no-MP3 identifier than the limit, enough to block cleanup.
  The default is five. An explicit override applies only to that full refresh.

Verification returns an allowed, guarded, or not-applicable plan. The deletion
activity applies only the plan's fixed decisions in a transaction. A retry must
not discover additional candidates. Its result describes the decisions and
identifiers now absent, rather than claiming an exact first-attempt delete count.
Cleanup removes source metadata, sets, reviews, and links. It retains track rows
and playback events: source/set foreign keys become null instead of cascading
track deletion. Reimporting a restored item with the same MP3 URLs reattaches the
existing track rows and preserves their UUIDs and historical play references.

Guard alerts are best effort and may repeat after retries; logs must retain the
guard result even if the alert fails.

Targeted imports use the same item activity, verify membership in the artist's
Archive collection, and never reconcile unrelated recordings. An item outside
that collection fails explicitly. Exact-year imports also omit reconciliation.

Archive collection discovery creates artists and their upstream mappings in one
transaction per fetched page. Unlike recording writes, page application takes a
global lock before loading existing artists because slug allocation can affect
other artists. A retry uses the recorded page and finds an existing mapping
instead of creating another artist.

### Import Rave Tapes and UK Rave Tapes

One command publishes both collections. The worker includes the additional
[reviewed shows](../../RelistenApi/Services/Importers/RaveTapes/ReviewedShows.json).
Supply the same five UK volumes used for the first import. Each event series,
club or tape series appears as an artist with one show per display date.
A partial date can group different nights. Each tape or pack gets its own
set so listeners can see which sides belong together.

Run this one-off command with `DATABASE_URL` and `REDIS_URL` set for a migrated
local catalog. It reads metadata from disk and leaves audio on archive.org.
Save each response from `https://archive.org/metadata/rave-tapes-{years}` as
`rave-tapes-{years}.json` in one directory. The five values for `{years}` are
`1988-1991`, `1992`, `1993`, `1994` and `1995`.

```sh
dotnet run --project RelistenIngestionWorker -- --import-rave-tapes /path/to/metadata
```

The worker validates the volumes and reviewed shows before writing. Compare
filenames and checksums when refreshing a volume. The [volume count check](../../RelistenApi/Services/Importers/RaveTapes/RaveCatalog.cs)
can miss a file replacement if the number of playable original MP3s stays
the same. Each series commits separately. A retry with the same files reuses
IDs and rebuilds shows and years. Removing a show from the snapshot does
not delete it.

#### Was this recorded at an event?

Check each recording separately, including different mixes in the same
pack. Look for evidence that the DJ played this set at an event, even if
the venue is unknown. Read the sleeve, the full Archive description and
the MP3 title and comment tags. Archive can truncate comments.

- **Live recording.** Look for the DJ or uploader identifying the gig, a
  sleeve explicitly calling this a live recording, or an introduction that
  places the set at an event. [Bizzy B](https://archive.org/details/bizzy-b-jungle-vinyl-set-1994)
  names Bass in Ya Face in the description. The [side B file](https://archive.org/details/aldo-bender-too-stoned-to-mix-b-1994-b)
  of Too Stoned to Mix names Happy Wednesdays in its full comment.
  [Simfonik](https://simfonik.com/tapes/aldo-bender-too-stoned-to-mix)
  credits Aldo Bender as the source and dates the tape to 1994.
- **Studio recording.** Skip mixes identified as studio sessions, even
  if the DJ mixed in real time or the radio station broadcast them live.
  [Carl Cox’s R.A.V.E. Day mix](https://archive.org/details/carl-cox-essential-selection-r.-a.-v.-e.-day-may-8-1995)
  was performed in the Radio 1 studio.
- **Unknown.** Hold the recording if the evidence conflicts or only says
  “mixtape,” “live in the mix” or “90 minutes recording.” Crowd noise can
  be sampled, and a direct feed can omit the crowd. Check for an MC naming
  the event or a matching recording with better provenance.

#### Where to list a live recording

Require a DJ and at least a year. Prefer the event or club, including for
broadcasts. Skip podcasts and promos without a live set. If you can’t
identify an event, club or documented tape series, hold the recording
until you can place it.

When the event is unknown, use a documented tape series. For example,
[the 1998 Billy Nasty cassette](https://disco.dog/release/6220584-untitled)
is part of [Live Recording From Original DAT](https://disco.dog/label/210856-live-recording-from-original-dat).
Leave `Venue` unset if unknown. Use `UK: false` unless the location
is known to be in the UK. The label or DJ’s home country is insufficient.

Use the performance date when known. Otherwise identify the tape date in
the source label. Keep unknown parts as `XX`, even if Archive search
fills in January 1. For example, the [BCM tape](https://archive.org/details/carl-cox-bcm-dancemission-96)
identifies summer 1996 in Mallorca, so its date is `1996-XX-XX`. Check tape
labels and flyers as well as the metadata. To add tracks to an original UK
volume show, require a full matching date.

Credit the broadcaster in the set label or, if only one DJ's set came from
the broadcast, in that track's title. Keep a separate airdate in the label.
For example, [Gatecrasher](https://rave-archive.com/gatecrasher-summer-99-lotherton-hall-leeds-19-20-6-99/)
began on June 19, 1999. The [BBC broadcast](https://archive.org/details/carl-cox-gatecrasher-lotherton-hall-essential-mix-june-27-1999)
aired on June 27. For a festival pack spanning several days, use the opening
date for the show and give the full range in the label.

#### Adding future uploads

The worker does not discover new [Rave Tapes](https://archive.org/details/ravetapes)
uploads. It reads the five volumes and the list in `ReviewedShows.json`
embedded at build time.

Add one entry per series and display date in the reviewed file. List playable
MP3s in listening order with each file's Archive identifier, exact filename,
MD5, rounded duration in seconds and DJ billing. Keep side labels even if a
side is missing. Mark UK events with `UK: true` to list them in both collections.

When separate tapes share a display date, put the set name in `StartsTape`
on the first track of each tape. Leave it off subsequent sides, even across
Archive items. The 1997 Love of Life entry has five files but three tapes.
The sets start on tracks 1, 2 and 4.

Compare likely overlaps by ear or decoded audio as well as by checksum.
For example, the [April World Dance upload](https://archive.org/details/World_Dance_-_April_2nd__1994)
and the [1994 volume](https://archive.org/details/rave-tapes-1994) have
Dr S Gachet files with different checksums. The April file matches the
duration and opening audio of the July 30 recording, so we kept only the latter.
The importer rejects repeated checksums in the additions. It cannot
identify alternate encodings.

When the Archive date conflicts with the tape label, check the event listing.
For example, the [Ark lineup and track list](https://djworx.com/ark-leeds-university-1-july-1995/)
place Vertigo and Carl Cox in Leeds on July 1, 1995. The Archive date has
the month and day reversed. For packs without dates, see the
[Energy 97 flyer](https://www.phatmedia.co.uk/flyers/event/helter-skelter-energy-97),
[One Nation pack listings](https://houseofmusic.co.uk/product/one-nation-rave-club-events/)
and [Hysteria pack listings](https://houseofmusic.co.uk/product/hysteria-rave-club-events/).

Keep previously published tracks in each entry. Each write replaces the
source's track list. Changing a series name, UK classification or date can
change the artist or source key and leave the old show in the catalog.
Plan a data migration for those corrections.

Rebuild the worker and run the local import with all five volumes. Confirm
that new sets play and existing links still resolve before deploying.

#### Production import

[Deploy the API and ingestion worker](operations.md#deploy-or-update) from
the same revision containing `ReviewedShows.json`. A worker from the first
release of UK Rave Tapes recognizes the flag but imports only the original
volumes. Deployment alone imports nothing.

Use the same five JSON files you verified locally. From their directory,
run this once in Bash. It streams the metadata into a temporary directory
in the worker pod. The command uses the worker's catalog and Redis settings.

```bash
set -o pipefail
COPYFILE_DISABLE=1 tar -cf - rave-tapes-{1988-1991,1992,1993,1994,1995}.json |
  kubectl --context relisten3-k3s -n default exec -i deploy/relistenapi-ingestion-worker -c worker -- sh -ec '
    dir=$(mktemp -d)
    trap "rm -rf -- \"$dir\"" EXIT
    tar -xf - -C "$dir"
    dotnet /app/RelistenIngestionWorker.dll --import-rave-tapes "$dir"
  '
```

If the session disconnects, check for a running import before retrying.
If it stopped early, rerun the same revision with all five files. Reverting
the deployment leaves imported rows in place. **Do not rerun the old
five-volume worker after this import.** It replaces the tracks on shared
shows and can orphan the additional sets.

Expect the worker to report **2,098 tracks across 765 shows and 291 series**.
Check the [Rave Tapes API](https://api.relisten.net/api/v4/collections/by-slug/rave-tapes)
for 765 shows and 291 artists. The [UK subset](https://api.relisten.net/api/v4/collections/by-slug/uk-rave-tapes)
has 565 shows and 144 artists. Web caches the collection list for 30 minutes.

On [Dreamscape, December 31, 1995](https://relisten.net/uk-rave-dreamscape/1995/12/31),
check that Colin Faver plays after the original seven tracks. Existing sources
retain the editorial soundboard (SBD) classification. New standalone sources have an unknown
recording method. On [pHryl, April 18, 1998](https://relisten.net/rave-phryl/1998/04/18),
check Adam Beyer's sides A and B followed by Cari Lekebusch.

The command does not refresh search. Wait for the next
[catalog search scan](operations.md#catalog-search) or trigger that schedule
to make the new artists and shows searchable sooner.

## Phish.in and Phish.net: creation followed by enrichment

Phish.in runs before Phish.net, which enriches its recordings. Phish.in fetches
and commits eras, tours, songs, and venues before importing shows.
It records the era and song mappings needed by item activities. Each item reloads
mutable catalog rows inside its transaction and restores those prepared mappings.
Keep these prerequisites ahead of concurrent shows; era creation is not an item
operation.

Full Phish.in imports read forward through 20-show pages. A lower-year-bound
import probes the first page, then walks backward from the last page until it
passes that bound. Each imported show provides both recording and setlist
identities.

Phish.net selects existing recordings and matching show metadata, then fetches
ratings and reviews when required. HTTP finishes before the write transaction.
The activity locks and reloads only the source being enriched before replacing
its reviews or changing metadata. Different sources remain concurrent.

Reviews not fetched and a fetched empty list are different inputs. If the source
date changed, or current ratings now require reviews that were not fetched,
`EnrichmentInputsChanged` rolls back the attempt. The next activity attempt
fetches fresh inputs outside the lock. An omitted review fetch must not erase
existing reviews.

## Setlist.fm: corrected dates and tour bounds

The page reader preserves the tolerant upstream parser and excludes setlists
with no sets before creating item activities. An item upserts its setlist and
song performances; unchanged items still return the existing setlist ID.

Items extend shared tour bounds with atomic minimum/maximum updates. Once all
pages and their items finish, `RefreshTourDates` recomputes each nonempty tour's
range from committed setlists. This second step matters when an upstream date
correction moves a tour boundary inward: extending bounds alone cannot fix it.

Individual item failures still allow that refresh, using the rows that committed.
A listing failure, cancellation, or expiry prevents finalization. Tours without
setlists retain their existing metadata.

The finalizer calls
[TourService.RefreshDatesFromSetlists](../../RelistenApi/Services/Data/TourService.cs),
which derives bounds from **all committed setlists for the artist**, grouped by
tour. It does not filter by provider. This treats those setlists as authoritative
for nonempty tour ranges, including tours another provider created. A provider
that supplies authoritative tour dates must resolve this shared ownership before
its mappings are combined with Setlist.fm; the schema does not enforce separate
provider ownership.

## Phantasy Tour: complete listings supply date repairs

The importer fetches detail pages only for missing past shows. It also records
the local calendar date of every listed past show, including existing shows.
Do not convert that date to UTC. When an ID appears again, its later observed
date replaces the earlier observation.

After complete enumeration, the finalizer repairs dates and tour bounds from
that recorded map. Individual detail-import failures do not prevent repair of
other committed rows. A listing failure prevents repair because the map is
incomplete. Existing shows need no detail request, so a date repair can change
the catalog while the imported-item count remains zero.

## Jerry Garcia: refresh and venue repair are separate operations

Normal refresh freezes the mirror index and selects pages missing from the
catalog. A retry that finds its setlist already inserted returns `Unchanged`.
Explicit venue repair selects existing pages and updates their venues without
replacing songs or setlist identities.

Both operations report a page without show details as `MissingShowDetails`.
Repair also reports `MissingCatalogSetlist` when a selected setlist has since
disappeared. These are skips, not successful imports with a missing identity.
Pages without a Last-Modified header retain the parser's current-time fallback;
that timestamp is not an identity or proof that an operation happened once.

Repair finalization refreshes tour bounds after all items finish. It deletes
orphan venues only when no item failed or was skipped: an unprocessed setlist may
still depend on an old venue. Successful repairs remain committed when another
item fails.

The [repair coordinator](../../RelistenApi/Services/Ingestion/Workflows/JerryVenueRepairWorkflow.cs)
rebuilds derived shows and years and invalidates cache after the provider,
including partial or empty repairs. If provider finalization fails, the
coordinator attempts that rebuild before reporting failure so committed venue
changes can reach listeners.
Cancellation and expiry stop without the recovery rebuild. A later rebuild or
import can repair derived data left unfinished.

## Local: one date can contain several directories

Local fetches the metadata root once, creates venue prerequisites, then selects
dates from the recorded root. A nonempty date is selected when its source is
missing or the first directory entry's timestamp is newer than the source.
Preserve that existing selection rule and the exact upstream date key.

The item activity fetches metadata for all selected directories before opening
its write transaction. It merges the date's directories into one source, its
set, and tracks. Splitting directories into separate recording identities would
change the catalog contract.

## Provider verification

Verify behavior through workflow results and catalog services: selection,
stable identities after retries, partial item failures, cancellation, and the
effect of incomplete listings on cleanup. The
[ingestion persistence tests](../../RelistenApiTests/Ingestion/TestIngestionPersistence.cs)
exercise synthetic upstream responses against PostgreSQL and temporary Temporal
servers. Use fake notification sinks; tests must not send operator alerts.
