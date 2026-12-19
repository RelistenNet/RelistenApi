import {
  baseline,
  changes,
  evidenceName,
  fieldNames,
  fileTags,
  snapshotLabel,
  titleChange,
} from "./changes.js";
import { compareFields, audioFields, changeSummary } from "./fields.js";
import { evidence, support, conflict } from "./evidence.js";
import {
  resultPage,
  outcomeNames,
  isHidden,
  methods,
  e,
  href,
  number,
  choices,
  loadJson,
  rememberResults,
} from "./scores.js";

const main = document.querySelector("main");
const nav = (id) => document.getElementById(id);
const idLink = (id) => encodeURIComponent(id);
const time = (n) => Math.floor(n / 60) + ":" + String(n % 60).padStart(2, "0");
const requested = () => Object.fromEntries(new URLSearchParams(location.hash.slice(1)));
const active = (k, v) => (k === v ? ' aria-current="page"' : "");
const plural = (n, unit) => `${number(n)} ${unit}${n === 1 ? "" : "s"}`;
const cache = new Map();
let catalog,
  rows,
  available,
  byShow,
  defaults,
  baselineRows,
  routeVersion = 0;

async function recording(path) {
  if (!cache.has(path)) {
    if (cache.size >= 8) cache.delete(cache.keys().next().value);
    cache.set(path, await loadJson(path));
  }
  return cache.get(path);
}

function songName(part) {
  const name = catalog.songNames?.[part.songId];
  return e(part.title) + (name && name !== part.title ? " → " + e(name) : "");
}

function checkLine(c, p) {
  if (c.outcome === "excluded") {
    if (c.feature === "opener") {
      return `<div class="check">Excluded from the Phish.in comparison. ${e(c.actual)}</div>`;
    }
    return `<div class="check">Excluded from scoring. The original file has no reliable title.
      <a href="${href({ ...p, track: c.position, hidden: null })}">Open the original</a></div>`;
  }
  const desc =
    c.feature === "start"
      ? "Reference jump"
      : c.feature === "opener"
        ? "Phish.in"
        : isHidden(c.feature)
          ? "Hidden file tag"
          : (p.sample || "").startsWith("Practice")
            ? "Earlier reading"
            : "Reference";
  const actual = c.actual == null ? "" : " · Output “" + e(c.actual) + "”";
  return `<div class="check"><span class="badge ${c.outcome}">${e(outcomeNames[c.outcome])}</span>
    ${c.expected ? desc + " · “" + e(c.expected) + "”" : "No reference here"}${actual}
    ${
      c.withheldReason
        ? `<p><b>Luna proposed “${e(c.matchingProposal)}”.</b> ${e(c.withheldReason)}</p>`
        : ""
    }
    </div>`;
}

// A file is the unit of comparison. Keep its playback position fixed
// while changing the input or the method.
async function compareFile(target, p, data) {
  const paired = catalog.paired;
  const variants = { [p.source === "meta" ? "meta" : "full"]: data };
  if (paired) {
    try {
      if (!variants.full && rows.has(p.id)) variants.full = await recording(rows.get(p.id).file);
      if (!variants.meta) {
        const baseline = await metadataRows();
        const row = baseline.get(p.id);
        if (row) variants.meta = await recording("metadata/" + row.file);
      }
    } catch {
      // Still show the methods for the input that loaded.
    }
  }
  if (!target.isConnected) return;
  const columns = paired
    ? [
        ["meta", "JSON only"],
        ["full", "JSON + text"],
      ]
    : [["full", "Result"]];
  const value = (method, source) => {
    const results = p.hidden ? variants[source]?.masked : variants[source]?.results;
    if (!results) return "<td>Unavailable</td>";
    const output = results[method] || results.combined;
    const file = output.tracks[p.track - 1];
    const jump = output.sets.find((s) => s.startTrack === p.track && p.track > 1);
    const label = file?.title ? e(file.title) : "<i>Unnamed</i>";
    const selected = method === p.method && source === (p.source || "full");
    return `<td><a href="${href({ ...p, method, source })}"${
      selected ? ' aria-current="true"' : ""
    }>
      ${jump ? `<strong>${e(jump.label)} ↳</strong> ` : ""}${label}</a></td>`;
  };
  target.innerHTML = `<table class="compare">
    <caption>File ${p.track} · Tap a result for its evidence.</caption>
    <thead><tr><th>Method</th>${columns
      .map(([, label]) => `<th>${label}</th>`)
      .join("")}</tr></thead>
    <tbody>${Object.entries(methods)
      .map(
        ([method, label]) =>
          `<tr><th scope="row">${method === "luna" ? "Luna + checks" : label}</th>${columns
            .map(([source]) => value(method, source))
            .join("")}</tr>`,
      )
      .join("")}</tbody></table>`;
}

async function metadataRows() {
  if (!baselineRows) {
    const baseline = await loadJson("metadata/catalog.json");
    baselineRows = new Map(baseline.recordings.map((r) => [r.identifier, r]));
  }
  return baselineRows;
}

