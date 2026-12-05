using System.Globalization;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace SpankBank.Web.Services;

/// <summary>
/// A moment as a readable &lt;time&gt;: &lt;stamp at="@value" /&gt;. The server writes "05/12/2026 04:33 UTC"; the page script
/// (status.ts) rewrites it into the reader's own time ("05/12/2026 06:33"). The full time is in the tooltip.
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
        output.TagName = "time";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("datetime", utc.ToString("o", CultureInfo.InvariantCulture));
        output.Attributes.SetAttribute("data-stamp", "");
        output.Attributes.SetAttribute("title", utc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
        output.Content.SetContent(TimeText.Moment(utc) + " UTC");
    }
}
