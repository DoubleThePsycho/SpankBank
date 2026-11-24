using Microsoft.AspNetCore.Mvc.RazorPages;

namespace SpankBank.Web.Pages.Posts;

/// <summary>Adds files: to posts that are on this device as extra files, or as posts of their own (see <c>CustomPostStore</c>); the work happens in <c>upload.ts</c> and <c>CustomUploadEndpoints</c>.</summary>
public class UploadModel : PageModel
{
    /// <summary>"attach" (default) or "post".</summary>
    public string Mode { get; private set; } = "attach";

    public void OnGet() => Mode = Request.Query["mode"] == "post" ? "post" : "attach";
}