function linkComparisons(page, data) {
  for (const panel of main.querySelectorAll("details.track")) {
    const open = () => {
      if (!panel.open) return;
      panel.removeEventListener("toggle", open);
      const target = panel.querySelector(".variants");
      compareFile(target, { ...page, track: Number(target.dataset.file) }, data);
    };
    panel.addEventListener("toggle", open);
    open();
  }
}

function trackEvidence(p, data, row) {
  const gains = p.hidden ? data.maskedLuna : row.luna;
  const held = p.hidden ? data.maskedWithheld : data.withheld;
  const combined = p.method === "combined" || p.method === "enriched";
  const titles = new Set(combined && gains ? gains.titles : []);
  const jumps = new Set(combined && gains ? gains.starts : []);
  // A withheld proposal can agree with a name independently established
  // by the parser. Keep it out of the conflict count and out of the output.
  const rejected = new Map();
  for (const r of [...(held?.titles || []), ...(held?.sections || [])]) {
    if (!rejected.has(r.position)) rejected.set(r.position, []);
    rejected.get(r.position).push(r);
  }
  return { titles, jumps, rejected };
}

// Credit a method only for a title it actually placed on this file. A
// rejected suggestion can appear next to an independent parser result.
function titleOrigin(track, variants, method, extra) {
  if (!track.support || track.support.otherIdentifier) return "";
  if (track.action === "ReadFilename") return "From filename";
  if (extra.titles.has(track.position)) return "Added by Luna";
  if (method === "parser") return "Parser";
  if (method === "luna") return "Luna + checks";

  const matches = (name) => variants[name]?.tracks[track.position - 1]?.title === track.title;
  if (matches("parser")) return matches("luna") ? "Parser + Luna" : "Parser";
  return matches("luna") ? "Luna + checks" : "";
}

function fileComparison(data, page, track, saved) {
  if (page.hidden) return "";
  const { mp3, original } = fileTags(data, track);
  const row = (label, value) =>
    `<div class="reading"><dt>${label}</dt><dd>${e(value || "Missing")}</dd></div>`;
  const present = saved?.titles[track.position - 1];
  const kept = present && (!track.title || track.title === present);
  const label = saved ? (kept ? "Keep" : "Proposed") : "Item value";
  const next = kept ? present : track.title || "No title assigned";
  const source = original ? row("Original title", original.title) : "";
  const from =
    mp3?.title === track.originalTitle
      ? "MP3 title"
      : original?.title === track.originalTitle
        ? "original file title"
        : track.file === track.originalTitle
          ? "MP3 filename"
          : null;
  return `<h3>archive.org JSON</h3><dl>
    ${row("MP3 title", mp3?.title)}${source}${row("Filename", track.file)}</dl>
    ${from ? `<p class="sub">The importer uses the ${from}.</p>` : ""}
    <h3>${saved ? e(snapshotLabel(data.catalog)) : "Item comparison"}</h3>
    <dl>${row(saved ? "Now" : "Import rule", present || track.originalTitle)}
    ${row(label, next)}</dl>`;
}

function fileSummary(track, saved, hidden) {
  const previous = saved ? titleChange(saved, track) : null;
  const before = previous?.before || track.originalTitle;
  const changed = previous ? previous.changed : track.title && track.title !== before;
  const label = saved ? "Now" : hidden ? "Test input" : "Import rule";
  if (changed) {
    return `<span class="before">${label} · ${e(before)}</span><b class="after">${
      saved ? "Proposed" : "Item value"
    } · ${e(track.title)}</b>`;
  }
  const status = !track.title
    ? saved
      ? "Unresolved · keep current label"
      : "No safe title"
    : saved
      ? "Unchanged"
      : "Kept input";
  return `<span class="before">${status}</span><b>${e(before || "No title")}</b>`;
}

