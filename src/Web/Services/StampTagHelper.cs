using System.Globalization;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace SpankBank.Web.Services;

/// <summary>
/// A moment as a readable &lt;time&gt;: &lt;stamp at="@value" /&gt;. The server writes "5 Dec 04:33 UTC" (the year only when it is
/// another one); the page script (status.ts) rewrites it into the reader's own time as "Today 06:33" / "Yesterday 18:24". The
/// full time is in the tooltip.
/// </summary>
[HtmlTargetElement("stamp", TagStructure = TagStructure.WithoutEndTag)]
public sealed class StampTagHelper : TagHelper
{
    public DateTimeOffset? At { get; set; }
    public string Empty { get; set; } = "never";

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (At is not { } at)
        {
            output.TagName = "span";
            output.TagMode = TagMode.StartTagAndEndTag;
            output.Content.SetContent(Empty);
            return;
        }
        var utc = at.ToUniversalTime();
        var format = utc.Year == DateTimeOffset.UtcNow.Year ? "d MMM HH:mm" : "d MMM yyyy HH:mm";
        output.TagName = "time";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("datetime", utc.ToString("o", CultureInfo.InvariantCulture));
        output.Attributes.SetAttribute("data-stamp", "");
        output.Attributes.SetAttribute("title", utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
        output.Content.SetContent(utc.ToString(format, CultureInfo.InvariantCulture) + " UTC");
    }
}
