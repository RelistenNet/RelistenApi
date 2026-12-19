export const number = (n) => n.toLocaleString("en-US");
export const e = (value) =>
  String(value ?? "").replace(
    /[&<>"']/g,
    (c) =>
      ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[
        c
      ],
  );
export function href(p) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(p))
    if (key !== "sample" && key !== "note" && value != null && value !== "")
      query.set(key, value);
  return "#" + query.toString();
}
export async function loadJson(path) {
  const response = await fetch(path);
  if (!response.ok)
    throw Error(
      "The review data could not be loaded (" + response.status + ").",
    );
  return response.json();
}
export const methods = {
  parser: "Parser",
  luna: "Luna",
  combined: "Combined",
  enriched: "+ Other tapes",
};
export const outcomeNames = {
  matched: "Matched",
  leadIn: "Across a break or intro",
  different: "Disagreement",
  spelling: "Possible spelling",
  missing: "Missing",
  extra: "Extra",
  excluded: "Excluded",
  unreviewed: "Unscored",
  unnamed: "Unnamed",
  held: "Held back",
  gained: "New match",
  lost: "Lost match",
};
export const isHidden = (key) => ["hidden", "interlude"].includes(key);
export function choices(page, key, labels, style = "") {
  return `<nav aria-label="${e(key)}" class="choices ${style}">${Object.entries(
    labels,
  )
    .map(
      ([value, label]) =>
        `<a href="${href({ ...page, [key]: value })}" ${page[key] === value ? 'aria-current="page"' : ""}>${e(label)}</a>`,
    )
    .join("")}</nav>`;
}

const tests = {
  title: [
    "Missing titles",
    "file labels",
    "Only files with a reference name count. Extra proposals on other files are unscored.",
  ],
  abstain: [
    "Unknown tracks",
    "files without usable names",
    "The original item gives no reliable name. A match means leaving the file unnamed. Names from another recording appear under Unscored because the answer key covers only this tape.",
  ],
  start: [
    "Set starts",
    "later jumps",
    "A match lands on the exact file after file 1. Intro means only crowd, tuning or a break separates the two jumps. Other misplaced jumps can leave one reference missing and add one extra.",
  ],
  hidden: [
    "Hidden titles",
    "file labels",
    "We hid the file titles and replaced filenames with track codes. A match recovers the original song or its catalog identity. A tag can itself be wrong.",
  ],
  opener: [
    "Phish.in",
    "set openings",
    "First song after a later jump on each archive.org transfer, compared with the same section on Phish.in. A tape can omit a set. Native divisions were never an input.",
  ],
  interlude: [
    "Interludes",
    "non-song labels",
    "These hidden tags had no song parts after normalization. Crowd, tuning and other breaks are checked separately.",
  ],
  taper: [
    "Tapers",
    "recording credits",
    "Only recordings with a known taper and no archive.org taper tag. A match finds the credited name after folding punctuation and case. Additional names are unscored.",
  ],
  venue: [
    "Venues",
    "site names",
    "Uses the shared venue name comparison. Existing names are retained, so a difference may be an existing tag.",
  ],
  location: [
    "Locations",
    "localities",
    "Matches use the city and region parsed by the shared venue normalizer.",
  ],
};

const memo = new Map();
async function checks(path) {
  if (!memo.has(path)) memo.set(path, await loadJson(path + "checks.json"));
  return memo.get(path);
}
let back;
export function rememberResults() {
  return back;
}

const groupName = (r) => r.sample?.split(" · ")[0] || "";
function options(k, choices, selected) {
  return `<select id="${k}">${Object.entries(choices)
    .map(
      ([value, label]) =>
        `<option value="${e(value)}" ${selected === value ? "selected" : ""}>${e(label)}</option>`,
    )
    .join("")}</select>`;
}

function inGroup(check, kind) {
  if (kind === "blank")
    return check.expected ? !check.filename : check.action === "FillGap";
  if (kind === "filename") return check.filename;
  return true;
}

function paired(rows, useText, without, feature, kind) {
  const scores = {};
  for (const method of Object.keys(methods)) {
    const cells = [];
    for (const row of rows) {
      const before = without?.[row.identifier]?.[method];
      for (const check of useText[row.identifier][method]) {
        if (check.feature !== feature || !inGroup(check, kind)) continue;
        const prior = before?.find(
          (c) =>
            c.feature === feature &&
            c.expected === check.expected &&
            (feature === "opener" || c.position === check.position),
        );
        cells.push({ ...check, row, prior });
      }
    }
    scores[method] = cells;
  }
  return scores;
}