function renderTracks(p, data, row, result, checks) {
  const saved = baseline(data, p);
  const extra = trackEvidence(p, data, row);
  const variants = p.hidden ? data.masked : data.results;
  const links = [];
  const related = (items, label) => {
    if (!items.size) return;
    const track = items.keys().next().value;
    links.push(`<a href="${href({ ...p, track })}">${label}</a>`);
  };
  related(extra.titles, "Luna adds " + plural(extra.titles.size, "name"));
  related(extra.jumps, "Luna adds " + plural(extra.jumps.size, "jump"));
  related(extra.rejected, "Luna placements held on " + plural(extra.rejected.size, "file"));
  const tracks = result.tracks;
  const jumps = result.sets
    .map(
      (s) =>
        `<a class="jump" href="${href({ ...p, track: s.startTrack })}">${e(s.label)} <b>#${
          s.startTrack
        }</b></a>`,
    )
    .join("");
  const actions = [
    ["FillGap", "new name"],
    ["ReadFilename", "title from a filename"],
    ["ExpandMedley", "expanded medley"],
  ];
  const edits = actions
    .map(([key, label]) => {
      const n = tracks.filter((t) => t.action === key).length;
      return n ? plural(n, label) : "";
    })
    .filter(Boolean)
    .join(" · ");
  const empty = tracks.filter((t) => !t.title).length;
  const count = result.sets.filter((s) => s.startTrack > 1).length;
  const conflicts = new Set(result.review.filter((r) => r.track).map((r) => r.track));
  const unlinked = result.setlist.filter((s) => s.track === null).length;
  const info = `<p class="guide">${
    saved?.sets.length === 1 ? "Relisten has one set. The jumps below are proposals. " : ""
  }${plural(tracks.length, "file")} · ${
    edits ? edits + " · " : ""
  } ${empty} unresolved · ${plural(count, "later jump")}</p>
    ${jumps ? `<div class="jumps">${jumps}</div>` : ""}
    ${links.length ? `<div class="line guide">${links.join("")}</div>` : ""}
    ${
      conflicts.size || unlinked
        ? `<div class="line guide">${
            conflicts.size
              ? `<a href="${href({ ...p, track: [...conflicts][0] })}">${
                  conflicts.size
                } with conflicting evidence</a>`
              : ""
          }
    ${
      unlinked
        ? `<a href="${href({ ...p, tab: "list" })}">${plural(
            unlinked,
            "printed song",
          )} without a file</a>`
        : ""
    }</div>`
        : ""
    }`;

  const body = tracks
    .map((t) => {
      const start = result.sets.find((s) => s.startTrack === t.position);
      const section = start
        ? `<div class="section"><b>${e(start.label)}${
            extra.jumps.has(t.position) ? " · Added by Luna" : ""
          }</b><a href="${href({ ...p, track: t.position })}">Starts at file ${
            t.position
          }</a></div>`
        : "";
      const badge = conflicts.has(t.position)
        ? '<span class="badge warn">Review</span>'
        : t.support
          ? `<span class="badge good">${
              t.support.otherIdentifier
                ? "Other tape"
                : t.support.confidence === "Exact"
                  ? "Direct"
                  : "Likely"
            }</span>`
          : "";
      const held = extra.rejected.get(t.position) || [];
      const origin = titleOrigin(t, variants, p.method, extra);
      const source =
        t.support && !t.support.otherIdentifier ? evidenceName(t.support.evidence) : "";
      const badges =
        badge +
        (origin ? `<span class="badge good">${origin}</span>` : "") +
        (held.length ? '<span class="badge warn">Luna placement held</span>' : "");
      const parts = t.parts
        .map(
          (x) =>
            songName(x) +
            (x.qualifiers.length ? " · " + x.qualifiers.map(e).join(", ") : "") +
            (x.notes?.length ? " · " + x.notes.map(e).join(", ") : ""),
        )
        .join("<br>");
      const here = { ...p, track: t.position, doc: null, line: null };
      return `${section}<details id="file-${t.position}" class="track" ${
        +p.track === t.position ? "open" : ""
      }>
      <summary><span class="n">${t.position}</span><span>${fileSummary(
        t,
        saved,
        p.hidden,
      )}${badges}</span>
      <span class="time">${time(t.seconds)}</span></summary>
      <div class="explain">${fileComparison(data, p, t, saved)}
      ${
        support(t.support, here) ||
        (t.title ? "" : "<p>The evidence does not establish a title for this file.</p>")
      }
      ${
        start?.support
          ? `<h3>Why ${e(start.label)} starts here</h3>${support(start.support, here)}`
          : ""
      }
      ${held
        .map(
          (v) => `<div class="flag"><strong>Luna suggested ${
            v.title ? "a title" : "a set start"
          } · ${e(v.title || v.label)}</strong>
        <p>Why this placement was held · ${e(v.withheldReason)}</p></div>`,
        )
        .join("")}
      ${result.review
        .filter((c) => c.track === t.position)
        .map((c) => conflict(c, here))
        .join("")}
      ${
        parts &&
        (t.parts.length > 1 ||
          t.parts.some((x) => x.songId || x.notes?.length || x.qualifiers.length))
          ? `<p class="sub"><b>${
              t.parts.length === 1 && t.parts[0].songId ? "Matches catalog song" : "Song details"
            }</b><br>${parts}</p>`
          : ""
      }
      ${checks
        .filter((c) => c.position === t.position)
        .map((c) => checkLine(c, p))
        .join("")}
      ${
        p.note && +p.track === t.position
          ? `<p class="notice"><b>Reference note</b> · ${e(p.note)}</p>`
          : ""
      }
      <div class="variants" data-file="${t.position}"></div>
      <div class="line"><a class="sub" href="${href({
        ...here,
        tab: "input",
      })}">File in archive.org JSON</a>
      <a class="sub" href="${href({ ...here, tab: "json" })}">File in output JSON</a>
      <a class="sub" href="${href(here)}">Link to file ${t.position}</a></div></div>
    </details>`;
    })
    .join("");
  const missing = checks.filter((c) => c.feature === "opener" && !c.position);
  return (
    info +
    `<div class="panel">${body}</div>` +
    (missing.length
      ? "<h3>Openings without a jump</h3>" + missing.map((c) => checkLine(c, p)).join("")
      : "")
  );
}

