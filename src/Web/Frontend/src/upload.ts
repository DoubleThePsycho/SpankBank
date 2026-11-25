// /posts/upload: add posts that are not on the site. Each file is staged on the server as soon as it is chosen (raw body, name in
// X-File-Name; the answer says whether the same file is already a post), the rows are filled in, and one call queues them all.
// The idea follows e621ng's uploader (drop zone, previews, a parent post field); the code is ours.
import Autocomplete from "@/components/autocomplete";

const EXTENSIONS = new Set(["jpg", "jpeg", "png", "gif", "webp", "webm", "mp4", "swf"]);
const PARALLEL = 2;
const PROPOSE_MAX_DISTANCE = 6;   // a match this close (of 64 bits) can be proposed...
const PROPOSE_GAP = 3;            // ...when no other post is within this many bits of it
const COMMIT_CHUNK = 100;
const POLL_CHUNK = 200;

interface Duplicate { id: number; local: boolean; extra?: boolean; url: string; posts?: number[]; }
interface Similar { id: number; distance: number; similarity: number; width: number | null; height: number | null; size: number | null; preview: string; }
interface ParentInfo { id: number; tags: string; rating: number; source: string | null; width: number | null; height: number | null; local: boolean; preview: string | null; }

type Group = "bigger" | "equal" | "smaller" | "other" | "known";

/** What a gallery-dl sidecar (name.ext.json) says about its file. */
interface Meta { source?: string; title?: string; author?: string; tags: string[]; }

interface Row {
  meta?: Meta;
  proposed: boolean;    // a post was proposed from the picture hash: nothing is added until the user approves it
  file?: File;          // a file chosen on this computer
  url?: string;         // or a link the server fetches
  name: string;
  size: number;
  el: HTMLElement;
  objectUrl: string | null;
  token?: string;
  duplicate?: Duplicate;
  failed?: string;      // staging or queueing failed; the file cannot be added as it is
  staging: boolean;
  queueId?: number;
  postId?: number;
  parent?: ParentInfo;
  related: ParentInfo[];
  seq: number;          // the order the files were added in: rows keep it inside their group
  group?: Group;
  shown?: Similar;      // the post whose card sits next to the upload (a proposal)
  similarKey?: string;  // what the Similar list was last drawn for
  relatedSeq: number;   // the latest lookup wins
  targets: ParentInfo[];
  targetsSeq: number;
  targetsProblem: boolean;  // a post id is not usable (unknown, or not downloaded)
  similar?: Similar[];      // downloaded posts that look like this file
  indexed?: boolean;        // the picture index had something to compare with
  attachedTo?: number[];
  dims?: { width: number; height: number };
  tagsEdited: boolean;
  ratingEdited: boolean;
  sourceEdited: boolean;
  relatedEdited: boolean;
  targetsEdited: boolean;
  labelEdited: boolean;
}

const root = document.querySelector<HTMLElement>("[data-upload-app]");
if (root) init(root);

