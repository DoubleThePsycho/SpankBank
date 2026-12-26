namespace SpankBank.Web.Services;

/// <summary>
/// One on/off switch (<c>Pages/Shared/_Switch.cshtml</c>), the same <c>st-toggle</c> look as the settings page, used wherever
/// something is enabled or disabled. Flipping it saves (see <c>watches.ts</c>): the <paramref name="Sets"/> hidden input of
/// its form gets the new value and the form is sent; a character switch (<paramref name="TagId"/>) has no form.
/// </summary>
/// <param name="Id">Unique on the page: the label points at it.</param>
/// <param name="On">The current state.</param>
/// <param name="Label">What the switch is for, for screen readers and the tooltip ("Enabled", "Ignore global blacklist").</param>
/// <param name="Sets">The name of the form's hidden input that receives the new value ("enabled", "ignore").</param>
/// <param name="TitleOn">Tooltip while it is on (default: the label); <paramref name="TitleOff"/> while it is off.</param>
/// <param name="TagId">A character's tag id: its switch posts that character's own request.</param>
/// <param name="Row">The switch sits in a list row: a click on it does not open the row.</param>
public sealed record SwitchModel(string Id, bool On, string Label, string? Sets = null, string? TitleOn = null, string? TitleOff = null, string? TagId = null, bool Row = false);