function fields(p, data, result, checks) {
  const comparison = compareFields(p, data, result);
  if (comparison) {
    const notes = result.review
      .filter((c) => !c.track)
      .map((c) => conflict(c, p))
      .join("");
    const references = checks.filter((c) => ["venue", "location", "taper"].includes(c.feature));
    return (
      comparison +
      notes +
      references.map((c) => checkLine(c, p)).join("") +
      audioFields(p, data, result)
    );
  }
  const details = result.recording;
  const fact = (name, value, proof) =>
    value
      ? `<div class="fact"><dt>${e(name)}</dt><dd>${e(value)}${evidence(proof, p)}</dd></div>`
      : "";
  const keys = {
    kind: "Recording type",
    equipment: "Equipment",
    position: "Microphone position",
    source: "Source",
    lineage: "Transfer chain",
    mix: "Mix",
  };
  const basic = Object.entries(keys)
    .map(([k, v]) => fact(v, details[k], details.evidence[k]))
    .join("");
  const roles = {
    taper: "Recorded by",
    transfer: "Transferred by",
    mastering: "Mastered by",
    matrixBy: "Matrix by",
  };
  const credits = details.credits
    .map((v) => fact(roles[v.role] || v.role, v.name, v.evidence))
    .join("");
  const issues = details.issues
    .map((v) => fact(v.kind === "patch" ? "Patch" : "Recording issue", v.description, v.evidence))
    .join("");
  const panel = (name, rows) =>
    `<h2>${name}</h2><dl class="panel">${
      rows || '<div class="pad sub">No evidence found.</div>'
    }</dl>`;
  return `<div class="fields"><div>${panel(
    "Venue",
    fact("Site", result.venue, details.evidence.venue) +
      fact("Location", result.location, details.evidence.location),
  )}
    ${result.review
      .filter((c) => !c.track)
      .map((c) => conflict(c, p))
      .join("")}
    ${checks
      .filter((c) => c.feature === "venue" || c.feature === "location")
      .map((c) => checkLine(c, p))
      .join("")}
    ${panel("Credits", credits)}
    ${checks
      .filter((c) => c.feature === "taper")
      .map((c) => checkLine(c, p))
      .join("")}</div><div>${basic ? panel("Recording", basic) : ""}${
      issues ? panel("Issues and patches", issues) : ""
    }</div></div>`;
}

function printed(p, result) {
  const list = result.setlist;
  if (!list.length) return '<p class="pad">No printed list could be recovered.</p>';
  return `<p class="guide">${
    list.length
  } entries in reading order. A file number is a link to the playable track. Unplaced names stay in this list.</p>
    <div class="panel">${list
      .map(
        (s, i) =>
          `${
            s.section && s.section !== list[i - 1]?.section
              ? `<div class="section"><b>${e(s.section)}</b></div>`
              : ""
          }
      <div class="entry">${
        s.track
          ? `<a href="${href({ ...p, tab: "tracks", track: s.track })}">File ${s.track}</a>`
          : "<small>Unplaced</small>"
      }
        <div>${e(s.title)} <a class="sub" href="${href({
          ...p,
          tab: "text",
          doc: s.evidence.source,
          line: s.evidence.line,
        })}">Line ${s.evidence.line}</a></div></div>`,
      )
      .join("")}</div>`;
}

function sourceText(p, data) {
  if (!data.documents.length) return '<p class="pad">This input contains no readable text.</p>';
  const doc =
    data.documents.find((d) => d.name === p.doc) ||
    data.documents.find((d) => !d.excludedReason && !d.name.startsWith("metadata.")) ||
    data.documents[0];
  return `<div class="panel"><div class="codebar">
   <select aria-label="Document" id="document">${data.documents
     .map(
       (d) =>
         `<option value="${e(d.name)}" ${d === doc ? "selected" : ""}>${e(d.name)}${
           d.excludedReason ? " (excluded)" : ""
         }</option>`,
     )
     .join("")}</select>
   ${
     p.track ? `<a href="${href({ ...p, tab: "tracks" })}">Back to file ${e(p.track)}</a>` : ""
   }</div>
   ${
     doc.excludedReason
       ? `<p class="pad">Excluded from extraction. ${e(doc.excludedReason)}</p>`
       : ""
   }
   <div class="textfile">${doc.text
     .split(/\r\n?|\n/)
     .map(
       (line, i) =>
         `<div id="line-${i + 1}" class="code ${
           doc.name === p.doc && i + 1 === +p.line ? "mark" : ""
         }"><span>${i + 1}</span>${e(line)}</div>`,
     )
     .join("")}</div></div>`;
}

// Mark a complete object inside the actual serialization. Copy still
// returns the whole JSON document, including fields outside the track.
function jsonView(value, selection) {
  const json = JSON.stringify(value, null, 2);
  if (!selection) return e(json);
  const indent = selection === value.metadata ? "  " : "    ";
  const fragment = JSON.stringify(selection, null, 2).replaceAll("\n", "\n" + indent);
  const start = json.indexOf(fragment);
  if (start < 0) return e(json);
  return (
    e(json.slice(0, start)) +
    '<mark id="current-file">' +
    e(fragment) +
    "</mark>" +
    e(json.slice(start + fragment.length))
  );
}

function jsonPanel(p, data, result) {
  const input = p.tab === "input";
  const source = p.hidden
    ? {
        metadata: data.archive.metadata,
        files: result.tracks.map((t) => ({
          position: t.position,
          name: t.file,
          seconds: t.seconds,
          title: t.originalTitle,
        })),
      }
    : data.archive;
  const note = p.hidden
    ? "This test hid the titles and replaced filenames with track codes. The notes stayed intact."
    : "Snapshot of the public music fields, originals and playable MP3s. Common contact details are removed.";
  const description = input
    ? `${note} <a href="https://archive.org/metadata/${idLink(
        p.id,
      )}" target="_blank" rel="noopener">Live archive.org JSON ↗</a>`
    : `Final ${e(
        methods[p.method],
      )} result. Positions start at 1. A null title means no reliable name was found. Any saved label stays in place.`;
  const track = result.tracks[Number(p.track) - 1];
  const selection = input
    ? p.doc?.startsWith("metadata.")
      ? source.metadata
      : source.files.find((f) => f.name === p.doc) ||
        source.files.find((f) => f.name === track?.file)
    : track;
  const back = track
    ? `<a href="${href({ ...p, tab: "tracks" })}">Back to file ${track.position}</a>`
    : "";
  return `<p class="guide">${description}</p><div class="panel"><div class="codebar">
    <strong>${
      input ? "Input" : "Output"
    } JSON</strong>${back}<button id="copy">Copy</button></div>
    <pre id="json">${jsonView(input ? source : result, selection)}</pre></div>`;
}

