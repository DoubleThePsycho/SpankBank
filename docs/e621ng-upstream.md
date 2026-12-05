# e621ng upstream reference

Files under `src/Web` that were copied or adapted from https://github.com/e621ng/e621ng carry the upstream BSD-2 notice
(see `THIRD-PARTY-NOTICES.md`). Pinned upstream commit: `d872fa21eb271e8038188cd7a9fb4b676af395f9` (2026-12-04, master at the time of the 2026-12-05 catch-up). Every upstream change up to that commit was reviewed; the ones that fit a single-user local archive are ported (listed below), the rest (accounts, moderation, uploads, forums, tickets, subscriptions, the draggable dialog widget, per-browser device settings, auto-saving settings, the shared mobile tabs component, the breakpoint module of pull request 2663, dependency and security work) were left out on purpose. The previous pin was `da51d7ae5d72efbae27c86852fa274f7c6689ff1` (2026-10-25).

| Local | Upstream |
|---|---|
| `src/Web/Frontend/src/styles/**` | `app/javascript/src/styles/**` (unchanged, except `base/_logos.scss`, which drops the logo set) |
| `src/Web/Frontend/fonts`, `images/themes` | `app/javascript/fonts`, `app/javascript/images/themes` |
| `src/Web/Frontend/src/js/pages/posts/SearchControls.ts`, `SearchFilters.ts`, `SearchQuery.ts` | `app/javascript/src/js/pages/posts/*` (unchanged) |
| `src/Web/Frontend/src/js/utility/{Offclick,Logger,SVGIcon}.ts`, `storage/**` | `app/javascript/src/js/utility/*` (unchanged) |
| `src/Web/Frontend/src/js/components/autocomplete/**` | `app/javascript/src/js/components/autocomplete/**` (unchanged, except `index.ts` and `providers/TagProvider.ts`: no CurrentUser/blacklist; `ArtistTagProvider.ts` and `CharacterTagProvider.ts` are new) |
| `src/Web/Frontend/src/styles/common/overlay_modal.scss` | `app/javascript/src/styles/common/overlay_modal.scss` (card styling also applies to `div.simple_form`) |
| `src/Web/Services/IconPaths.cs` | generated from `app/helpers/icon_helper.rb` (lucide icons) |
| `src/Web/Pages/Shared/_Layout.cshtml` | `app/views/layouts/default.html.erb`, `layouts/navigation/*`, `layouts/_theme_include.html.erb` |
| `src/Web/Pages/Shared/_SearchControls.cshtml` | `app/views/posts/partials/index/_controls.html.erb` |
| `src/Web/Pages/Posts/Index.cshtml` | `app/views/posts/index.html.erb`, `components/post_thumbnail_component.html.erb`, `components/paginator_component.html.erb` |

To update: diff the upstream files against the local copies and re-apply. The site's logo, landing page and mascots are intentionally not ported.

The autocomplete and modal files were copied from a local e621ng checkout (commit `b548347e5e5ca06472f8d6abfe642b816d67583b`), which is newer than the pinned commit above. The watches pages (`src/Web/Pages/Watches`) and `styles/specific/watches.scss` are SpankBank's own.

`js/core/Navigation.ts` is a trimmed copy (main-menu toggle only). `images/logo/spankbank.svg` is SpankBank's own logo (also `wwwroot/favicon.*`). The Settings pill row (`specific/settings.scss`) imitates the `tabs-menu` look of `users/edit`. `common/container_local.scss` (Bootstrap container sizing) and `common/layout_local.scss` are SpankBank's own.
`js/core/PaginatorFastTravel.ts` is a copy (only the jquery import was added).

The Tags, Artists and Pools pages (`src/Web/Pages/{Tags,Artists,Pools}`) follow e621ng's `tags/index`, `artists/index` and `pools/index`/`show` views, adapted to the local catalog.

