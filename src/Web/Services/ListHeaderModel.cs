namespace SpankBank.Web.Services;

/// <summary>The header of a list page: the title, an optional "Add ..." button (opens the modal with the given id) and the Search button (left out when the page has nothing to search). A <paramref name="SortBar"/> draws the sort links in front of the buttons (with <paramref name="SortBarOnPhoneOnly"/> only while the table is drawn as cards, since the table has its own column headers).</summary>
public sealed record ListHeaderModel(string Title, bool SearchActive, string? AddText = null, string? AddModal = "modal-add", bool HasSearch = true, CardSortBarModel? SortBar = null, bool SortBarOnPhoneOnly = false);