const explanations = {
  parser: "C# reads the files and printed lists using numbers, durations and existing titles.",
  luna: "Luna reads the item. C# checks its quotes, timing and proposed positions.",
  combined:
    "The parser and Luna read this item. Direct file evidence takes priority when they disagree.",
  enriched: "Combined, plus aligned files from other archive.org recordings of this show.",
};

function showLinks(p, row) {
  if (p.method !== "enriched") return "";
  const paired = (id) => rows.has(id) && (!baselineRows || baselineRows.has(id));
  const show = (byShow.get(row.showId) || []).filter(
    (r) => r.identifier !== row.identifier && paired(row.identifier) && paired(r.identifier),
  );
  return `<div class="guide">${
    show.length
      ? `Other recordings of this show in the sample · ${show
          .map(
            (r) =>
              `<a href="${href({ id: r.identifier, source: p.source })}">${e(r.identifier)}</a>`,
          )
          .join(", ")}.`
      : "No other recording is available for this comparison."
  }</div>`;
}

function sourceLink(p, data, row) {
  const current = document.querySelector('meta[name="current-recording-review"]')?.content;
  const review = data.details?.[p.method] || data.details?.combined;
  const summary = changeSummary(review?.additions, review?.confirmations, review?.check);
  const link = href({ id: p.id, tab: "info", source: p.source, method: p.method });
  let detailLink = "";
  if (current && !data.readings) {
    const latest = row.latestDetails;
    const label = latest
      ? changeSummary(latest.additions, latest.confirmations, latest.check)
      : "Compare recording and show";
    const latestLink = href({ id: p.id, tab: "info", source: p.source });
    detailLink = `<a class="delta" href="${e(current)}${latestLink}">Latest review · ${e(
      label,
    )} →</a>`;
  } else if (data.readings && p.tab === "tracks" && baseline(data, p)) {
    detailLink = `<a class="delta" href="${link}">Source · ${e(summary)} →</a>`;
  }
  return detailLink;
}

function tapePanel(page, data, row, result, checks) {
  switch (page.tab) {
    case "changes":
      return changes(page, data);
    case "info":
      return fields(page, data, result, checks);
    case "list":
      return printed(page, result);
    case "text":
      return sourceText(page, data);
    case "json":
    case "input":
      return jsonPanel(page, data, result);
    default:
      return renderTracks(page, data, row, result, checks);
  }
}

function inputSelector(p) {
  if (catalog.metadataOnly) return '<p class="guide">JSON only</p>';
  if (!catalog.paired) return "";
  if (!rows.has(p.id))
    return '<p class="notice">Showing JSON only. The run with text files failed.</p>';
  if (baselineRows && !baselineRows.has(p.id)) {
    return '<p class="notice">Showing JSON and text. No JSON-only comparison is available.</p>';
  }
  return choices(
    { ...p, source: p.source || "full" },
    "source",
    { meta: "JSON only", full: "JSON + text" },
    "inputs",
  );
}

function reviewStatus(page, data, test) {
  if (page.hidden) return test;
  const hold = data.catalog?.playback?.hold;
  if (hold) return `<p class="notice">Held · ${e(hold)} Showing the archive.org item only.</p>`;
  if (baseline(data, page)) {
    return `<span class="snapshot">${e(snapshotLabel(data.catalog))} → proposed</span>`;
  }
  return '<p class="guide">No verified playback comparison. Track comparisons start with the archive.org import rules.</p>';
}

