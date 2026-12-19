using Microsoft.AspNetCore.Mvc.Filters;

namespace WMS.Web.Filters;

// Speed guard for every list endpoint: a browser-supplied page size (action argument "size" or "pageSize") never exceeds
// MaxPage, whatever the repository allows. Repositories clamp to WMS.DAL.Common.ExportLimit.Max (20,000) only so the Excel
// exports - which call the repository directly, not through a bound "size" argument - can read the whole filtered list.
public sealed class ListSizeClampFilter : IActionFilter
{
    public const int MaxPage = 500;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        foreach (var key in new[] { "size", "pageSize" })
            if (context.ActionArguments.TryGetValue(key, out var v) && v is int n && n > MaxPage)
                context.ActionArguments[key] = MaxPage;
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}
