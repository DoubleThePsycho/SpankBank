using Microsoft.AspNetCore.Mvc.RazorPages;

namespace SpankBank.Web.Pages.Posts;

/// <summary>Adds posts that are not on the site (see <c>CustomPostStore</c>); the work happens in <c>js/pages/upload</c> and <c>CustomUploadEndpoints</c>.</summary>
public class UploadModel : PageModel
{
    public void OnGet() { }
}