function methodControls(p, data, inputs) {
  const { tab } = p;
  const track = { ...p, tab: "tracks" };
  const methodsNav = choices(
    { ...p, tab: tab === "changes" ? "tracks" : tab },
    "method",
    methods,
    "methods",
  );
  const sourceNav = inputSelector(p);
  const test = !data.masked
    ? ""
    : p.hidden
      ? `<div class="notice"><b>Hidden-title test.</b> Only the answer key sees the real tags.
      <a href="${href({ ...track, hidden: null })}">See original recording</a></div>`
      : `<a href="${href({ ...track, hidden: 1 })}">Try hidden titles</a>`;
  const controls = `<div class="line guide"><strong>Input</strong>
    ${Object.entries(inputs)
      .map(
        ([k, t]) =>
          `<a href="${href({ ...p, tab: k, doc: null, line: null })}"${active(tab, k)}>${e(
            t,
          )}</a>`,
      )
      .join("")}
    ${!p.hidden ? test : ""}</div>
    <div class="bar">${sourceNav}${methodsNav}</div>
    <p class="guide">${e(explanations[p.method])}</p>`;
  const expanded =
    p.hidden || p.method !== "combined" || p.source === "meta" || catalog.metadataOnly;
  const tools = `<details class="tools"${expanded ? " open" : ""}><summary>Inputs and methods${
    expanded ? " · " + e(methods[p.method]) : ""
  }</summary>
    <p>Relisten imports structured tags and saves the description and notes as text. For track names it tries the MP3 title, then the original file’s title, then the filename.</p>
    <p>The new parser uses C# rules to read those fields, filenames and any included text files. Luna offers a second reading. Both can cite the same line. Combined checks their proposals against the files.</p>
    ${controls}</details>`;
  return reviewStatus(p, data, test) + tools;
}

function activatePanel(page, data) {
  const { tab } = page;
  nav("document")?.addEventListener(
    "change",
    (ev) => (location.hash = href({ ...page, doc: ev.target.value, line: null })),
  );
  nav("copy")?.addEventListener("click", async (ev) => {
    const button = ev.currentTarget;
    try {
      await navigator.clipboard.writeText(nav("json").textContent);
      button.textContent = "Copied";
    } catch {
      const selection = window.getSelection();
      selection.selectAllChildren(nav("json"));
      button.textContent = "Selected";
    }
  });
  if (tab === "tracks") linkComparisons({ ...page, doc: null, line: null }, data);
  const target =
    tab === "info" && page.field
      ? nav("detail-" + page.field)
      : tab === "text" && +page.line
        ? main.querySelector(".textfile .mark")
        : tab === "tracks" && +page.track
          ? nav("file-" + Number(page.track))
          : nav("current-file");
  if (target)
    requestAnimationFrame(() =>
      target.scrollIntoView({ block: tab === "tracks" ? "start" : "center" }),
    );
}

function renderTape(p, data, row) {
  p.method = Object.hasOwn(methods, p.method) ? p.method : "combined";
  p.hidden = data.masked && p.hidden === "1" ? "1" : null;
  const results = p.hidden ? data.masked : data.results;
  const result = results[p.method] || results.combined;
  const saved = baseline(data, p);
  const canCompare =
    saved && p.method === "combined" && p.source !== "meta" && !catalog.metadataOnly;
  const tabs = {
    ...(canCompare ? { changes: "Changes" } : {}),
    tracks: "Tracks",
    info: "Source",
    list: "Setlist",
    json: "JSON",
  };
  const attachments = data.documents.filter((d) => !d.name.startsWith("metadata.")).length;
  const inputs = {
    input: "archive.org JSON",
    text: attachments ? "Notes + " + plural(attachments, "file") : "Notes",
  };
  const tab = (p.tab = Object.hasOwn({ ...tabs, ...inputs }, p.tab)
    ? p.tab
    : canCompare && !p.track
      ? "changes"
      : "tracks");
  const checks = (data.checks?.[p.method] || []).filter(
    (c) => isHidden(c.feature) === !!p.hidden,
  );
  const page = {
    ...p,
    sample: row.sample,
    note: data.note,
    doc: tab === "tracks" ? null : p.doc,
  };
  const dataLink = `https://archive.org/details/${idLink(p.id)}`;
  const back = rememberResults();
  document.title = `${row.artist || p.id} · ${row.date || "archive.org"} · Relisten`;
  const navigation = choices(
    { ...p, track: null, field: null, doc: null, line: null },
    "tab",
    tabs,
    "tabs",
  );
  main.innerHTML = `<div class="line between"><span class="when">${e(
    row.collection || "archive.org",
  )} · ${e(row.date || "Undated")}</span>
    ${back ? `<a class="sub" href="${e(back)}">Back to results</a>` : ""}</div>
    <h1>${e(row.artist || "Unknown artist")}</h1>
    <a class="mono" href="${dataLink}" target="_blank" rel="noopener">${e(p.id)} ↗</a>
    ${methodControls(p, data, inputs)}
    ${data.warnings.map((w) => `<p class="notice">${e(w)}</p>`).join("")}
    ${showLinks(page, row)}
    ${navigation}${sourceLink(page, data, row)}${tapePanel(page, data, row, result, checks)}
    ${
      data.note && (tab !== "tracks" || !p.track)
        ? `<details class="more"><summary>How to read this recording</summary><p>${e(
            data.note,
          )}</p></details>`
        : ""
    }
    <div class="line"><a href="#page=find">Find another tape</a><a href="#page=results">Compare results</a></div>`;
  activatePanel(page, data);
}

