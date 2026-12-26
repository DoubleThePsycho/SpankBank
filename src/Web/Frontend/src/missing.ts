// The artist's missing page (/artist/<name>/missing): the Tags and Upload buttons of a row. Both open one dialog that is drawn when
// it is needed and removed again on close, so the page never carries a hidden dialog per post.
const page = document.getElementById("a-missing");

interface TagGroup { category: number; header: string; tags: string[]; }

let opener: HTMLElement | null = null;

const el = <K extends keyof HTMLElementTagNameMap>(tag: K, className?: string, text?: string) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
};

function closeDialog() {
  document.getElementById("missing-dialog")?.remove();
  opener?.focus();
  opener = null;
}

/** Draws the dialog (replacing one that is open) and returns its body. */
function openDialog(title: string, from: HTMLElement): HTMLElement {
  document.getElementById("missing-dialog")?.remove();
  opener = from;
  const overlay = el("div", "st-overlay");
  overlay.id = "missing-dialog";
  overlay.setAttribute("role", "dialog");
  overlay.setAttribute("aria-modal", "true");
  overlay.tabIndex = -1;
  const wrapper = el("div", "st-overlay-wrapper wide missing-dialog");
  const close = el("button", "st-button close-button", "\u00d7");
  close.type = "button";
  close.setAttribute("aria-label", "Close");
  close.addEventListener("click", closeDialog);
  const form = el("div", "simple_form");
  const heading = el("h1", undefined, title);
  const body = el("div", "missing-dialog-body");
  form.append(heading, body);
  wrapper.append(close, form);
  overlay.append(wrapper);
  overlay.addEventListener("mousedown", (event) => { if (event.target === overlay) closeDialog(); });
  document.body.append(overlay);
  overlay.focus();
  return body;
}

document.addEventListener("keydown", (event) => { if (event.key === "Escape") closeDialog(); });

// ---------------------------------------------------------------- tags

async function showTags(button: HTMLElement) {
  const id = button.dataset.missingTags!;
  button.setAttribute("aria-busy", "true");
  try {
    const response = await fetch(`${page!.dataset.tagsUrl}&id=${encodeURIComponent(id)}`, { headers: { Accept: "application/json" } });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const groups = (await response.json()).groups as TagGroup[];
    const body = openDialog(`Tags of #${id}`, button);
    if (groups.length === 0) body.append(el("p", "hint", "This post has no tags."));
    for (const group of groups) {
      body.append(el("h3", undefined, group.header));
      const list = el("ul", "missing-tag-list");
      for (const tag of group.tags) {
        const item = el("li");
        const link = el("a", `tag-type-${group.category}`, tag.replaceAll("_", " "));
        link.href = `/posts?tags=${encodeURIComponent(tag)}`;
        item.append(link);
        list.append(item);
      }
      body.append(list);
    }
  } catch (error) {
    const body = openDialog(`Tags of #${id}`, button);
    body.append(el("p", "missing-error", `The tags could not be loaded (${(error as Error).message}).`));
  } finally {
    button.removeAttribute("aria-busy");
  }
}

// ---------------------------------------------------------------- upload

/** A muted (i) that explains itself in a tooltip. */
function infoIcon(text: string): HTMLElement {
  const info = el("span", "missing-info");
  info.tabIndex = 0;
  info.title = text;
  info.setAttribute("role", "img");
  info.setAttribute("aria-label", text);
  info.innerHTML = '<svg xmlns="http://www.w3.org/2000/svg" width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 16v-4"/><path d="M12 8h.01"/></svg>';
  return info;
}

