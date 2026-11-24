// Section switching on a watched artist's page (/artist/<name>). Not from e621ng; modelled on SettingsNav.
// The server renders the section named by `?tab=` (overview when absent), so this only takes over once the page has loaded.
const nav = document.querySelector<HTMLElement>(".artist-nav");
const sections = Array.from(document.querySelectorAll<HTMLElement>(".artist-section[data-section]"));

if (nav && sections.length > 0) {
  const links = Array.from(nav.querySelectorAll<HTMLAnchorElement>(".artist-nav-list a[data-section]"));
  const select = nav.querySelector<HTMLSelectElement>(".artist-nav-select select");
  const first = sections[0].dataset.section!;

  const show = (key: string): boolean => {
    if (!sections.some((section) => section.dataset.section === key)) return false;
    for (const section of sections) section.hidden = section.dataset.section !== key;
    for (const link of links) {
      if (link.dataset.section === key) link.setAttribute("aria-current", "true");
      else link.removeAttribute("aria-current");
    }
    if (select) select.value = key;
    return true;
  };

  const navigate = (key: string) => {
    if (!show(key)) return;
    const url = new URL(window.location.href);
    if (key === first) url.searchParams.delete("tab");
    else url.searchParams.set("tab", key);
    window.history.pushState({}, "", url);
  };

  for (const link of links)
    link.addEventListener("click", (event) => {
      event.preventDefault();
      navigate(link.dataset.section!);
    });
  select?.addEventListener("change", () => navigate(select.value));
  window.addEventListener("popstate", () => {
    const tab = new URLSearchParams(window.location.search).get("tab");
    if (!tab || !show(tab)) show(first);
  });
}
