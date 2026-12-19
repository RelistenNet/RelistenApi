import { e, href } from "./scores.js";

export function evidence(source, page, peer) {
  if (!source) return "";
  const from = peer || page.id;
  const doc = source.line > 0;
  const link = href({
    ...page,
    id: from,
    hidden: peer ? null : page.hidden,
    method: peer ? "combined" : page.method,
    tab: doc ? "text" : "input",
    doc: source.source,
    line: source.line,
    track: peer ? null : page.track,
  });
  return `<div class="evidence"><blockquote>${e(source.quote)}</blockquote>
    <a class="sub" href="${link}">${e(source.source)}${
      doc
        ? " · line " + source.line
        : source.source.startsWith("metadata.")
          ? " · archive.org metadata"
          : " · file metadata"
    }</a>
    ${
      peer
        ? `<p class="sub">Other recording · <a href="${href({
            id: peer,
            source: page.source,
          })}">${e(peer)}</a></p>`
        : ""
    }</div>`;
}

export function support(s, p) {
  if (!s) return "";
  const links = (s.otherTracks || []).map(
    (track) =>
      `<a href="${href({ id: s.otherIdentifier, track, source: p.source })}">File ${track}</a>`,
  );
  const related = links.length ? `<div class="line">${links.join("")}</div>` : "";
  return `<p><b>${s.confidence === "Exact" ? "Direct evidence" : "Likely"}</b> · ${e(
    s.reason,
  )}</p>${evidence(s.evidence, p, s.otherIdentifier)}${related}`;
}

export function conflict(c, p) {
  return `<div class="flag"><strong>${
    c.field === "section"
      ? "Proposed jump"
      : c.field === "title"
        ? "Proposed title"
        : "For review"
  }</strong> · ${e(c.proposed)}
    <p>${e(c.reason)}</p>
    ${evidence(c.evidence, p, c.otherIdentifier)}</div>`;
}