const kinds = {
  all: ["All recordings", () => true],
  lunaNames: ["Luna adds track names", (r) => r.luna?.titles.length],
  lunaStarts: ["Luna adds set starts", (r) => r.luna?.starts.length],
  withheld: ["Luna placements held", (r) => r.luna?.withheld.length],
  aud: ["Audience", (r) => r.kind === "AUD"],
  sbd: ["Soundboard", (r) => r.kind === "SBD"],
  matrix: ["Matrix", (r) => r.kind === "Matrix"],
  flag: [
    "AUD with a soundboard flag",
    (r) => r.kind === "AUD" && r.verifiedPlayback && r.soundboard,
  ],
  unresolved: ["Unresolved recording type", (r) => !r.kind],
  fields: ["All recording additions", (r) => r.filledFields?.length || r.confirmedFields?.length],
  missing: [
    "Place missing from show",
    (r) => r.filledFields?.some((k) => ["location", "venue"].includes(k)),
  ],
  technical: [
    "New credits or audio details",
    (r) => r.filledFields?.some((k) => !["location", "venue"].includes(k)),
  ],
  confirmed: ["Matches the show", (r) => r.confirmedFields?.length],
  verify: ["Places to check", (r) => r.checkFields?.length],
  changes: ["Track gaps filled", (r) => r.titles > 0],
  starts: ["Set starts", (r) => r.starts > 0],
  review: ["Conflicting evidence", (r) => r.conflicts > 0],
  unplaced: ["Unplaced names", (r) => r.unplaced > 0],
  peers: ["Changed by another recording", (r) => r.otherTitles + r.otherStarts > 0],
  warnings: ["Missing attachments", (r) => r.warnings > 0],
  masked: ["Hidden-title tests", (r) => r.masked],
};
function findPage(p) {
  document.title = "Find a recording · Relisten";
  main.innerHTML = `<h1>Find a recording</h1>
    <div class="line"><input id="search" type="search" placeholder="Artist, date or identifier" aria-label="Artist, date or identifier" value="${e(
      p.q || "",
    )}">
    <select id="filter" aria-label="Show recordings with">${Object.entries(kinds)
      .map(
        ([key, [label]]) =>
          `<option value="${key}" ${p.kind === key ? "selected" : ""}>${e(label)}</option>`,
      )
      .join("")}</select></div>
    <p class="guide" id="status" aria-live="polite"></p><div id="matches"></div>`;
  const search = nav("search"),
    filter = nav("filter");
  function list(limit = 40) {
    const q = search.value.toLowerCase().trim().split(/\s+/);
    const kind = filter.value;
    const field = kind.startsWith("new-")
      ? kind.slice(4)
      : ["aud", "sbd", "matrix", "flag", "unresolved"].includes(kind)
        ? "kind"
        : null;
    const positions = { lunaNames: "titles", lunaStarts: "starts", withheld: "withheld" }[kind];
    const details = ["fields", "confirmed", "missing", "technical", "verify"].includes(kind);
    const found = available.filter(
      (r) =>
        kinds[kind][1](r) &&
        q.every((w) =>
          [r.artist, r.date, r.identifier, r.collection].join(" ").toLowerCase().includes(w),
        ),
    );
    nav("status").textContent = `${number(
      found.length,
    )} recordings · Counts use the combined result with the original tags.`;
    nav("matches").innerHTML = `<div class="panel rows">${found
      .slice(0, limit)
      .map(
        (r) =>
          `<a href="${href({
            id: r.identifier,
            tab: field || details ? "info" : null,
            field,
            track: r.luna?.[positions]?.[0],
            source: rows.has(r.identifier) ? null : "meta",
            method: kind === "peers" ? "enriched" : null,
            hidden: kind === "masked" ? 1 : null,
          })}">
      <div class="line between"><strong>${e(r.artist || "Unknown artist")}</strong><span>${e(
        r.date,
      )}</span></div>
      ${
        r.luna
          ? `<p class="sub">${e(r.kind || "Type unresolved")}${
              r.verifiedPlayback && r.soundboard ? " · Marked soundboard" : ""
            }${positions ? " · " + plural(r.luna[positions].length, "matching file") : ""}</p>`
          : ""
      }
      <span class="mono">${e(r.identifier)}</span><p class="sub">${
        !catalog.metadataOnly && rows.has(r.identifier) ? "" : "JSON only · "
      }${e(r.collection)} · ${plural(r.tracks, "file")} · ${plural(r.titles, "suggested label")}${
        r.filenames ? ` · ${r.filenames} from filenames` : ""
      }${r.medleys ? ` · ${plural(r.medleys, "medley")} expanded` : ""} · ${plural(
        r.starts,
        "later jump",
      )}</p>${
        r.verifiedPlayback
          ? `<p class="added">${e(
              changeSummary(r.filledFields, r.confirmedFields, r.checkFields),
            )}</p>`
          : '<p class="sub">Item evidence only · no verified comparison</p>'
      }</a>`,
      )
      .join("")}</div>${found.length > limit ? '<button id="more">Show more</button>' : ""}`;
    nav("more")?.addEventListener("click", () => list(limit + 50));
    history.replaceState(null, "", href({ page: "find", q: search.value, kind }));
  }
  search.oninput = filter.onchange = () => list();
  list();
}

