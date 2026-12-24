# Enrich recordings before matching songs and venues

The importer reads the provider response, fills eligible gaps from this recording’s notes and saves the result through the usual source, venue and playback services. Normalization then identifies songs and venues for artists with matching enabled. An unmatched venue can still appear by its imported name.

## Refresh existing recordings after each switch change

**Keep extraction enabled and mark the recordings due for each pass.** A switch controls what the importer writes. By itself it leaves unchanged archive.org recordings out of discovery.

**Stage once.** Apply migrations through 40 before deploying the API and workers. Migrations 35–37 support extraction. Migration 40 adds track footnotes and original text files. Start with extraction off. Before the first Combined refresh, [seed the extraction cache](../../tools/RecordingMetadata/README.md#seed-the-extraction-cache-before-the-first-refresh). Snapshot the listener rows if you need an exact historical restore. For the prepared cache, verify that every importing host resolves `OpenAI__Model` to `gpt-6-luna` before setting `RecordingMetadata__Mode=Combined`. A different model can invalidate nearly every proposal and paid reply. Use `Parser` for a separate parser-only run. Leave all publish switches off to stage unpublished sources. Combined can spend money when a request changes or has no reply.

**Queue a pass.** Set `DATABASE_URL` to the intended PostgreSQL URI. From the repository root, choose one scope. The artist filter limits which recordings become due. Switches also affect ordinary imports outside that scope.

```sh
# One artist
psql "${DATABASE_URL:?Set the target catalog URI}" -X -v ON_ERROR_STOP=1 -v artist=gratefolk -f docs/ingestion/queue-recordings.sql

# All archive.org and Phish.in recordings
psql "${DATABASE_URL:?Set the target catalog URI}" -X -v ON_ERROR_STOP=1 -v artist='*' -f docs/ingestion/queue-recordings.sql
```

The [SQL](queue-recordings.sql) creates missing rows, including sources without replies. For existing rows it sets only `retry_at`. The next [full refresh](operations.md) (daily at 07:00 UTC) covers historical recordings. Thin refreshes can miss them. Phish.in already checks listed shows on an artist refresh.

**What gets downloaded.** Each selected archive.org recording needs fresh item JSON. A matching proposal can skip extraction even after changing publish switches. An older seed lacks the public originals, so the first refresh still downloads missing sheets. The importer can reuse a decoded file when the name and checksum match, even if it needs to rerun extraction. Missing checksums require a download.

An exact request match can still reuse a paid reply. Older archive.org cache keys that included the database artist ID miss once. To measure reuse on a pilot, enable debug logging for `Relisten.Import.RecordingIngestor` and count distinct artist UUID and identifier pairs with `CacheBasis` equal to `manifest` or `content`. Compare with the recordings processed, including misses. These are lookup hits. Verify successful writes separately and exclude paid reply reuse from the count.

Store-only still imports provider changes and runs normal archive.org deletion checks. A recording that no longer has a VBR MP3 can leave the catalog. To block cleanup on a pilot, request a full artist refresh with `archiveDeletionLimit=0` before scheduled discovery. The override lasts for that refresh only.

## Check each pass before changing settings

A seeded proposal can look successful before the worker sees it. Run the queue SQL first and wait for the full refresh to finish. Compare the queued count with provider outcomes, including skips, failures and removals. In psql set `artist` to the same slug or `*` as above. The last four counts can overlap.

```sql
\set artist gratefolk
SELECT count(*) AS present,
       count(*) FILTER (WHERE result IS NOT NULL AND failure IS NULL
                        AND retry_at IS NULL AND attempts = 0) AS succeeded,
       count(*) FILTER (WHERE retry_at <= now()) AS due,
       count(*) FILTER (WHERE retry_at > now()) AS waiting,
       count(*) FILTER (WHERE retry_at IS NULL AND failure IS NOT NULL) AS exhausted,
       count(*) FILTER (WHERE result IS NULL) AS no_proposal
FROM source_recording_metadata m
JOIN sources s ON s.uuid = m.source_uuid
JOIN artists a ON a.id = s.artist_id
WHERE :'artist' = '*' OR a.slug = :'artist';
```

Confirm the expected recordings remain present, then compare the listener fields with the selected policy. Investigate rows still due after a full refresh, including items missing from upstream listings. A model failure can leave a parser proposal. Check `failure` and `attempts` even when a proposal exists. Retries become eligible after 15 minutes and then two hours. After three failures automatic retries stop for that fingerprint. Requeueing overrides the wait, so fix the cause first.

**Publish after checking the pass.** Review `source_recording_metadata.result` and its evidence against listener rows and curator rulings. Enable the selected fields on all importing hosts and **run the same SQL again**. Changes take effect as each import commits. Unchanged inputs and extraction settings reuse the proposal. Check `applied` and the resulting sources, tracks and sets after rebuild and matching.

## Choose fields to publish

Each switch defaults to off. Prefix a field below with `RecordingMetadata__Publish`, for example `RecordingMetadata__PublishVenue=true`.

| Field | What changes on reimport |
| --- | --- |
| Taper, Transfer, Source, Lineage | Fill blank credits and signal paths with cited values. Credits enables all four unless an individual switch overrides it. |
| Venue, Location | For archive.org artists with per-source venues, fill blanks and Unknown values. A venue identical to coverage also counts as missing. The importer looks up or creates the ordinary artist venue. |
| Titles | On archive.org, publish supported song placements, clean up file labels and preserve segues. Keep curator rulings and the recording’s ordered song links. |
| Sets | On archive.org, every jump after the first needs evidence from the recording. An inferred jump can qualify when the printed opener links to that file and matches its original title. The printed setlist stays in the proposal. |
| RecordingType | Show SBD, AUD, FM, Matrix or unknown. A positive Phish.in soundboard tag fills a missing badge. An archive.org filename hint alone cannot fill it. |
| Soundboard | SBD and FM set the flag. FM keeps its broadcast type. AUD clears the flag. A Matrix with a board feed sets it, an audience-only mix clears it and an unspecified mix retains the provider flag. |
| Equipment, MicPosition, Mix, Issues | Store each detail with its citation. The API returns plain values and issue descriptions from the notes without list markers. |

Phish.in owns its venues, titles and sets. A show uses a known venue in preference to Unknown. Curator rulings, Phish.in and setlist venues take precedence over a tape majority. Mapped spellings vote together for artists with venue matching. Otherwise each name and location pair gets one vote per tape. Ties favor a location, then the current venue, then the lowest venue ID.

### How the recording badge and soundboard filter work together

A listener can find a tape under soundboard and still see **FM** or **Matrix** on the player. The badge describes the recording. The filter includes recordings with a board feed.

| What the taper recorded | Badge | Soundboard filter |
| --- | --- | --- |
| `FM(SBD)>Sony WM-FX50>Sony D8` on Phish.in, August 17, 1997 | FM | Yes |
| A pre-FM master, before the radio transmission | SBD | Yes |
| Set I from the board and Set II from the audience | SBD | Yes |
| FM and audience microphones mixed together | Matrix | Yes |
| Audience microphones with a short board repair | AUD | No |
| `Rightside of the SBD>MK41VS>CMC1K>M2D2>P4` in Savannah, July 15, 2026 | AUD | No |

The Savannah taper used “Rightside of the SBD” to describe microphone placement. “Behind FOH mix position” and “between the soundboard and the stage” also locate the microphones. A separate board input such as `Ch 1&2: SBD > XLR` still counts even when the taper also describes where the microphones stood.

A board set counts even when another set has a different feed. A short repair leaves the main recording’s badge intact. For surround recordings, the importer requires a cited mix and evidence of both inputs. Set I from the board and Set II from the audience still earn SBD on a 5.1 transfer. Mixing the two feeds for the same set earns Matrix.

If Phish.in flags a recording as soundboard and the notes identify an audience rig, the importer looks for a separate board or broadcast feed on that recording. Without one, the badge stays AUD and the tape stays out of soundboard search. The importer applies these rules to complete proposals, including cache hits. Use the existing `RecordingType` and `Soundboard` switches together to keep badges and search consistent.

### How archive.org titles reach listeners

The importer can recognize a song without changing its title. For example, the original Seattle tag `gd82-08-29 s1t02 Jack Straw` and the printed `Jack Straw` already linked to the same song. The recording proposal kept the tag. With title publishing on, the importer now removes the recording code and displays `Jack Straw`.

A supported title from the notes takes precedence. When the track number runs into the name, one entry in the notes linked to that file can supply the spacing. For example, file 12 on [Phish, August 26, 2023](https://archive.org/details/Phish2023-08-26AKG414XLIICoffey) is `Set2T04GoldenAge>.mp3`. The taper numbered it within set 2 and wrote `04. Golden Age> [2]`. The importer displays `Golden Age >`. The taper’s notes explain that Derek Trucks played guitar. This works without a song catalog.

For a spelling difference beyond spacing and case, the importer can recover a spelling from a single review entry when the file and notes agree on position and the printed title resolves exactly to the song suggested by the filename.

For remaining tags, the importer can remove an audio extension when the artist’s vocabulary confirms the song. Three tags with a common set or disc code such as `s01t02_` or `d1t01_` can identify a prefix even if files play out of numerical order. Removing it must leave the same song words, qualifiers, notes and transitions. Looser numbering patterns also need a consistent offset from playback position. File order never changes.

The artist’s song catalog supplies spelling. An exact match can restore the case of an all-caps name or expand an abbreviation like `BOAF` to `Birds of a Feather`. The importer edits the song words in place and checks that the ordered songs, notes, qualifiers and transitions survive. An alias can identify a song without being safe to display. For example, `Axilla II` keeps its version number even when it links to `Axilla`.

The recording supplies the notation, including for artists without a song catalog. A transition in a joined filename survives even when the notes omit it. To add a missing transition, a single printed entry linked to this track must agree with the title and cite the transition. If the taper wrote `OH KEE PA >`, the [reviewed Phish aliases](../../tools/ImportSongAliases/README.md) let listeners see `The Oh Kee Pa Ceremony >`. Display titles keep the taper’s markers, inline credits, versions and musical sharps.

### Track footnotes

Both importers match footnotes to the final track title after saving playback. Phish.in uses its own titles and taper notes. For archive.org, a marker and its definition in the visible notes take precedence. A text file can explain a gap when it marks the same song with the same symbol. A linked line identifies the file for repeated songs. Otherwise the song and marked line must each be unique. A definition in another recording never qualifies.

A single marker can credit several musicians. Adjacent lines reading `Martin Fierro - Saxophone *` and `Joe Ellis - Trumpet *` give the listener one `*` with both names in printed order. A separate legend after each set can give the same symbol a different meaning in each set.

Two documents can credit the same people in different orders. The importer shows that credit once. [Reviewed variants](../../RelistenApi/Services/Importers/ReviewedCredits.json) map a preferred quote to other spellings or shorter accounts. The recording must contain the preferred quote and every other reading must match one of its variants. A single quote always keeps its own wording.

When equally supported documents disagree about the same song and symbol, `text` contains separate lines labelled by source. For instance, on [Scarlet Begonias](https://archive.org/details/dso2026-05-23.flac24), the sheet says Jennifer Hartswick played trombone and the archive.org description says trumpet. Render both lines together. The marker has one range.

The v3, v4 and GraphQL track field `footnotes` is an array, empty when no references can be identified. For a title of `Fee[2] >`, a reference can look like this.

```json
{ "marker": "[2]", "text": "Trey on megaphone", "start": 3, "length": 3 }
```

Read `start` and `length` as zero-based UTF-16 code units in the exact returned title. Walk the ranges in order, before normalizing or trimming the title. For compact playback, skip only the covered characters. A zero length marks where to insert an explained symbol found only on the sheet. Keep array order for simultaneous insertions. A null `text` preserves a marker printed with the song when its explanation is missing, ambiguous within a sheet or incomplete. Other references on that track still stand.

Migration 40 adds nullable `source_tracks.footnotes`. A title edit clears the ranges immediately. Reimport recomputes them even when only the notes changed. A failed refresh rolls back its own writes and logs the source. Existing ranges can remain until a successful refresh if the title stayed the same. For a historical recording that no longer appears in routine updates, mark it due after fixing the failure. There is no separate footnote switch.

The importer runs these checks on cached proposals. After changing an artist’s aliases, rematch that artist first. A display cleanup cannot change the ordered IDs of an already linked track. Mark affected recordings due with `retry_at`. A refresh fetches archive.org metadata. Changes to the vocabulary can invalidate a cached proposal even when the files are unchanged.

### Original archive.org text files

Fetch `GET /api/v4/sources/{sourceId}/text-files` when a listener opens the recording notes. Use the same source ID as for reviews. Render the returned text as plain text. The example shows a recording with one file.

```json
[
  { "name": "show.txt", "text": "01. Bird Song *\n* Acoustic" }
]
```

An unknown source returns 404. A known source returns an array in archive.org file order. An empty array means there are no cached files to display. Older recordings may still need a backfill. The route reads Postgres only. Show, source and offline responses omit the file bodies.

Migration 40 adds `source_recording_metadata.text_files` alongside the extracted result. Each entry keeps the decoded original and its provider digest. Contact details and links remain as published. Extraction still uses its own filtered input. The importer skips upload headers, checksum listings and files identified as another performance. It withholds incomplete downloads.

On refresh, the importer can reuse a file with the same name and digest even when the artist vocabulary changes. Without a digest it must download the file again. A verified extraction that predates text storage needs only the missing originals. Failed downloads use the existing bounded retries. Updating public text during model backoff leaves the retry schedule intact.

### When a song can move to a different file

Some tapers print fewer songs than there are files. The first pass can put two songs on one file and leave the rest one file early. On an unchanged archive.org reimport, the importer can reconsider its own tentative fills on a recording with bare filenames and no explicit track numbers in the printed list.

Two other archive.org transfers of the same show must agree on where at least the last five printed songs start. The importer compares the time remaining at each file boundary so a trimmed intro cannot shift every match. Only the target taper’s songs can move. An unlisted file keeps its filename. A model-placed set start can move if it would cut into the preceding song or miss its opener.

The move must preserve the ordered song IDs across the whole tape, including repeats. A ruling blocks the move. The receipt records accepted file positions so the next import can reuse them if another transfer disappears. A change to the provider input or proposal revision invalidates that placement. Reuse also checks the current proposal for stronger evidence. Withdrawing titles alone keeps a supported set correction.

When a title already matches the proposed spelling and Relisten has no receipt for writing it, the importer leaves it alone. This protects local edits across a notes refresh. It also means that if archive.org replaces a full title with an abbreviation, the previous full title can survive withdrawal.

## Withdraw one field

To remove location fills, set `RecordingMetadata__PublishLocation=false` everywhere, leave the other fields as configured and **keep Mode enabled**. Run the same SQL again and check the next full refresh. Turning extraction off prevents archive.org from selecting due rows.

The importer restores current provider values and preserves later manual credit edits and moderated tracks. It leaves unused venues, cached replies and curator rulings intact. The show venue picker runs independently on rebuild.
