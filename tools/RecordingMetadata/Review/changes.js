import { e, href } from "./scores.js";

export const fieldNames = {
  venue: "Venue",
  location: "Location",
  taper: "Taper",
  lineage: "Lineage",
  source: "Audio source",
  transfer: "Transfer credit",
};

export function snapshotLabel(catalog) {
  const name = catalog?.production ? "Production" : "Relisten";
  return catalog?.exportedAt
    ? name + " · " + catalog.exportedAt.slice(0, 10)
    : name + " snapshot";
}

// A matched export is the only basis for a before/after claim. Older
// reviews can still show the archive.org inputs and extracted results.
export function baseline(data, page) {
  const saved = data.catalog?.playback;
  return !page.hidden && saved && !saved.hold && !data.warnings.length ? saved : null;
}

export function contribution(value, parser, luna) {
  const same = (r) => r.value === value;
  if (parser.some(same)) return luna.some(same) ? "Parser + Luna" : "Parser";
  return luna.some(same) ? "Luna" : "";
}

export function catalogField(data, result, details, key) {
  const metadata = data.archive.metadata;
  const tagKey = { location: "coverage", transfer: "transferer" }[key] || key;
  const tag = metadata[tagKey];
  const audio = result.recording;
  const credits = audio.credits.filter((c) => c.role === key);
  const value = result[key] || audio[key] || credits.map((c) => c.name).join(" · ");
  const proof = audio.evidence[key] || credits[0]?.evidence;
  const place = details.places[key];
  const current = place
    ? data.catalog.recording?.[key] || place.recording?.value
    : data.catalog?.[key];
  const filled = Boolean(
    place ? place.recording : current || data.catalog?.populated?.includes(key),
  );
  const check =
    details.check.includes(key) || result.review.some((c) => c.field === key && !c.track);
  const confirms = details.confirmations.includes(key);
  const add = !filled && !check && (confirms || details.additions.includes(key));
  return { key, tagKey, tag, value, proof, current, filled, place, check, confirms, add };
}

export function evidenceName(proof) {
  if (!proof) return "";
  if (proof.source.startsWith("metadata.")) return "archive.org " + proof.source.slice(9);
  return proof.line > 0 ? "Text file" : "Filename";
}

export function fileTags(data, track) {
  const files = data.archive.files;
  const mp3 = files.find((f) => f.name === track.file);
  const original = mp3?.original && files.find((f) => f.name === mp3.original);
  return { mp3, original };
}

// The item extractor returns null for files it couldn't name. An additive
// preview must leave the stored title visible, even when it's just a filename.
export function titleChange(saved, track) {
  const before = saved.titles[track.position - 1];
  const changed = Boolean(track.title && track.title !== before);
  const label = !track.title
    ? "Unresolved"
    : !changed
      ? "Unchanged"
      : track.action === "ReadFilename"
        ? "Filename cleanup"
        : track.action === "ExpandMedley"
          ? "Medley expanded"
          : "New label";
  return { before, changed, label };
}

function link(page, target, text, description = "") {
  return `<a class="change-link" href="${href({ ...page, ...target })}">
    <span>${e(text)}${
      description ? `<small>${e(description)}</small>` : ""
    }</span><span aria-hidden="true">›</span></a>`;
}

function titleSources(tracks, parser) {
  const matched = tracks.filter((t) => parser.tracks[t.position - 1].title === t.title).length;
  const missing = tracks.filter((t) => !parser.tracks[t.position - 1].title).length;
  const revised = tracks.length - matched - missing;
  const by = [];
  if (matched) by.push(matched + " from parser alone");
  if (missing) by.push(missing + " added by Luna");
  if (revised) by.push(revised + " revised with Luna");
  return " · " + by.join(", ");
}