function init (root: HTMLElement) {
  const input = root.querySelector<HTMLInputElement>("#upload-files")!;
  const drop = root.querySelector<HTMLElement>("#upload-drop")!;
  // Rows sit in groups by how the upload compares with the post it is for; rows without a post (or without a comparison) stay in "other".
  const GROUPS: Group[] = ["bigger", "equal", "smaller", "other", "known"];
  const groupEls = Object.fromEntries(GROUPS.map((g) => [g, root.querySelector<HTMLElement>(`[data-group="${g}"]`)!])) as Record<Group, HTMLElement>;
  const containers = Object.fromEntries(GROUPS.map((g) => [g, q(groupEls[g], ".upload-rows")])) as Record<Group, HTMLElement>;
  const rowsEl = containers.other;
  const submit = root.querySelector<HTMLButtonElement>("#upload-submit")!;
  const summary = root.querySelector<HTMLElement>("#upload-summary")!;
  const batchTags = root.querySelector<HTMLTextAreaElement>("#upload-tags")!;
  const batchSource = root.querySelector<HTMLInputElement>("#upload-source")!;
  const batchRelated = root.querySelector<HTMLInputElement>("#upload-related")!;
  const batchTargets = root.querySelector<HTMLInputElement>("#upload-targets")!;
  const batchLabel = root.querySelector<HTMLInputElement>("#upload-label")!;
  const template = document.getElementById("upload-row-template") as HTMLTemplateElement;
  const folderInput = root.querySelector<HTMLInputElement>("#upload-folder")!;
  const folderButton = root.querySelector<HTMLButtonElement>("#upload-folder-button")!;
  const toolbar = root.querySelector<HTMLElement>("#upload-toolbar")!;
  const approveAll = root.querySelector<HTMLButtonElement>("#upload-approve-all")!;
  const bulkHint = root.querySelector<HTMLElement>("#upload-bulk-hint")!;

  const rows: Row[] = [];
  let rowCounter = 0;
  const waiting: Row[] = [];
  let running = 0;
  let polling = false;

  const batchRating = () => Number(root.querySelector<HTMLInputElement>("input[name=upload-rating]:checked")?.value ?? 0);
  const mode = (): "attach" | "post" => (root.dataset.mode === "post" ? "post" : "attach");
  const words = (text: string) => text.toLowerCase().split(/\s+/).filter(Boolean);

  // ------------------------------------------------------------------ choosing files

  input.addEventListener("change", () => { void add(Array.from(input.files ?? [])); input.value = ""; });
  folderInput.addEventListener("change", () => { void add(Array.from(folderInput.files ?? [])); folderInput.value = ""; });
  folderButton.addEventListener("click", (event) => { event.preventDefault(); folderInput.click(); });
  // The gallery-dl command is there to be selected and copied: a click on it must not open the file chooser.
  drop.addEventListener("click", (event) => { if ((event.target as Element).closest(".upload-command")) event.preventDefault(); });
  drop.addEventListener("dragover", (event) => { event.preventDefault(); drop.dataset.dragging = "true"; });
  drop.addEventListener("dragleave", () => { delete drop.dataset.dragging; });
  drop.addEventListener("drop", (event) => {
    event.preventDefault();
    delete drop.dataset.dragging;
    // The entries have to be taken while the event is still being handled; folders are read afterwards.
    const entries = Array.from(event.dataTransfer?.items ?? []).map((item) => item.webkitGetAsEntry?.() ?? null);
    const plain = Array.from(event.dataTransfer?.files ?? []);
    if (entries.some((entry) => entry?.isDirectory)) void readEntries(entries).then(add);
    else void add(plain);
  });

  /** Every file below the dropped files and folders. */
  async function readEntries (entries: (FileSystemEntry | null)[]): Promise<File[]> {
    const files: File[] = [];
    const walk = async (entry: FileSystemEntry): Promise<void> => {
      if (entry.isFile) {
        files.push(await new Promise<File>((resolve, reject) => (entry as FileSystemFileEntry).file(resolve, reject)));
      } else if (entry.isDirectory) {
        const reader = (entry as FileSystemDirectoryEntry).createReader();
        for (;;) { // readEntries hands out at most about a hundred at a time
          const batch = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));
          if (batch.length === 0) break;
          for (const child of batch) await walk(child);
        }
      }
    };
    for (const entry of entries) if (entry) await walk(entry);
    return files;
  }

  /** The facts a gallery-dl sidecar holds, or nothing when it is not one. */
  function parseSidecar (text: string): Meta | undefined {
    try {
      const json = JSON.parse(text) as Record<string, unknown>;
      if (!json || typeof json !== "object") return undefined;
      const str = (key: string) => (typeof json[key] === "string" && (json[key] as string).trim() ? (json[key] as string).trim() : undefined);
      let source: string | undefined;
      if (json.category === "subscribestar" && json.post_id) source = `https://subscribestar.art/posts/${json.post_id}`;
      else source = [str("source"), str("url")].find((value) => value && /^https?:\/\//i.test(value));
      const tags = Array.isArray(json.tags) ? json.tags.filter((t): t is string => typeof t === "string").map(tagName).filter(Boolean) : [];
      return { source, title: str("title") ?? str("filename"), author: str("author_nick") ?? str("author_name"), tags };
    } catch {
      return undefined;
    }
  }

  /** Files and their sidecars: a ".json" named like a picture plus ".json" belongs to that picture, everything else is a file to add. */
  async function add (chosen: File[]) {
    const sidecars = new Map<string, File>();
    const files: File[] = [];
    for (const file of chosen) {
      if (/\.json$/i.test(file.name)) sidecars.set(file.name.slice(0, -5), file);
      else files.push(file);
    }
    // With sidecars (an export folder) the rest of the folder is not an error: other files are skipped, not listed.
    const folder = sidecars.size > 0 || chosen.some((f) => f.webkitRelativePath);
    let skipped = 0;
    const accepted: { file: File; meta?: Meta }[] = [];
    for (const file of files) {
      const ext = file.name.split(".").pop()?.toLowerCase() ?? "";
      if (folder && !EXTENSIONS.has(ext)) { skipped++; continue; }
      const sidecar = sidecars.get(file.name);
      accepted.push({ file, meta: sidecar ? parseSidecar(await sidecar.text()) : undefined });
    }
    // A folder comes in no particular order: by name, with numbers as numbers (page 2 before page 10).
    accepted.sort((a, b) => a.file.name.localeCompare(b.file.name, undefined, { numeric: true }));
    if (accepted.length > 0 || skipped > 0) summary.textContent = skipped > 0 ? `${skipped} other file${skipped === 1 ? "" : "s"} in the folder skipped.` : "";
    addRows(accepted);
  }

  function addRows (items: { file: File; meta?: Meta }[]) {
    for (const { file, meta } of items) {
      const ext = file.name.split(".").pop()?.toLowerCase() ?? "";
      const row = makeRow({ name: file.name, size: file.size, file, meta });
      rows.push(row);
      rowsEl.append(row.el);
      if (!EXTENSIONS.has(ext)) {
        row.failed = "Not a file type this site hosts (jpg, png, gif, webp, webm, mp4, swf).";
        paint(row);
        continue;
      }
      row.staging = true;
      waiting.push(row);
      paint(row);
    }
    Autocomplete.initialize_autocomplete("tag-edit");
    pump();
    refresh();
  }

  // ------------------------------------------------------------------ pasted links

  const links = root.querySelector<HTMLTextAreaElement>("#upload-links")!;
  const linksButton = root.querySelector<HTMLButtonElement>("#upload-links-add")!;

  function addLinks () {
    const text = links.value;
    const urls = [...new Set(text.split(/\s+/).filter((t) => /^https?:\/\//i.test(t)))];
    if (urls.length === 0) {
      if (text.trim()) summary.textContent = "A link starts with http:// or https://.";
      return;
    }
    links.value = "";
    summary.textContent = "";
    for (const url of urls) {
      const row = makeRow({ name: decodeURIComponentSafe(url.split("?")[0].split("/").pop() || url), size: 0, url });
      rows.push(row);
      rowsEl.append(row.el);
      row.staging = true;
      waiting.push(row);
      paint(row);
    }
    Autocomplete.initialize_autocomplete("tag-edit");
    pump();
    refresh();
  }

  linksButton.addEventListener("click", addLinks);
  links.addEventListener("paste", () => window.setTimeout(addLinks, 0));
  links.addEventListener("keydown", (event) => { if (event.key === "Enter" && !event.shiftKey) { event.preventDefault(); addLinks(); } });

  // ------------------------------------------------------------------ the mode (sidebar)

  function setMode (value: "attach" | "post", push: boolean) {
    root.dataset.mode = value;
    root.querySelectorAll<HTMLAnchorElement>(".side-nav-list a[data-mode]").forEach((link) => {
      if (link.dataset.mode === value) link.setAttribute("aria-current", "true"); else link.removeAttribute("aria-current");
    });
    const select = root.querySelector<HTMLSelectElement>(".side-nav-select select");
    if (select) select.value = value;
    if (push) {
      const url = new URL(window.location.href);
      if (value === "attach") url.searchParams.delete("mode"); else url.searchParams.set("mode", value);
      window.history.pushState({}, "", url);
    }
    rows.forEach(propose);
    rows.forEach(paint);
    refresh();
  }

  root.querySelectorAll<HTMLAnchorElement>(".side-nav-list a[data-mode]").forEach((link) =>
    link.addEventListener("click", (event) => { event.preventDefault(); setMode(link.dataset.mode === "post" ? "post" : "attach", true); }));
  root.querySelector<HTMLSelectElement>(".side-nav-select select")?.addEventListener("change", (event) =>
    setMode((event.target as HTMLSelectElement).value === "post" ? "post" : "attach", true));
  window.addEventListener("popstate", () => setMode(new URLSearchParams(window.location.search).get("mode") === "post" ? "post" : "attach", false));

  function makeRow (source: { name: string; size: number; file?: File; url?: string; meta?: Meta }): Row {
    const { name, size, file } = source;
    const el = (template.content.firstElementChild as HTMLElement).cloneNode(true) as HTMLElement;
    const row: Row = { meta: source.meta, proposed: false, seq: ++rowCounter, file, url: source.url, name, size, el, objectUrl: null, staging: false, related: [], relatedSeq: 0, targets: [], targetsSeq: 0, targetsProblem: false, tagsEdited: false, ratingEdited: false, sourceEdited: false, relatedEdited: false, targetsEdited: false, labelEdited: false };
    el.dataset.seq = String(row.seq);
    q(el, ".upload-name").textContent = name;
    paintMeta(row);
    showOrigin(el, source.meta);

    const thumb = q(el, ".upload-thumb");
    if (!file) {
      thumb.textContent = "…"; // shown from the server's copy once it has fetched the link
    } else if (/^image\//.test(file.type) && file.type !== "image/svg+xml") {
      row.objectUrl = URL.createObjectURL(file);
      const img = document.createElement("img");
      img.alt = "";
      img.loading = "lazy"; // a folder can hold a thousand pictures: only the ones near the screen are decoded
      img.decoding = "async";
      img.src = row.objectUrl;
      img.addEventListener("load", () => { row.dims = { width: img.naturalWidth, height: img.naturalHeight }; paintRes(row); showParent(row); void lookUpTargets(row); });
      thumb.append(img);
    } else if (/^video\//.test(file.type)) {
      row.objectUrl = URL.createObjectURL(file);
      const video = document.createElement("video");
      video.src = row.objectUrl;
      video.muted = true;
      video.preload = "metadata";
      thumb.append(video);
    } else {
      thumb.textContent = file.name.split(".").pop()?.toUpperCase() ?? "";
    }

    q<HTMLButtonElement>(el, ".upload-remove").addEventListener("click", () => remove(row));
    q<HTMLButtonElement>(el, ".upload-approve").addEventListener("click", () => { row.proposed = false; paint(row); refresh(); });
    q<HTMLButtonElement>(el, ".upload-reject").addEventListener("click", () => reject(row));
    // A row that is being typed in stays where it is until the cursor leaves it, then takes its place in its group.
    el.addEventListener("focusout", () => window.setTimeout(refresh, 0));
    q<HTMLTextAreaElement>(el, ".upload-row-tags").addEventListener("input", () => { row.tagsEdited = true; });
    q<HTMLSelectElement>(el, ".upload-row-rating").addEventListener("change", () => { row.ratingEdited = true; });
    q<HTMLInputElement>(el, ".upload-row-source").addEventListener("input", () => { row.sourceEdited = true; });

    let timer: number | undefined;
    q<HTMLInputElement>(el, ".upload-parent-id").addEventListener("input", (event) => {
      window.clearTimeout(timer);
      const value = (event.target as HTMLInputElement).value.trim();
      timer = window.setTimeout(() => lookUpParent(row, value), 400);
    });

    let relatedTimer: number | undefined;
    q<HTMLInputElement>(el, ".upload-related-ids").addEventListener("input", () => {
      row.relatedEdited = true;
      window.clearTimeout(relatedTimer);
      relatedTimer = window.setTimeout(() => lookUpRelated(row), 400);
    });

    let targetsTimer: number | undefined;
    q<HTMLInputElement>(el, ".upload-targets-ids").addEventListener("input", () => {
      row.targetsEdited = true;
      row.proposed = false; // typing a post is a decision of its own
      window.clearTimeout(targetsTimer);
      targetsTimer = window.setTimeout(() => lookUpTargets(row), 400);
    });
    q<HTMLInputElement>(el, ".upload-row-label").addEventListener("input", () => { row.labelEdited = true; });

    q<HTMLInputElement>(el, ".upload-related-ids").value = batchRelated.value;
    q<HTMLInputElement>(el, ".upload-targets-ids").value = batchTargets.value;
    applyDefaults(row);
    void lookUpRelated(row);
    void lookUpTargets(row);
    return row;
  }

  /** "Not this": the proposed post is dropped and the row waits for a post of the user's choosing. */
  function reject (row: Row) {
    row.proposed = false;
    row.targetsEdited = true;
    q<HTMLInputElement>(row.el, ".upload-targets-ids").value = "";
    void lookUpTargets(row).then(() => paintProposal(row));
  }

  /** Where a file came from, when its sidecar says so: "Author · Title", linked to the source. */
  function showOrigin (el: HTMLElement, meta?: Meta) {
    const origin = q(el, ".upload-origin");
    origin.textContent = "";
    origin.hidden = !meta || !(meta.title || meta.author || meta.source);
    if (!meta || origin.hidden) return;
    const text = [meta.author, meta.title].filter(Boolean).join(" · ");
    if (meta.source) {
      const link = document.createElement("a");
      link.href = meta.source;
      link.target = "_blank";
      link.rel = "noreferrer noopener";
      link.textContent = text || meta.source;
      origin.append(link);
    } else {
      origin.textContent = text;
    }
  }

  function remove (row: Row) {
    if (row.objectUrl) URL.revokeObjectURL(row.objectUrl);
    row.el.remove();
    const at = rows.indexOf(row);
    if (at >= 0) rows.splice(at, 1);
    const queued = waiting.indexOf(row);
    if (queued >= 0) waiting.splice(queued, 1);
    refresh();
  }

  // ------------------------------------------------------------------ staging

  function pump () {
    while (running < PARALLEL && waiting.length > 0) {
      const row = waiting.shift()!;
      running++;
      stage(row).finally(() => { running--; pump(); refresh(); });
    }
  }

  async function stage (row: Row) {
    try {
      const response = row.file
        ? await fetch("/posts/upload/file", { method: "POST", headers: { "X-File-Name": encodeURIComponent(row.file.name) }, body: row.file })
        : await fetch("/posts/upload/url", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ url: row.url }) });
      const body = await response.json();
      if (!response.ok) throw new Error(body.error ?? `The server answered ${response.status}.`);
      row.token = body.token;
      row.duplicate = body.duplicate ?? undefined;
      if (body.width && body.height) {
        row.dims = { width: body.width, height: body.height };
        paintRes(row);
        showParent(row);
        void lookUpTargets(row);
      }
      if (!row.file) showFetched(row, body);
      if (!row.duplicate) void lookUpSimilar(row);
    } catch (error) {
      row.failed = error instanceof Error ? error.message : String(error);
    }
    row.staging = false;
    paint(row);
  }

  /** A row made from a link: name, size and preview come from the server's copy of the file. */
  function showFetched (row: Row, body: { token: string; ext: string; size: number; name?: string }) {
    row.name = body.name ?? row.name;
    row.size = body.size;
    q(row.el, ".upload-name").textContent = row.name;
    paintMeta(row);

    const thumb = q(row.el, ".upload-thumb");
    thumb.textContent = "";
    const src = `/posts/upload/staged/${body.token}`;
    if (["jpg", "png", "gif", "webp"].includes(body.ext)) {
      const img = document.createElement("img");
      img.alt = "";
      img.src = src;
      img.addEventListener("load", () => {
        row.dims = { width: img.naturalWidth, height: img.naturalHeight };
        paintRes(row);
        showParent(row);
        void lookUpTargets(row);
      });
      thumb.append(img);
    } else if (["webm", "mp4"].includes(body.ext)) {
      const video = document.createElement("video");
      video.src = src;
      video.muted = true;
      video.preload = "metadata";
      thumb.append(video);
    } else {
      thumb.textContent = body.ext.toUpperCase();
    }
  }

  // ------------------------------------------------------------------ similar

  /** Downloaded posts whose pictures resemble this file. Picking one fills in the row: the post to add the file to (attach), or the post it is a version of (new post). */
  async function lookUpSimilar (row: Row) {
    if (!row.token) return;
    try {
      const response = await fetch(`/posts/upload/similar/${row.token}`);
      if (!response.ok) return;
      const body = await response.json() as { items: Similar[]; indexed: boolean };
      row.similar = body.items;
      row.indexed = body.indexed;
      propose(row);
      renderSimilar(row);
    } catch {
      // the suggestions are a convenience: the row works without them
    }
  }

  /** The id of the post a row proposes (it has its own bar, so the Similar list does not repeat it). */
  const proposedId = (row: Row): number | undefined => (row.proposed ? Number(parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value)[0]) || undefined : undefined);

  function renderSimilar (row: Row) {
    const box = q(row.el, ".upload-similar");
    const list = q(row.el, ".upload-similar-list");
    const skip = proposedId(row);
    row.similarKey = String(skip ?? "");
    list.textContent = "";
    const items = (row.similar ?? []).filter((item) => item.id !== skip);
    if (items.length === 0) {
      box.hidden = skip !== undefined || row.indexed !== false || (row.similar?.length ?? 0) > 0;
      if (!box.hidden) list.textContent = "the picture index is still being built; try again later.";
      return;
    }
    box.hidden = false;
    for (const item of items) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "upload-similar-item";
      button.dataset.postId = String(item.id);
      const img = document.createElement("img");
      img.src = item.preview;
      img.alt = "";
      img.addEventListener("error", () => img.remove());
      const text = document.createElement("span");
      const size = item.width && item.height ? ` · ${item.width}×${item.height}${row.dims ? " · " + sizeNote(row.dims, item.width, item.height) : ""}` : "";
      text.textContent = `#${item.id} · ${item.similarity}%${size}`;
      button.append(img, text);
      button.addEventListener("click", () => pickSimilar(row, item.id));
      list.append(button);
    }
    markPicked(row);
  }

  /**
   * One clear match is proposed as the post to add the file to: close to the file, and no other post nearly as close. The row waits for
   * an approval; a file with no clear match is left alone.
   */
  function propose (row: Row) {
    const field = q<HTMLInputElement>(row.el, ".upload-targets-ids");
    if (mode() !== "attach" || row.targetsEdited || row.proposed || field.value.trim() || !row.similar || row.similar.length === 0) return;
    const [best, next] = row.similar;
    if (best.distance > PROPOSE_MAX_DISTANCE || (next && next.distance - best.distance < PROPOSE_GAP)) return;
    field.value = String(best.id);
    row.proposed = true;
    void lookUpTargets(row).then(() => paintProposal(row));
  }

  /** The file size of the upload, and next to it the size of the file it would sit beside (new vs current) while a post is proposed. */
  function paintMeta (row: Row) {
    const mine = row.size > 0 ? humanSize(row.size) : "link";
    const theirs = row.shown?.size ? humanSize(row.shown.size) : undefined;
    const meta = q(row.el, ".upload-meta");
    meta.textContent = theirs ? `${mine} vs ${theirs}` : mine;
    meta.title = theirs ? "New file vs the post's current file" : "";
  }

  /** The resolution under the uploaded file's card. */
  function paintRes (row: Row) {
    q(row.el, ".upload-res").textContent = row.dims ? `${row.dims.width}×${row.dims.height}` : "";
  }

  /** The proposal bar of a row: the post, how alike it is, and the two ways to answer. */
  function paintProposal (row: Row) {
    if (row.similar && row.similarKey !== String(proposedId(row) ?? "")) renderSimilar(row);
    const bar = q(row.el, ".upload-proposal");
    const best = row.similar?.find((item) => String(item.id) === parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value)[0]);
    bar.hidden = !(mode() === "attach" && row.proposed && best && row.queueId === undefined && row.postId === undefined);
    // The proposed post's picture next to the upload, drawn as a post card (crop setting and size like every card).
    const card = q(row.el, ".upload-card-post");
    card.hidden = bar.hidden || !best;
    const shown = card.hidden ? undefined : best;
    if (row.shown !== shown) { row.shown = shown; paintMeta(row); }
    if (bar.hidden || !best) return;
    const link = q<HTMLAnchorElement>(card, "a.thm-link");
    link.href = `/posts/${best.id}`;
    q<HTMLImageElement>(link, "img").src = best.preview;
    q(card, ".upload-card-post-res").textContent = best.width && best.height ? `${best.width}×${best.height}` : "";
    const post = q<HTMLAnchorElement>(bar, ".upload-proposal-post");
    post.href = `/posts/${best.id}`;
    post.textContent = `#${best.id}`;
    q(bar, ".upload-proposal-similarity").textContent = `${best.similarity}%`;
    q(bar, ".upload-proposal-size").textContent = row.dims && best.width && best.height ? sizeNote(row.dims, best.width, best.height).replace(/^Upload is /, "") : "?";
  }

  function pickSimilar (row: Row, id: number) {
    if (mode() === "attach") {
      const field = q<HTMLInputElement>(row.el, ".upload-targets-ids");
      const ids = parseIds(field.value);
      const at = ids.indexOf(String(id));
      if (at >= 0) ids.splice(at, 1); else ids.push(String(id));
      field.value = ids.join(" ");
      row.targetsEdited = true;
      row.proposed = false; // picking a suggestion by hand is the approval
      void lookUpTargets(row).then(() => markPicked(row));
    } else {
      const field = q<HTMLInputElement>(row.el, ".upload-parent-id");
      field.value = String(id);
      void lookUpParent(row, String(id)).then(() => markPicked(row));
    }
    markPicked(row);
  }

  function markPicked (row: Row) {
    const picked = new Set(mode() === "attach"
      ? parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value)
      : [q<HTMLInputElement>(row.el, ".upload-parent-id").value.trim()]);
    row.el.querySelectorAll<HTMLElement>(".upload-similar-item").forEach((item) => item.classList.toggle("is-picked", picked.has(item.dataset.postId ?? "")));
  }

  // ------------------------------------------------------------------ defaults and parents

  /** What the row's fields hold when the user has not changed them: the batch box, plus the parent's tags. */
  function applyDefaults (row: Row) {
    const tags = q<HTMLTextAreaElement>(row.el, ".upload-row-tags");
    const rating = q<HTMLSelectElement>(row.el, ".upload-row-rating");
    const source = q<HTMLInputElement>(row.el, ".upload-row-source");
    if (!row.tagsEdited) tags.value = [...new Set([...words(row.parent?.tags ?? ""), ...relatedTags(row), ...(row.meta?.tags ?? []), ...words(batchTags.value)])].sort().join(" ");
    if (!row.ratingEdited) rating.value = String(row.parent?.rating ?? batchRating());
    if (!row.sourceEdited) source.value = batchSource.value || row.meta?.source || "";
    if (!row.labelEdited) q<HTMLInputElement>(row.el, ".upload-row-label").value = batchLabel.value || row.meta?.title || "";
  }

  /** The tags to start from when a file is related to other posts: one post's own tags, or what several have in common. */
  function relatedTags (row: Row): string[] {
    if (row.related.length === 0) return [];
    const sets = row.related.map((post) => new Set(words(post.tags)));
    return [...sets[0]].filter((tag) => sets.every((set) => set.has(tag)));
  }

  const parseIds = (text: string) => [...new Set(text.split(/[\s,]+/).filter(Boolean))];
  const infoCache = new Map<number, Promise<ParentInfo | string>>();
  function fetchInfo (id: number): Promise<ParentInfo | string> {
    let cached = infoCache.get(id);
    if (!cached) {
      cached = fetch(`/posts/upload/parent/${id}`).then(async (response) => {
        const body = await response.json();
        return response.ok ? body as ParentInfo : (body.error ?? `The server answered ${response.status}.`) as string;
      }).catch((error) => (error instanceof Error ? error.message : String(error)));
      infoCache.set(id, cached);
    }
    return cached;
  }

  async function lookUpRelated (row: Row) {
    const seq = ++row.relatedSeq;
    const info = q(row.el, ".upload-related-info");
    const text = q<HTMLInputElement>(row.el, ".upload-related-ids").value;
    const tokens = parseIds(text);
    const bad = tokens.filter((t) => !/^-?\d+$/.test(t) || Number(t) === 0);
    const ids = tokens.filter((t) => !bad.includes(t)).map(Number);

    const found = await Promise.all(ids.map(async (id) => ({ id, result: await fetchInfo(id) })));
    if (seq !== row.relatedSeq) return;

    row.related = found.flatMap((f) => typeof f.result === "string" ? [] : [f.result]);
    info.textContent = "";
    info.className = "upload-related-info";
    const problems = [...bad.map((t) => `“${t}” is not a post id`), ...found.flatMap((f) => typeof f.result === "string" ? [`#${f.id}: ${f.result}`] : [])];
    if (problems.length > 0) {
      info.classList.add("is-error");
      info.textContent = problems.join(" ");
    } else if (row.related.length > 0) {
      info.textContent = row.related.map((post) => `#${post.id}${post.width && post.height ? ` (${post.width}×${post.height})` : ""}`).join(", ");
    }
    applyDefaults(row);
  }

  function syncRelated (row: Row) {
    if (row.relatedEdited) return;
    q<HTMLInputElement>(row.el, ".upload-related-ids").value = batchRelated.value;
    void lookUpRelated(row);
  }

  async function lookUpTargets (row: Row) {
    const seq = ++row.targetsSeq;
    const info = q(row.el, ".upload-targets-info");
    const tokens = parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value);
    const bad = tokens.filter((t) => !/^-?\d+$/.test(t) || Number(t) === 0);
    const ids = tokens.filter((t) => !bad.includes(t)).map(Number);

    const found = await Promise.all(ids.map(async (id) => ({ id, result: await fetchInfo(id) })));
    if (seq !== row.targetsSeq) return;

    row.targets = found.flatMap((f) => typeof f.result === "string" ? [] : [f.result]);
    const problems = [
      ...bad.map((t) => `“${t}” is not a post id.`),
      ...found.flatMap((f) => typeof f.result === "string" ? [`#${f.id}: ${f.result}`] : []),
      ...row.targets.filter((t) => !t.local).map((t) => `#${t.id} is not downloaded.`),
    ];
    row.targetsProblem = problems.length > 0;
    info.className = "upload-targets-info";
    info.textContent = "";
    if (problems.length > 0) {
      info.classList.add("is-error");
      info.textContent = problems.join(" ");
    } else {
      info.textContent = ""; // the cards and the proposal table already say what the post is
    }
    refresh();
  }

  function syncTargets (row: Row) {
    if (row.targetsEdited) return;
    if (row.proposed && !batchTargets.value.trim()) return; // an emptied batch box does not take a proposal away
    row.proposed = false;
    q<HTMLInputElement>(row.el, ".upload-targets-ids").value = batchTargets.value;
    void lookUpTargets(row);
  }

  batchTargets.addEventListener("input", () => rows.forEach(syncTargets));
  batchLabel.addEventListener("input", () => rows.forEach(applyDefaults));

  batchRelated.addEventListener("input", () => rows.forEach(syncRelated));
  batchTags.addEventListener("input", () => rows.forEach(applyDefaults));
  batchSource.addEventListener("input", () => rows.forEach(applyDefaults));
  root.querySelectorAll("input[name=upload-rating]").forEach((radio) => radio.addEventListener("change", () => rows.forEach(applyDefaults)));

  async function lookUpParent (row: Row, value: string) {
    row.parent = undefined;
    const info = q(row.el, ".upload-parent-info");
    info.textContent = "";
    info.className = "upload-parent-info";
    if (!value) { applyDefaults(row); return; }
    if (!/^-?\d+$/.test(value) || Number(value) === 0) { info.textContent = "A post id is a whole number."; info.classList.add("is-error"); return; }

    try {
      const response = await fetch(`/posts/upload/parent/${value}`);
      const body = await response.json();
      if (!response.ok) throw new Error(body.error ?? `The server answered ${response.status}.`);
      row.parent = body as ParentInfo;
      applyDefaults(row);
      showParent(row);
    } catch (error) {
      info.textContent = error instanceof Error ? error.message : String(error);
      info.classList.add("is-error");
    }
  }

  function showParent (row: Row) {
    const parent = row.parent;
    if (!parent) return;
    const info = q(row.el, ".upload-parent-info");
    info.className = "upload-parent-info";
    info.textContent = "";
    if (parent.preview) {
      const img = document.createElement("img");
      img.src = parent.preview;
      img.alt = "";
      img.addEventListener("error", () => img.remove()); // no preview file on disk
      info.append(img);
    }
    const link = document.createElement("a");
    link.href = parent.id > 0 && !parent.local ? "#" : `/posts/${parent.id}`;
    link.target = "_blank";
    link.textContent = `post #${parent.id}`;
    info.append(link);

    const parts: string[] = [];
    if (parent.width && parent.height) {
      parts.push(`${parent.width}×${parent.height}`);
      if (row.dims) parts.push(sizeNote(row.dims, parent.width, parent.height));
    }
    if (!parent.local) parts.push("not downloaded");
    if (parts.length > 0) info.append(document.createTextNode(` · ${parts.join(" · ")}`));
  }

  // ------------------------------------------------------------------ painting

  function paint (row: Row) {
    const notice = q(row.el, ".upload-notice");
    const message = row.failed ?? (row.duplicate ? null : null);
    notice.hidden = true;
    notice.className = "upload-notice";
    notice.textContent = "";

    if (row.postId !== undefined) {
      notice.hidden = false;
      notice.classList.add("is-done");
      if (row.attachedTo) {
        notice.append("Added to ");
        row.attachedTo.forEach((id, i) => {
          const link = document.createElement("a");
          link.href = `/posts/${id}`;
          link.textContent = `post #${id}`;
          notice.append(link, i < row.attachedTo!.length - 1 ? ", " : ".");
        });
      } else {
        const link = document.createElement("a");
        link.href = `/posts/${row.postId}`;
        link.textContent = `post #${row.postId}`;
        notice.append("Added as ", link, ".");
      }
      row.el.classList.add("is-done");
    } else if (message) {
      notice.hidden = false;
      notice.classList.add("is-error");
      notice.textContent = message;
    } else if (row.duplicate) {
      notice.hidden = false;
      const duplicate = row.duplicate;
      const links = (duplicate.extra ? duplicate.posts ?? [duplicate.id] : [duplicate.id]).slice(0, 6).flatMap((id, i) => {
        const link = document.createElement("a");
        link.href = duplicate.extra || duplicate.local ? `/posts/${id}` : duplicate.url;
        link.target = "_blank";
        link.textContent = `post #${id}`;
        return i === 0 ? [link] : [", ", link];
      });
      const more = duplicate.extra && (duplicate.posts?.length ?? 0) > 6 ? ` and ${duplicate.posts!.length - 6} more` : "";
      if (duplicate.extra) notice.append("Already here: this file is an extra file of ", ...links, more, mode() === "attach" ? ". Name another post to add it there as well." : ".");
      else notice.append(duplicate.local ? "Already here: this exact file is " : "This exact file is on the site as ", ...links, duplicate.local ? "." : " (not downloaded).");
    } else if (row.queueId !== undefined) {
      notice.hidden = false;
      notice.textContent = "Waiting for the worker…";
    } else if (row.staging) {
      notice.hidden = false;
      notice.textContent = "Uploading…";
    }

    paintProposal(row);
    const locked = row.queueId !== undefined || row.postId !== undefined;
    row.el.querySelectorAll<HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement>("input, textarea, select").forEach((field) => { field.disabled = locked; });
    q<HTMLButtonElement>(row.el, ".upload-remove").hidden = row.queueId !== undefined && row.postId === undefined;
  }

  const blockedByDuplicate = (row: Row) => row.duplicate !== undefined && !(mode() === "attach" && row.duplicate.extra);
  const ready = (row: Row) => row.token !== undefined && !row.staging && !row.failed && !blockedByDuplicate(row) && row.queueId === undefined && row.postId === undefined
    && (mode() === "post" || (row.targets.length > 0 && !row.targetsProblem && !row.proposed));

  /** Where a row stands, for the filter buttons: staging, problem, proposed (waiting for approval), open (needs a post), approved, done. */
  function stateOf (row: Row): string {
    if (row.postId !== undefined || row.queueId !== undefined) return "done";
    if (row.failed) return "problem";
    // A file that is already here (a post's own file, or an extra file) needs nothing, unless it is an extra file the user now names more posts for.
    if (row.duplicate && !(mode() === "attach" && row.duplicate.extra && parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value).length > 0)) return "known";
    if (row.staging || row.token === undefined) return "staging";
    if (mode() === "post") return "approved";
    if (row.targetsProblem) return "problem";
    if (row.proposed) return "proposed";
    return row.targets.length > 0 ? "approved" : "open";
  }

  let filter = "all";
  toolbar.querySelectorAll<HTMLButtonElement>(".upload-filter").forEach((button) =>
    button.addEventListener("click", () => { filter = button.dataset.filter ?? "all"; refresh(); }));
  approveAll.addEventListener("click", () => {
    rows.filter((row) => stateOf(row) === "proposed").forEach((row) => { row.proposed = false; paint(row); });
    refresh();
  });

  /** The post a row is for: its first target (or the proposed post, before the lookup has answered). */
  function comparePost (row: Row): { width: number | null; height: number | null } | undefined {
    const first = parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value)[0];
    if (!first) return undefined;
    return row.targets.find((t) => String(t.id) === first) ?? row.similar?.find((item) => String(item.id) === first);
  }

  /** How the upload compares with the post it is for; no post, no picture size or a problem: "other". */
  function groupOf (row: Row): Group {
    if (stateOf(row) === "known") return "known";
    if (mode() !== "attach" || row.failed || !row.dims || blockedByDuplicate(row)) return "other";
    const post = comparePost(row);
    if (!post?.width || !post.height) return "other";
    const mine = row.dims.width * row.dims.height;
    const theirs = post.width * post.height;
    return mine > theirs ? "bigger" : mine < theirs ? "smaller" : "equal";
  }

  /** Puts the row in its group's list, in the order the files were added. */
  function place (row: Row, group: Group) {
    if (row.group === group) return;
    // Not while a text field in it has the cursor: the row would jump away from under the typing.
    const active = document.activeElement;
    if (row.group && active instanceof HTMLElement && row.el.contains(active) && active.matches("input, textarea")) return;
    const container = containers[group];
    let before: Element | null = null;
    for (const child of Array.from(container.children)) {
      if (Number((child as HTMLElement).dataset.seq) > row.seq) { before = child; break; }
    }
    row.el.dataset.seq = String(row.seq);
    container.insertBefore(row.el, before);
    row.group = group;
  }

  for (const group of GROUPS) {
    groupEls[group].querySelector<HTMLButtonElement>(".upload-reject-all")?.addEventListener("click", (event) => {
      event.preventDefault(); // the button sits in the summary: it must not fold the group
      event.stopPropagation();
      rows.filter((row) => row.group === group && stateOf(row) === "proposed").forEach(reject);
    });
  }

  function paintToolbar () {
    const counts: Record<string, number> = { all: rows.length, proposed: 0, open: 0, approved: 0, known: 0, problem: 0, done: 0 };
    const shown: Record<Group, number> = { bigger: 0, equal: 0, smaller: 0, other: 0, known: 0 };
    const proposed: Record<Group, number> = { bigger: 0, equal: 0, smaller: 0, other: 0, known: 0 };
    for (const row of rows) {
      const state = stateOf(row);
      if (state in counts) counts[state]++;
      if (row.el.dataset.state !== state) row.el.dataset.state = state;
      place(row, groupOf(row));
    }
    if (counts[filter] === 0 && filter !== "all") filter = "all";
    for (const row of rows) {
      const visible = filter === "all" || row.el.dataset.state === filter;
      if (row.el.hidden === visible) row.el.hidden = !visible;
      if (visible && row.group) shown[row.group]++;
      if (row.group && row.el.dataset.state === "proposed") proposed[row.group]++;
    }

    // Only a bigger batch needs the toolbar; a few files are easy to see.
    toolbar.hidden = rows.length < 4;
    bulkHint.hidden = toolbar.hidden || mode() !== "attach";
    toolbar.querySelectorAll<HTMLButtonElement>(".upload-filter").forEach((button) => {
      const name = button.dataset.filter ?? "all";
      const count = counts[name] ?? 0;
      q(button, "[data-count]").textContent = String(count);
      button.hidden = name !== "all" && count === 0;
      button.classList.toggle("is-active", name === filter);
    });
    approveAll.hidden = counts.proposed === 0;
    approveAll.textContent = `Approve all proposed (${counts.proposed})`;

    const grouped = GROUPS.some((group) => group !== "other" && shown[group] > 0);
    for (const group of GROUPS) {
      groupEls[group].hidden = shown[group] === 0;
      const count = groupEls[group].querySelector<HTMLElement>(".upload-group-count");
      if (count) count.textContent = String(shown[group]);
      const rejectAll = groupEls[group].querySelector<HTMLButtonElement>(".upload-reject-all");
      if (rejectAll) rejectAll.hidden = proposed[group] === 0;
    }
    // "Needs a post" only names a section when there are groups above it.
    groupEls.other.querySelector<HTMLElement>(".upload-group-heading")!.hidden = !grouped;
  }

  function refresh () {
    const count = rows.filter(ready).length;
    const busy = rows.some((row) => row.staging);
    submit.disabled = count === 0 || busy;
    const noun = mode() === "attach" ? "file" : "post";
    submit.textContent = count > 0 ? `Add ${count} ${noun}${count === 1 ? "" : "s"}` : mode() === "attach" ? "Add files" : "Add posts";
    if (rows.length === 0) summary.textContent = "";
    paintToolbar();
  }

  // ------------------------------------------------------------------ queueing

  submit.addEventListener("click", async () => {
    const chosen = rows.filter(ready);
    if (chosen.length === 0) return;
    submit.disabled = true;
    summary.textContent = mode() === "attach" ? "Queueing…" : "Checking the tags…";

    const attach = mode() === "attach";
    const items = chosen.map((row) => attach ? {
      token: row.token,
      attach: true,
      targets: parseIds(q<HTMLInputElement>(row.el, ".upload-targets-ids").value).filter((t) => /^-?\d+$/.test(t)).map(Number),
      source: q<HTMLInputElement>(row.el, ".upload-row-source").value,
      label: q<HTMLInputElement>(row.el, ".upload-row-label").value,
    } : {
      token: row.token,
      tags: q<HTMLTextAreaElement>(row.el, ".upload-row-tags").value,
      rating: Number(q<HTMLSelectElement>(row.el, ".upload-row-rating").value),
      source: q<HTMLInputElement>(row.el, ".upload-row-source").value,
      parentId: row.parent?.id ?? null,
      related: parseIds(q<HTMLInputElement>(row.el, ".upload-related-ids").value).filter((t) => /^-?\d+$/.test(t)).map(Number),
    });

    try {
      // A thousand files go in several calls, so one answer never has to carry them all.
      const byToken = new Map(chosen.map((row) => [row.token, row]));
      for (let from = 0; from < items.length; from += COMMIT_CHUNK) {
        if (items.length > COMMIT_CHUNK) summary.textContent = `Queueing… ${Math.min(from + COMMIT_CHUNK, items.length)} of ${items.length}`;
        const response = await fetch("/posts/upload/commit", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ items: items.slice(from, from + COMMIT_CHUNK) }) });
        if (!response.ok) throw new Error(`The server answered ${response.status}.`);
        const body = await response.json() as { results: { token: string; id?: number; error?: string }[] };
        for (const result of body.results) {
          const row = byToken.get(result.token);
          if (!row) continue;
          if (result.id !== undefined) row.queueId = result.id;
          else {
            row.failed = undefined;
            const notice = q(row.el, ".upload-notice");
            notice.hidden = false;
            notice.className = "upload-notice is-error";
            notice.textContent = result.error ?? "Not added.";
            continue;
          }
          paint(row);
        }
        refresh();
      }
    } catch (error) {
      summary.textContent = error instanceof Error ? error.message : String(error);
      refresh();
      void poll(); // whatever was queued before the failure still reports back
      return;
    }

    summary.textContent = "";
    refresh();
    void poll();
  });

  async function poll () {
    if (polling) return;
    polling = true;
    try {
      for (;;) {
        const open = rows.filter((row) => row.queueId !== undefined && row.postId === undefined && !row.failed);
        if (open.length === 0) break;
        await new Promise((resolve) => window.setTimeout(resolve, 1500));
        const byQueue = new Map(open.map((row) => [row.queueId, row]));
        for (let from = 0; from < open.length; from += POLL_CHUNK) {
          const chunk = open.slice(from, from + POLL_CHUNK);
          const response = await fetch(`/posts/upload/status?ids=${chunk.map((row) => row.queueId).join(",")}`);
          if (!response.ok) continue;
          const body = await response.json() as { items: { id: number; postId: number | null; error: string | null; attach: boolean; targets: number[] }[] };
          for (const item of body.items) {
            const row = byQueue.get(item.id);
            if (!row) continue;
            if (item.postId !== null) { row.postId = item.postId; if (item.attach) row.attachedTo = item.targets; }
            else if (item.error) { row.failed = item.error; row.queueId = undefined; }
            paint(row);
          }
        }
        refresh();
      }
    } finally {
      polling = false;
    }
    const added = rows.filter((row) => row.postId !== undefined).length;
    if (added > 0) summary.textContent = `${added} file${added === 1 ? "" : "s"} added.`;
    refresh();
  }
}

function q<T extends HTMLElement = HTMLElement> (parent: ParentNode, selector: string): T {
  return parent.querySelector<T>(selector)!;
}

/** How the uploaded file's resolution (pixel count) compares with a post's. */
function sizeNote (file: { width: number; height: number }, width: number, height: number): string {
  const mine = file.width * file.height;
  const theirs = width * height;
  return mine > theirs ? "Upload is bigger" : mine < theirs ? "Upload is smaller" : "Upload is equal";
}

/** A tag from a sidecar as the catalog spells it: lower case, underscores for spaces. */
function tagName (tag: string): string {
  return tag.trim().toLowerCase().replace(/\s+/g, "_");
}

function decodeURIComponentSafe (text: string): string {
  try { return decodeURIComponent(text); } catch { return text; }
}

function humanSize (bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`;
}