function showUpload(button: HTMLElement) {
  const id = button.dataset.missingUpload!;
  const body = openDialog(`Add a file for #${id}`, button);

  const lead = el("p", "hint", "Upload a file:");
  lead.append(" ", infoIcon("Any file name works. It is filed as the original when its MD5 matches the post's, otherwise as your own version (custom)."));

  const choose = el("label", "st-button", "Choose a file");
  const input = el("input");
  input.type = "file";
  input.accept = ".jpg,.jpeg,.png,.gif,.webp,.webm,.mp4,.swf";
  input.hidden = true;
  choose.append(input);
  const drop = el("div", "file-import-drop");
  drop.append(el("p", undefined, "Drop a file here, or"), choose);

  // A password manager must not take this for a username or password box: a url type, no name a manager looks for, and the
  // opt-out attributes of the common managers (1Password, LastPass, Bitwarden, Dashlane, Proton Pass).
  const link = el("input");
  link.type = "url";
  link.name = "file-link";
  link.placeholder = "https://.../direct-link-to-the-file.jpg";
  link.autocomplete = "off";
  link.spellcheck = false;
  for (const attribute of ["data-1p-ignore", "data-lpignore", "data-bwignore", "data-form-type=other", "data-protonpass-ignore"]) {
    const [name, value] = attribute.split("=");
    link.setAttribute(name, value ?? "true");
  }
  link.setAttribute("aria-label", "Link to the file");
  const fetchButton = el("button", "st-button", "Fetch");
  fetchButton.type = "button";
  const linkRow = el("div", "watch-rename-row");
  linkRow.append(link, fetchButton);

  const message = el("p", "hint missing-dialog-message");
  message.setAttribute("aria-live", "polite");
  const linkHint = el("p", "hint", "Or paste a direct link to the file:");
  linkHint.append(" ", infoIcon("The link has to open without a login. Copy the address of the image or video itself, not of the page it is on."));
  body.append(lead, drop, linkHint, linkRow, message);

  let busy = false;
  const send = async (work: () => Promise<Response>) => {
    if (busy) return;
    busy = true;
    message.className = "hint missing-dialog-message";
    message.textContent = "Sending...";
    try {
      const response = await work();
      const result = await response.json().catch(() => ({}));
      if (!response.ok) {
        message.className = "missing-error missing-dialog-message";
        message.textContent = result.error ?? `Failed (HTTP ${response.status}).`;
        return;
      }
      markQueued(id);
      message.className = "count-green missing-dialog-message";
      message.textContent = result.original ? "Queued. The MD5 matches: filed as the original." : "Queued. The MD5 differs: filed as your own version (custom).";
      setTimeout(closeDialog, 1800);
    } catch (error) {
      message.className = "missing-error missing-dialog-message";
      message.textContent = (error as Error).message;
    } finally {
      busy = false;
    }
  };

  const sendFile = (file: File | undefined) => {
    if (!file) return;
    void send(() => fetch(`/missing/${id}/file`, { method: "POST", body: file, headers: { "X-File-Name": encodeURIComponent(file.name) } }));
  };
  input.addEventListener("change", () => { sendFile(input.files?.[0]); input.value = ""; });
  drop.addEventListener("dragover", (event) => { event.preventDefault(); drop.classList.add("dragging"); });
  drop.addEventListener("dragleave", () => drop.classList.remove("dragging"));
  drop.addEventListener("drop", (event) => {
    event.preventDefault();
    drop.classList.remove("dragging");
    sendFile(event.dataTransfer?.files[0]);
  });

  const sendLink = () => {
    const url = link.value.trim();
    if (!url) { message.className = "missing-error missing-dialog-message"; message.textContent = "Paste a link first."; return; }
    void send(() => fetch(`/missing/${id}/url`, { method: "POST", body: JSON.stringify({ url }), headers: { "Content-Type": "application/json" } }));
  };
  fetchButton.addEventListener("click", sendLink);
  link.addEventListener("keydown", (event) => { if (event.key === "Enter") { event.preventDefault(); sendLink(); } });
  link.focus();
}

/** After a queued file the row says so, like it does after a reload. */
function markQueued(id: string) {
  const row = page?.querySelector<HTMLElement>(`tr[data-id="${id}"]`);
  const status = row?.querySelector("td[data-field=status]");
  if (!row || !status) return;
  status.querySelectorAll(".missing-error, .missing-queued, .missing-reason").forEach((node) => node.remove());
  status.append(" ", el("span", "missing-queued", "Your file is waiting to be filed"));
  row.classList.add("has-note");
}

page?.addEventListener("click", (event) => {
  const target = event.target as HTMLElement;
  const tags = target.closest<HTMLElement>("[data-missing-tags]");
  if (tags) { void showTags(tags); return; }
  const upload = target.closest<HTMLElement>("[data-missing-upload]");
  if (upload) showUpload(upload);
});