function trackSummary(page, saved, result, data) {
  const counts = new Map();
  for (const track of result.tracks) {
    const { label } = titleChange(saved, track);
    if (!counts.has(label)) counts.set(label, []);
    counts.get(label).push(track);
  }
  const rows = [];
  const groups = [
    ["New label", "new label", "new labels"],
    ["Filename cleanup", "filename cleaned up", "filenames cleaned up"],
    ["Medley expanded", "expanded medley", "expanded medleys"],
    ["Unresolved", "unresolved · keep current label", "unresolved · keep current labels"],
    ["Unchanged", "title kept", "titles kept"],
  ];
  for (const [label, one, many] of groups) {
    const tracks = counts.get(label);
    if (!tracks) continue;
    const first = tracks[0];
    const { before, changed } = titleChange(saved, first);
    const sample = changed ? before + " → " + first.title : before;
    const by = label === "New label" ? titleSources(tracks, data.results.parser) : "";
    const target = { tab: "tracks", track: first.position };
    rows.push(
      link(
        page,
        target,
        tracks.length + " " + (tracks.length === 1 ? one : many) + by,
        "File " + first.position + " · " + sample,
      ),
    );
  }

  return `<h2>Track titles</h2><div class="panel">${rows.join("")}</div>`;
}

function setSummary(page, saved, result, data) {
  const existing = saved.sets;
  const starts = result.sets.filter(
    (s) =>
      s.startTrack > 1 &&
      !existing.some((old) => old.startTrack === s.startTrack && old.label === s.label),
  );
  const current =
    existing.length === 1
      ? "One set in Relisten."
      : "In Relisten · " +
        existing.map((s) => (s.label || "Set") + " at " + s.startTrack).join(", ") +
        ".";
  const summary = current + (starts.length ? " Proposed starts below." : " No new jumps.");
  const sections = starts.map((s) => {
    const file = result.tracks[s.startTrack - 1];
    const source = evidenceName(s.support?.evidence);
    const parser = data.results.parser.sets.some(
      (t) => t.startTrack === s.startTrack && t.label === s.label,
    );
    const by = parser ? "Parser finds this start" : "With Luna";
    const detail = [file.title || saved.titles[s.startTrack - 1], source, by]
      .filter(Boolean)
      .join(" · ");
    return link(
      page,
      { tab: "tracks", track: s.startTrack },
      s.label + " · file " + s.startTrack,
      detail,
    );
  });
  return `<h2>Set starts</h2><p class="guide">${e(summary)}</p>
    ${sections.length ? `<div class="panel">${sections.join("")}</div>` : ""}`;
}

function sourceSummary(page, data, result, details) {
  const additions = [],
    checks = [],
    kept = [];
  for (const [key, label] of Object.entries(fieldNames)) {
    const field = catalogField(data, result, details, key);
    const target = { tab: "info", field: key };
    if (field.add) {
      const reads = (method) => data.readings[method].filter((r) => r.field === key);
      const method = contribution(field.value, reads("parser"), reads("luna"));
      const note = [method, evidenceName(field.proof), field.confirms ? "Matches show" : ""]
        .filter(Boolean)
        .join(" · ");
      const value = field.value.length > 65 ? field.value.slice(0, 62) + "…" : field.value;
      additions.push(
        link(page, target, label + " · " + (field.current || "Empty") + " → " + value, note),
      );
    } else if (field.check) {
      const show = field.place?.show?.value;
      const recording = field.filled ? field.current : field.value;
      const comparison = [
        recording && (field.filled ? "Recording · " : "Candidate · ") + recording,
        show && "Show · " + show,
      ]
        .filter(Boolean)
        .join(" / ");
      checks.push(link(page, target, label + " · keep current value", comparison));
    } else if (field.filled) {
      kept.push(label.toLowerCase());
    }
  }
  return `<h2>Recording details</h2>
    ${
      additions.length
        ? ""
        : '<p class="guide">No changes to venue, location, taper, transfer credit, audio source or lineage.</p>'
    }
    ${additions.length ? `<div class="panel">${additions.join("")}</div>` : ""}
    ${
      checks.length
        ? `<h3>Check the evidence</h3><div class="panel">${checks.join("")}</div>`
        : ""
    }
    ${kept.length ? `<p class="guide">Already filled · ${e(kept.join(", "))}</p>` : ""}
    <p><a href="${href({
      ...page,
      tab: "info",
    })}">Compare all fields, equipment and recording notes</a></p>`;
}

export function changes(page, data) {
  const saved = baseline(data, page);
  if (!saved) return "";
  const result = data.results.combined;
  const details = data.details.combined;
  return `<p class="guide">The new C# parser reads filenames, free text in the archive.org JSON and attached files. Luna reads the same material. Only this recording would change.</p>
    ${sourceSummary(page, data, result, details)}
    ${trackSummary(page, saved, result, data)}
    ${setSummary(page, saved, result, data)}`;
}