function category(c, k) {
  if (k === "held") return !!c.withheldReason;
  if (k === "gained")
    return (
      c.expected &&
      c.outcome === "matched" &&
      c.prior &&
      c.prior.outcome !== "matched"
    );
  if (k === "lost")
    return (
      c.expected && c.outcome !== "matched" && c.prior?.outcome === "matched"
    );
  return c.outcome === k;
}

function table(scores, p, withText) {
  const keys = [
    "matched",
    "leadIn",
    "different",
    "spelling",
    "missing",
    "unnamed",
    "extra",
  ].filter(
    (k) =>
      k === "matched" ||
      Object.values(scores).some((a) => a.some((c) => c.outcome === k)),
  );
  const columns = {
    matched: "Match",
    leadIn: "Intro",
    different: "Diff.",
    spelling: "Typo?",
    missing: "Miss",
    unnamed: "Blank",
    extra: "Extra",
  };
  const nlink = (m, k) => {
    const count = scores[m].filter((c) => category(c, k)).length;
    return count
      ? `<a aria-label="${methods[m]} · ${outcomeNames[k]} · ${count}" href="${href({ ...p, method: m, case: k })}">${number(count)}</a>`
      : "0";
  };
  const grid = (
    cols,
    labels,
  ) => `<table class="metrics"><thead><tr><th scope="col">Method</th>
    ${cols.map((k) => `<th scope="col">${labels[k]}</th>`).join("")}</tr></thead><tbody>
    ${Object.keys(methods)
      .map(
        (m) => `<tr class="${m === "combined" ? "emphasis" : ""}">
      <th scope="row">${methods[m]}</th>${cols.map((k) => `<td>${nlink(m, k)}</td>`).join("")}</tr>`,
      )
      .join("")}</tbody></table>`;
  const active = scores.combined;
  const count = active.filter((c) => c.expected).length;
  const headline = count
    ? `<strong>${number(active.filter((c) => c.outcome === "matched").length)} of ${number(count)} matched</strong> in the combined result.`
    : p.feature === "start"
      ? keys.includes("extra")
        ? "Each listed jump is unexpected."
        : "No unexpected jumps."
      : "No reference positions in this group.";
  const secondary = ["held", "unreviewed", "excluded"].filter((k) =>
    Object.values(scores).some((a) => a.some((c) => category(c, k))),
  );
  return `<div class="panel">${grid(keys, columns)}
    <div class="stripe">${headline} Tap any underlined count to see the files.</div></div>
    <p class="guide">Combined uses the parser and Luna on one item. + Other tapes can fill gaps from another recording of that show.</p>
    <p class="guide">${e(tests[p.feature][2])}</p>
    ${keys.includes("different") ? '<p class="guide"><b>Diff.</b> means the reference and output disagree. Either can be wrong. Check the file and the quoted line before deciding.</p>' : ""}
    ${keys.includes("spelling") ? '<p class="guide"><b>Typo?</b> flags a close catalog spelling or different song breaks in the same words.</p>' : ""}
    ${
      withText
        ? `<h2>What the text files changed</h2>
      <p class="guide">Same recordings and references. A gain means the JSON-only result missed a name or jump that matches with text. A loss goes the other way.</p>
      <div class="panel">${grid(["gained", "lost"], { gained: "Gained", lost: "Lost" })}</div>`
        : ""
    }
    ${
      secondary.length
        ? `<h2>What still needs a look</h2>
      ${secondary.includes("held") ? '<p class="guide">Held back means Luna proposed the reference name or jump position and this method chose something else. These files also appear in the table above.</p>' : ""}
      ${secondary.includes("excluded") ? `<p class="guide">${p.feature === "opener" ? "The excluded openings belong to compilations or tapes with an uncertain performance date." : "Excluded files had no reliable original title to hide."} They are outside the score.</p>` : ""}
      ${secondary.includes("unreviewed") ? '<p class="guide">Unscored proposals have no reference. They are outside the match count. Tap a number to inspect them.</p>' : ""}
      <div class="panel">${grid(secondary, outcomeNames)}</div>`
        : ""
    }
    <details class="more"><summary>How to compare the methods</summary>
      <p><strong>Parser</strong> uses only the C# rules. <strong>Luna</strong> uses the model’s proposals with the same file order, normalization and evidence checks. <strong>Combined</strong> uses both on one archive.org item.</p>
      <p><strong>+ Other tapes</strong> keeps that item intact and compares it to other archive.org recordings of the show. If there are none it returns the same result.</p>
    </details>`;
}

