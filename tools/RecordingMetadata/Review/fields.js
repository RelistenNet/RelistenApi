import { e, href } from "./scores.js";
import {
  baseline,
  fieldNames,
  catalogField,
  contribution,
  evidenceName,
  snapshotLabel,
} from "./changes.js";
import { evidence } from "./evidence.js";

const typeNames = {
  AUD: "AUD · Audience",
  SBD: "SBD · Soundboard",
  Matrix: "Matrix",
  FM: "FM · Broadcast",
};

function fieldRow(label, body) {
  return `<div class="reading"><dt>${e(label)}</dt><dd>${
    body || '<span class="sub">None</span>'
  }</dd></div>`;
}

function methodRow(label, key, list) {
  const grouped = new Map();
  for (const { value, evidence, matchesArchive } of list) {
    if (!grouped.has(value)) grouped.set(value, { sources: new Set(), matchesArchive });
    grouped.get(value).sources.add(evidenceName(evidence));
  }
  const entries = [...grouped].map(([value, { sources, matchesArchive }]) => {
    const match =
      matchesArchive == null ? "" : matchesArchive ? " · Matches tag" : " · Differs from tag";
    return `<div>${e(value)}<div class="sub">${e([...sources].join(" + "))}${match}</div></div>`;
  });
  if (label === "Luna" && !entries.length && ["source", "lineage"].includes(key)) {
    return fieldRow(label, '<span class="sub">Not explicitly requested</span>');
  }
  return fieldRow(label, entries.join(""));
}

function fieldEvidence(p, parser, luna, source = []) {
  const quotes = new Map();
  for (const [label, readings] of [
    ["Source tag", source],
    ["Parser", parser],
    ["Luna", luna],
  ]) {
    for (const { evidence: proof } of readings) {
      const id = JSON.stringify(proof);
      if (!quotes.has(id)) quotes.set(id, { proof, by: new Set() });
      quotes.get(id).by.add(label);
    }
  }
  if (!quotes.size) return "";
  const content = [...quotes.values()]
    .map(
      ({ proof, by }) =>
        `<strong class="sub">${[...by].join(" + ")}</strong>${evidence(proof, p)}`,
    )
    .join("");
  return `<details class="more"><summary>Original wording · ${quotes.size}</summary>${content}</details>`;
}

function placeRow(title, entry, raw) {
  if (!entry) return fieldRow(title, e(raw || "Missing"));
  let note = "";
  if (entry.alias) note = "Linked by venue alias “" + entry.alias + "”";
  else if (entry.matches === true) note = "Matches recording evidence";
  else if (entry.matches === false) note = "Different wording or place";
  return fieldRow(title, `${e(entry.value)}<div class="sub">${e(note)}</div>`);
}

export function changeSummary(added = [], confirmed = [], checks = []) {
  const names = (keys) => keys.map((key) => fieldNames[key]).join(", ");
  const lines = [];
  if (added.length) lines.push("Adds " + names(added));
  if (confirmed.length) lines.push("New on recording, matches show · " + names(confirmed));
  if (checks.length) lines.push("Check " + names(checks));
  return lines.join(" · ") || "Venue, location, credits, source and lineage unchanged";
}

function fieldStatus(field, verified) {
  if (!verified) return "Item only";
  if (field.check) return "Review · unchanged";
  if (!field.add) return "Unchanged";
  return field.confirms ? "Matches show" : "Fill gap";
}

function decisionNote(field, differs, catalog) {
  if (field.place && !field.filled && catalog?.perSourceVenues === false) {
    return "Relisten uses the show venue for this artist.";
  }
  if (field.check) return "Keep the catalog value. Resolve the disagreement separately.";
  if (field.confirms) return "The recording gains its own value. The show already has it.";
  if (field.filled && differs) return "The notes differ. Keep the existing recording value.";
  if (field.add) return "Only this recording would change.";
  return "";
}

function fieldCard(page, data, field, readings) {
  const { key, tag, current, filled, place, value, proof, check, add } = field;
  const parser = readings.parser.filter((r) => r.field === key);
  const luna = readings.luna.filter((r) => r.field === key);
  const hasCatalog = Boolean(baseline(data, page));
  const known = current || (filled ? "Already filled" : "Empty");
  const proposed = add ? value : known;
  const method = contribution(value, parser, luna);
  const tagKey = field.tagKey;
  const input = evidenceName(proof) || (tag && "archive.org tag");
  const summary = hasCatalog ? (add ? known + " → " + value : known) : value || "Unresolved";
  const status = fieldStatus(field, hasCatalog);
  const source =
    add && hasCatalog
      ? [input, method].filter(Boolean).join(" · ")
      : tag
        ? "archive.org · metadata." + tagKey
        : "";
  const now = fieldRow("Recording", e(known));
  const levels = place
    ? placeRow("Show", place.show, data.catalog?.show?.[key]) +
      placeRow("Normalized", place.normalized)
    : "";
  const decision = fieldRow("After", e(proposed));
  const differs = [...parser, ...luna].some((r) => r.matchesArchive === false);
  const note = decisionNote(field, differs, data.catalog);
  const cite =
    proof &&
    ![...parser, ...luna].some(
      (r) => r.evidence.source === proof.source && r.evidence.line === proof.line,
    );
  return `<details class="panel comparison" id="detail-${key}"${
    page.field === key ? " open" : ""
  }>
    <summary><span class="line between"><strong>${fieldNames[key]}</strong>
    <span class="verdict${check ? " different" : ""}">${status}</span></span>
    <span class="result-value">${e(summary)}</span>
    <span class="sub">${e(source)}</span></summary>
    ${
      hasCatalog
        ? `<h4>${e(snapshotLabel(data.catalog))}</h4>
      <dl>${now}${levels}${decision}</dl><p class="sub">${e(note)}</p>`
        : ""
    }
    <h4>What archive.org supplies</h4>
    <dl>${fieldRow(
      "JSON tag",
      e(tag || "Missing") + `<div class="sub">metadata.${tagKey}</div>`,
    )}</dl>
    <h4>What the extraction finds</h4>
    <p class="sub">The new C# parser and Luna can read the same text. Neither supplies the stored tag.</p>
    <dl>${methodRow("C# parser", key, parser)}${methodRow("Luna", key, luna)}
      ${fieldRow("Extracted", e(value))}</dl>
    ${cite ? evidence(proof, page) : ""}
    ${fieldEvidence(page, parser, luna)}
  </details>`;
}