Favorite folders (nested, one folder per favorite) are ported from e621ng pull request 2572 (https://github.com/e621ng/e621ng/pull/2572, by the SpankBank author): `js/pages/posts/FavoriteFolderDrag.ts` (adapted: own endpoints, no CSRF token), `FavoriteFolderOverlay.ts` (rebuilt on the shared `.st-overlay` classes, no ImmersiveInput), `FavoriteFolders.ts` (replaces `models/FavoriteFolder.ts`), the folder card styles in `styles/specific/favorites.scss`, and the folder rules in `Data/Repositories/FavoriteFolders.cs` (`favorite_folder_manager.rb`, `favorite_folder.rb`). The post toolbar (`js/pages/posts/PostToolbar.ts`, markup in `Pages/Posts/Show.cshtml`) follows `PostsShowToolbar.js` and `posts/partials/show/content/_toolbar.html.erb` at the pinned commit.

The advanced search's Media type and Sound filters are e621ng pull request 2516 (https://github.com/e621ng/e621ng/pull/2516, by the SpankBank author), applied on top of the pinned files: `SearchFilters.ts`, `SearchQuery.ts`, `_settings.scss`, the two-column `Pages/Shared/_SearchControls.cshtml` and the new icons in `IconPaths.cs`. They write tag groups like `( ~video ~flash )`, so the local search parser (`Core/Search/PostSearchQuery.cs`) understands parenthesised OR groups (`AnyOfGroups`) in the posts search, the blacklist and search watches. The PR's own JS tests are not ported (the frontend has no test runner).

The Settings page (`Pages/Settings.cshtml`, `js/pages/SettingsNav.ts`, `styles/views/users/edit/_edit.scss`) follows e621ng's settings page (`app/views/users/edit.html.erb`, `SettingsNav.ts`, `_edit.scss`) as changed by pull request 2834 (https://github.com/e621ng/e621ng/pull/2834, by the SpankBank author): a sidebar styled like the posts#index sidebar with a search box and the sections (a select on narrow screens), one form whose sections are shown one at a time from `?tab=`, and search across all sections. The sections (Downloads, Library, Blacklist, Theme) and the 19rem sidebar are SpankBank's own.

The favorites drag (`js/pages/posts/FavoriteFolderDrag.ts`, `styles/specific/favorites.scss`) borrows from the pool-ordering rework in e621ng pull requests 2771 / 2833 (by the SpankBank author): the edge autoscroll (constants and speed ramp of `Sortable.ts`), the move handle for touch (`.sortable-handle`: corner pill, `touch-action: none`, enlarged touch target) and the dashed drop-marker look, used here for the card being moved. Slot targeting and the placeholder reordering do not apply: a favorite moves into a folder, it is never reordered.

The numbered paginator (`Services/Pager.cs`) follows e621ng pull request 2836 (https://github.com/e621ng/e621ng/pull/2836, by the SpankBank author): a gap that would hide only one page shows that page instead of the `…`. SpankBank's window is five pages wide, so its gaps differ from upstream's, but the rule is the same.

Ported later from e621ng master (Nov 2026): the post description's `max-width: 50rem` (pull request 2731, `_show.scss`), the jump-to-page prompt of the paginator (pull request 2652: `js/core/PaginatorFastTravel.ts` validates the page and the ellipsis is a `<button>` in `Pages/Shared/_Paginator.cshtml`; the upstream JS test is not ported), and the duration badge's rules (pull request 2657, which SpankBank's author wrote: seconds floored, never below 0:01, tabular digits, hidden with the type badges; `PostListItem.DurationText`, `specific/bin.scss`). The upstream pin above is unchanged.

The artist page's name has a copy button (pull request 2863, `js/core/CopyButton.ts`, `styles/common/copy_button.scss`, markup in `Pages/Artists/Show.cshtml`); the script is trimmed (no `ToastManager`/`TextUtils`: the button shows a check state and falls back to `execCommand` on plain http). `del .link-decoration` (pull request 2864, `common/link_decorator.scss`) is in, but SpankBank's source links show no favicons yet, so it has no effect.

The sort links above the phone cards of the watched-pools table (`Pages/Shared/_PoolsTable.cshtml`, `.index-list-header` / `.index-sort-link` in `specific/watches.scss`) follow e621ng's `IndexSortHelper` and `common/index_list.scss` (pull request 2632).

The Sass helpers follow e621ng's module layout (pull requests 2662, 2664, 2666; Dec 2026): `colors/_theme.scss` (`theme.color/image/get`), `colors/_palette.scss` (`palette.color`), `base/_settings.scss` (`settings.when`); `src/styles` is a Sass load path (`vite.config.ts`), so `@use "colors/theme"` works from any file. `base/_vars.scss` and `common/_standard_variables.scss` are gone (their constants and `st-*` helpers are plain CSS values). Each step was checked by comparing the compiled `application.css` with the one from before (byte-identical). Not taken: the breakpoint module of pull request 2663 (its `below()` changes behaviour at the breakpoint); `@import` is still used between files.

DText (post and pool descriptions): e621ng's own parser, `e621ng/dtext` tag 2.0.7 (the version e621ng's Gemfile pins, MIT), vendored in `src/Native/dtext` (`dtext.cpp` is the generated parser, unchanged; `shim.cpp` and `build.sh` are ours) and built with g++ into `libdtext.so` by the `SpankBank.Core` build (web image: g++ is installed in the build stage). `SpankBank.Core.Text.DText` calls it through P/Invoke and ports the Ruby wrapper's `[ltable]` preprocessing; `Web/Services/DTextRenderer.cs` points its e621 addresses at this app (`DTextLinks`: posts on this device, pools and post searches open locally, wiki/users/forum and posts not on the device open on the site; `thumb #id` of a local post becomes its preview) and `<dtext text="..." />` is the tag helper. Without the library (no g++) the descriptions are shown as plain text. To update: replace `dtext.cpp` and `dtext.h` from the new tag and bump the version here.