function cases(scores, p) {
  const cells = scores[p.method].filter((c) => category(c, p.case));
  const start = Math.max(
    0,
    Math.min(Math.max(0, cells.length - 1), Math.trunc(Number(p.offset)) || 0),
  );
  const link = (offset) => href({ ...p, offset });
  const page = href({ ...p, offset: null, method: null, case: null });
  if (!cells.length)
    return `<a href="${page}">Back to the comparison</a><p>No examples for this selection.</p>`;
  return `<a class="sub" href="${page}">‹ Back to the comparison</a>
    <h1>${outcomeNames[p.case]} · ${number(cells.length)}</h1>
    <p>${e(tests[p.feature][0])} · ${e(methods[p.method])} · ${p.source === "meta" ? "JSON only" : "JSON + text"}</p>
    <p class="guide">${p.case === "different" ? "A different answer can be a missing alias, a bad reference or a misplaced song. Open a file to check." : tests[p.feature][2]}</p>
    <div class="panel rows">${cells
      .slice(start, start + 40)
      .map((c) => {
        const row = c.row;
        const dest = href({
          id: row.identifier,
          method: p.method,
          track: c.position,
          source: p.source,
          hidden: isHidden(p.feature) ? 1 : null,
          tab: ["location", "venue", "taper"].includes(p.feature)
            ? "info"
            : null,
        });
        return `<a href="${dest}"><div class="line between"><b>${e(row.artist)} · ${e(row.date)}</b>
        ${c.position ? `<span class="n">File ${c.position}</span>` : ""}</div>
        <p>${c.originalTitle != null ? `archive.org · ${e(c.originalTitle || "Blank")}<br>` : ""}${c.expected ? `Reference · ${e(c.expected)}<br>` : ""}${c.prior && ["gained", "lost"].includes(p.case) ? `JSON only · ${e(c.prior.actual || "No match")}<br>` : ""}
        <strong>${c.action === "FillGap" ? "Proposed title" : c.action === "ReadFilename" ? "From filename" : "Output"} · ${e(c.actual || (p.feature === "start" ? "No jump" : "Unassigned"))}</strong></p>
        ${c.withheldReason ? `<p>Luna proposed “${e(c.matchingProposal)}”. ${e(c.withheldReason)}</p>` : ""}
        <div class="mono">${e(row.identifier)}</div></a>`;
      })
      .join("")}</div>
    <div class="line between">${start ? `<a class="button" href="${link(start - 40)}">Previous</a>` : ""}
      <span class="sub">${start + 1}–${Math.min(start + 40, cells.length)} of ${number(cells.length)}</span>
      ${start + 40 < cells.length ? `<a class="button" href="${link(start + 40)}">Next</a>` : ""}</div>`;
}

