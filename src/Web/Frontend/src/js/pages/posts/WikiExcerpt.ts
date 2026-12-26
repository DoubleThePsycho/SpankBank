// Ported from e621ng post_search.js initialize_wiki_preview (BSD-2, see THIRD-PARTY-NOTICES.md): the collapsible block above the posts.
// SpankBank: it always starts closed and remembers nothing (no dismiss button either), and the link in its header is the way to the artist page.

$(() => {
  // An earlier version stored "closed / open / dismissed" here, and a dismissed excerpt stayed hidden for every artist.
  try { localStorage.removeItem("sb-wiki-excerpt"); } catch { /* nothing to clean up */ }

  document.querySelectorAll<HTMLElement>(".wiki-excerpt").forEach((excerpt) => {
    window.setTimeout(() => excerpt.classList.remove("loading"), 250); // no rollout animation on first paint

    excerpt.querySelector(".wiki-excerpt-toggle")?.addEventListener("click", (event) => {
      if ((event.target as Element).closest("a")) return; // the artist page link is a link, not the toggle
      event.preventDefault();
      excerpt.classList.toggle("open");
    });
  });
});
