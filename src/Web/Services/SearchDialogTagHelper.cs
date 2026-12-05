using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace SpankBank.Web.Services;

/// <summary>
/// The search form of a list page, as the same dialog every list uses (the .st-overlay of the Add dialogs, opened by the header's
/// Search button, which names it as <c>modal-search</c>): &lt;search-dialog action="/tags"&gt; the fields &lt;/search-dialog&gt;.
/// The tag adds the title, the close button and the Search button around the fields.
/// </summary>
[HtmlTargetElement("search-dialog")]
public sealed class SearchDialogTagHelper : TagHelper
{
    public const string Id = "modal-search";

    /// <summary>Where the form is sent (GET).</summary>
    public string Action { get; set; } = "";

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        var fields = await output.GetChildContentAsync();
        output.TagName = "div";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", "st-overlay hidden");
        output.Attributes.SetAttribute("id", Id);
        output.Attributes.SetAttribute("role", "dialog");
        output.Attributes.SetAttribute("aria-modal", "true");
        output.Attributes.SetAttribute("aria-labelledby", Id + "-title");
        output.Attributes.SetAttribute("tabindex", "-1");

        var html = new HtmlContentBuilder();
        html.AppendHtml("<div class=\"st-overlay-wrapper\"><button type=\"button\" class=\"st-button close-button\" aria-label=\"Close\">&times;</button>");
        html.AppendHtml($"<form method=\"get\" action=\"{HtmlEncoder.Default.Encode(Action)}\" class=\"simple_form\"><h1 id=\"{Id}-title\">Search</h1>");
        html.AppendHtml(fields);
        html.AppendHtml("<button type=\"submit\" class=\"st-button submit\">Search</button></form></div>");
        output.Content.SetHtmlContent(html);
    }
}
