namespace SpankBank.Web.Services;

/// <summary>The search a list page is filtered by, shown under its header (_ActiveFilters) since the search form is a dialog.</summary>
public sealed record ActiveFiltersModel(IReadOnlyList<(string Label, string Value)> Items, string ClearUrl);