export function compareFields(page, data, result) {
  const readings = page.hidden ? data.maskedReadings : data.readings;
  const all = page.hidden ? data.maskedDetails : data.details;
  const review = all?.[page.method] || all?.combined;
  if (!readings || !review) return "";

  const verified = baseline(data, page);
  const newFields = [],
    knownShow = [],
    held = [],
    existing = [];
  for (const key of Object.keys(fieldNames)) {
    const field = catalogField(data, result, review, key);
    let section = existing;
    if (verified && field.check) section = held;
    else if (verified && field.add) section = field.confirms ? knownShow : newFields;
    section.push(fieldCard(page, data, field, readings));
  }
  const section = (title, items) =>
    items.length
      ? `<h3 class="detail-heading">${title}</h3><div class="comparisons">${items.join("")}</div>`
      : "";
  return `<h2>Recording fields</h2>
    <p class="guide">${
      verified
        ? "Open a field to see the saved value, the archive.org tag and the readings from the notes. The show stays unchanged."
        : "This view compares the archive.org tags with the extraction only."
    }</p>
    ${section("Fill on this recording", newFields)}
    ${section("Fill on this recording · already known for the show", knownShow)}
    ${section("Review before changing", held)}
    ${section(verified ? "Keep as is" : "Item values", existing)}`;
}

// A source tag is a free-text signal chain. The catalog's soundboard flag
// is a separate, much narrower fact than a structured recording type.
function soundboardFlag(soundboard) {
  if (soundboard == null) return "";
  const flag = soundboard ? "Marked soundboard" : "No soundboard flag";
  return `<h4>Relisten catalog</h4><dl>${fieldRow("Recording", flag)}</dl>
    <p class="sub">The archive.org importer looks for “sbd” in the identifier, title, source or lineage. No flag leaves the recording type open.</p>`;
}

export function audioFields(p, data, result) {
  const readings = p.hidden ? data.maskedReadings : data.readings;
  if (!readings) return "";
  const { recording } = result;
  const flag = baseline(data, p) ? data.catalog.soundboard : null;
  const labels = {
    kind: "Recording type",
    mix: "Mix",
    patch: "Patch",
    defect: "Recording issue",
    equipment: "Equipment",
    position: "Microphone position",
    mastering: "Mastered by",
    matrixBy: "Matrix by",
  };
  const cards = [];
  for (const [key, label] of Object.entries(labels)) {
    const parser = readings.parser.filter((r) => r.field === key);
    const luna = readings.luna.filter((r) => r.field === key);
    const values = [
      recording[key],
      ...recording.credits.filter((c) => c.role === key).map((c) => c.name),
      ...recording.issues.filter((c) => c.kind === key).map((c) => c.description),
    ].filter(Boolean);
    const isType = key === "kind";
    if (!isType && !values.length && !parser.length && !luna.length) continue;

    const source = isType && readings.sourceKind;
    const tag = data.archive.metadata.source;
    const type = recording.kind;
    const disputed = result.review.some((c) => c.field === key);
    const differs = isType && flag && (type === "AUD" || type === "FM");
    const contributors = values.map((v) => contribution(v, parser, luna));
    let status = [...new Set(contributors.filter(Boolean))].join(" · ");
    if (source && source === type) status = "From source tag";
    if (!values.length) status = disputed ? "Conflicting evidence" : "Unresolved";
    else if (differs) status = "Check soundboard flag";
    else if (isType && flag && type === "SBD") status = "Matches flag";
    else if (isType && type === "Matrix") status = "Identifies a mix";

    const output = values.map((v) => e(isType ? typeNames[v] || v : v)).join("<br>");
    const shared = source
      ? [{ evidence: { source: "metadata.source", line: 0, quote: String(tag) } }]
      : [];
    const first = isType
      ? fieldRow("Source tag", e(tag)) + fieldRow("Tag implies", e(source || ""))
      : "";
    cards.push(`<details class="panel comparison" id="detail-${key}"${
      p.field === key ? " open" : ""
    }>
      <summary><span class="line between"><strong>${label}</strong>
      <span class="verdict${differs || disputed ? " different" : ""}">${e(status)}</span></span>
      <span class="result-value">${output || "Unresolved"}</span></summary>
      <h4>Where this comes from</h4><dl>${first}
      ${methodRow("C# parser", key, parser)}${methodRow("Luna", key, luna)}
      ${fieldRow("Extracted", output)}</dl>
      ${isType ? soundboardFlag(flag) : ""}
      ${fieldEvidence(p, parser, luna, shared)}
    </details>`);
  }
  return `<h2>New breakdown of the recording notes</h2>
    <p class="guide">These are additional structured details. They can repeat information already in the source or lineage. The existing soundboard flag stays as it is.</p>
    <div class="comparisons">${cards.join("")}</div>`;
}
