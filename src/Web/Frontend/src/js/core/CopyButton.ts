// Adapted from e621ng app/javascript/src/js/core/CopyButton.ts (BSD-2, see THIRD-PARTY-NOTICES.md), upstream pull request 2863.
// Differences: no toast (the button briefly shows a check mark and a "Copied" title) and a fallback for pages served over plain
// http (the tailnet address), where navigator.clipboard does not exist.
import $ from "jquery";

type ClickListener = (event: MouseEvent) => void;

// Module re-imports must replace the listener, not stack a second one
const LISTENER_KEY = Symbol.for("e621.copybutton.listener");

/**
 * Shared "copy to clipboard" button. Server-rendered buttons carry their text in `data-copy-text` and are handled by a single
 * delegated listener. Buttons stay hidden by CSS unless `html.clipboard-supported` is set.
 */
export default class CopyButton {

  public static get supported (): boolean {
    return !!navigator.clipboard?.writeText || document.queryCommandSupported?.("copy") === true;
  }

  /** Copies the text; true if it worked. */
  public static async copy (text: string): Promise<boolean> {
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(text);
        return true;
      }
      const field = document.createElement("textarea");
      field.value = text;
      field.setAttribute("readonly", "");
      field.style.cssText = "position:fixed;top:0;left:0;opacity:0";
      document.body.append(field);
      field.select();
      const done = document.execCommand("copy");
      field.remove();
      return done;
    } catch {
      return false;
    }
  }

  public static bootstrap (): void {
    document.documentElement.classList.toggle("clipboard-supported", CopyButton.supported);

    const listener: ClickListener = (event) => {
      const button = (event.target as Element | null)?.closest<HTMLButtonElement>("button.copy-button[data-copy-text]");
      if (!button) return;

      event.preventDefault();
      const label = button.dataset.copyLabel ?? "text";
      const original = button.title;
      CopyButton.copy(button.dataset.copyText ?? "").then((copied) => {
        button.title = copied ? "Copied to clipboard!" : `Failed to copy ${label} to clipboard.`;
        button.classList.toggle("copied", copied);
        window.setTimeout(() => {
          button.title = original;
          button.classList.remove("copied");
        }, 1500);
      });
    };

    const host = window as unknown as Record<symbol, ClickListener | undefined>;
    const previous = host[LISTENER_KEY];
    if (previous) document.removeEventListener("click", previous);
    host[LISTENER_KEY] = listener;
    document.addEventListener("click", listener);
  }
}

$(() => CopyButton.bootstrap());
