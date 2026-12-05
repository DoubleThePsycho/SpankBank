namespace SpankBank.Web.Services;

/// <summary>One sort link of the bar above a card list; with an <see cref="Icon"/> it is drawn as that icon (the label stays for screen readers).</summary>
public sealed record CardSortKey(string Key, string Label, string? Icon = null, string? Title = null);

/// <summary>The links that stand in for the column headers when a table is drawn as cards on a phone.</summary>
public sealed record CardSortBarModel(ListView View, IReadOnlyList<CardSortKey> Keys);