async function render() {
  const version = ++routeVersion;
  const p = requested();
  const current = ["find", "results"].includes(p.page) ? p.page : "tape";
  for (const k of ["tape", "find", "results"]) {
    if (k === current) nav(k).setAttribute("aria-current", "page");
    else nav(k).removeAttribute("aria-current");
  }
  window.scrollTo(0, 0);
  main.focus({ preventScroll: true });
  try {
    if (current === "find") return findPage(p);
    if (current === "results") {
      main.innerHTML = '<p role="status">Loading the reference checks…</p>';
      const display = await resultPage(catalog, p);
      if (version === routeVersion) display(main);
      return;
    }
    if (!p.id && !available.length) {
      main.innerHTML =
        '<p class="notice">No recordings succeeded. <a href="#page=results">See failures</a></p>';
      return;
    }
    if (!p.id) Object.assign(p, defaults);
    const row = rows.get(p.id);
    if (catalog.paired && !row && baselineRows?.has(p.id)) p.source = "meta";
    const directory = catalog.paired && p.source === "meta" ? "metadata/" : "";
    let selected = row;
    if (directory) {
      await metadataRows();
      if (version !== routeVersion) return;
      selected = baselineRows.get(p.id);
      if (row && (!selected || (p.hidden === "1" && row.masked && !selected.masked))) {
        main.innerHTML = `<p class="notice">The JSON-only comparison failed for this recording.</p>
          <a href="${href({ ...p, source: "full" })}">See the result with attachments</a>`;
        return;
      }
    }
    if (!selected) throw Error("This recording is outside the sample. Try Find.");
    if (p.hidden === "1" && !selected.masked) {
      main.innerHTML = `<p class="notice">This item has no hidden-title test.</p>
        <a href="${href({ ...p, hidden: null })}">Open the original</a>`;
      return;
    }
    nav("tape").href = href(p);
    const data = await recording(directory + selected.file);
    if (version === routeVersion) renderTape(p, data, selected);
  } catch (error) {
    if (version === routeVersion)
      main.innerHTML = `<h2>Couldn’t open this view</h2><p>${e(error.message)}</p>
      <p><a href="#page=find">Find a recording</a></p>`;
  }
}

try {
  catalog = await loadJson("catalog.json");
  if (catalog.study) {
    nav("findings").hidden = !catalog.study.summary;
    if (catalog.study.summary === "parent")
      nav("findings").querySelector("a").href = "../findings.html";
    nav("results").href = href({ page: "results", group: catalog.study.group });
  }
  rows = new Map(catalog.recordings.map((r) => [r.identifier, r]));
  available = catalog.recordings;
  if (!available[0]?.luna) {
    for (const key of [
      "lunaNames",
      "lunaStarts",
      "withheld",
      "aud",
      "sbd",
      "matrix",
      "flag",
      "unresolved",
    ])
      delete kinds[key];
  }
  if (available[0]?.filledFields) {
    for (const [key, label] of Object.entries(fieldNames)) {
      kinds["new-" + key] = [
        "Missing " + label.toLowerCase(),
        (r) => r.filledFields?.includes(key),
      ];
    }
  } else {
    delete kinds.fields;
  }
  if (!catalog.hasCatalog) {
    delete kinds.missing;
    delete kinds.confirmed;
    delete kinds.technical;
    delete kinds.verify;
  }
  if (catalog.paired && (catalog.failures.length || catalog.metadataFailures?.length)) {
    const other = await metadataRows();
    available = available.concat([...other.values()].filter((r) => !rows.has(r.identifier)));
  }
  byShow = new Map();
  for (const row of available) {
    if (!byShow.has(row.showId)) byShow.set(row.showId, []);
    byShow.get(row.showId).push(row);
  }
  const first = available.find((r) => r.titles && r.starts && r.attachments) || available[0];
  defaults = rows.has(catalog.start?.id) ? catalog.start : { id: first?.identifier };
  window.addEventListener("hashchange", render);
  document.querySelector(".skip").onclick = (ev) => {
    ev.preventDefault();
    main.focus();
  };
  await render();
} catch (error) {
  main.innerHTML = `<h2>Couldn’t load the recording list</h2><p>${e(error.message)}</p>`;
}