export async function resultPage(catalog, page) {
  const all = await checks("");
  const without = catalog.paired ? await checks("metadata/") : null;
  const testable = catalog.recordings.filter(
    (r) => all[r.identifier] && (!without || without[r.identifier]),
  );
  const sampleNames = [...new Set(testable.map(groupName))].sort();
  const groups = catalog.study?.groups || {};
  const samples = Object.fromEntries(
    sampleNames.map((k) => [k, Object.hasOwn(groups, k) ? groups[k][0] : k]),
  );
  const group = sampleNames.includes(page.group)
    ? page.group
    : sampleNames.includes(catalog.study?.group)
      ? catalog.study.group
      : sampleNames[0];
  const selected = testable.filter((r) => groupName(r) === group);
  // A complete reference can assert that a recording has no jumps.
  // One method can invent a jump even when every other method is quiet.
  const features = new Set();
  for (const row of selected) {
    if (row.completeSets) features.add("start");
    for (const run of [all, without]) {
      for (const method of Object.values(run?.[row.identifier] || {})) {
        for (const check of method) features.add(check.feature);
      }
    }
  }
  const supported = Object.fromEntries(
    Object.entries(tests)
      .filter(([key]) => features.has(key))
      .map(([k, v]) => [k, v[0]]),
  );
  const feature = Object.hasOwn(supported, page.feature)
    ? page.feature
    : Object.keys(supported)[0];
  const source =
    catalog.metadataOnly || (without && page.source === "meta")
      ? "meta"
      : "full";
  const separate =
    feature === "title" &&
    selected.some((r) => all[r.identifier].combined.some((c) => c.filename));
  const hasBlanks =
    separate &&
    selected.some((r) =>
      all[r.identifier].combined.some(
        (c) => c.feature === feature && c.expected && !c.filename,
      ),
    );
  const kind =
    separate && ["blank", "filename", "all"].includes(page.kind)
      ? page.kind
      : hasBlanks
        ? "blank"
        : "all";
  const p = { page: "results", group, feature, source, kind };
  // A failed masked call still has usable results for the real recording.
  // Check both halves before counting that tape in the hidden-title trial.
  const matchedRows =
    without && isHidden(feature)
      ? selected.filter((r) => {
          const available = (run) =>
            run[r.identifier].combined.some((c) => isHidden(c.feature));
          return available(all) === available(without);
        })
      : selected;
  const scores = paired(
    matchedRows,
    source === "full" ? all : without || all,
    source === "full" ? without : null,
    feature,
    kind,
  );
  const rows = new Set(
    scores.combined.filter((c) => c.expected).map((c) => c.row.identifier),
  );
  const count = scores.combined.filter((c) => c.expected).length;
  const noJumps =
    feature === "start"
      ? matchedRows.filter((r) => r.completeSets && !rows.has(r.identifier))
          .length
      : 0;
  const isList =
    !!feature &&
    Object.hasOwn(methods, page.method) &&
    Object.hasOwn(outcomeNames, page.case);
  const errors = [
    ...catalog.failures.map(
      (message) => (catalog.paired ? "JSON + text · " : "") + message,
    ),
    ...(catalog.metadataFailures || []).map(
      (message) => "JSON only · " + message,
    ),
  ];
  const incomplete = without
    ? Object.keys(all).filter((k) => !without[k]).length +
      Object.keys(without).filter((k) => !all[k]).length
    : 0;
  const unpaired = selected.length - matchedRows.length;
  back = href({ ...page, ...p });
  document.title = "Results · Relisten";
  return (main) => {
    if (isList) {
      main.innerHTML = cases(scores, { ...page, ...p });
      return;
    }
    const notice =
      errors.length || incomplete || unpaired
        ? `<details class="notice"><summary>${errors.length} failed requests · ${incomplete} recordings missing from paired scores</summary>
      ${unpaired ? `<p>Excluded ${unpaired} incomplete hidden-title comparisons from this sample.</p>` : ""}
      ${errors.map((message) => `<p>${e(message)}</p>`).join("")}</details>`
        : "";
    if (!feature) {
      main.innerHTML = `<h1>No reference checks</h1><p>Find recordings by name to review their results.</p>${notice}`;
      return;
    }
    main.innerHTML = `<h1>What did we recover?</h1>${notice}
      <div class="options"><label>Sample${options("group", samples, group)}</label>
      <label>Compare${options("feature", supported, feature)}</label></div>
      <p class="guide">${e(groups[group]?.[1] || "")}</p>
      ${separate ? choices(p, "kind", { all: "All labels", blank: "No name in file", filename: "Named file" }) : ""}
      ${separate && kind !== "all" ? `<p class="guide">${kind === "blank" ? "The filename had no usable song name." : "The filename already contained a name or abbreviation. These include punctuation cleanups."}</p>` : ""}
      ${without ? choices(p, "source", { meta: "JSON only", full: "JSON + text" }) : ""}
      <h2>${number(count)} ${tests[feature][1]} on ${number(rows.size + noJumps)} recordings</h2>
      ${noJumps ? `<p class="guide">Includes ${number(noJumps)} where we expect no jump. A proposed jump there counts as extra.</p>` : ""}
      ${table(scores, p, without && source === "full")}`;
    for (const key of ["group", "feature"])
      document.getElementById(key).onchange = (ev) =>
        (location.hash = href({ ...p, [key]: ev.target.value }));
  };
}
