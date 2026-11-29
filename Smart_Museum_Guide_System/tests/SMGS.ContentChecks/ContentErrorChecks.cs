using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SMGS.API.Controllers;
using System.Text.Json;

internal static class ContentErrorChecks
{
    public static void Run()
    {
        foreach (var (exception, expected) in new (Exception, int)[]
        {
            (new InvalidOperationException("SQL secret; internal path"), 500),
            (new DbUpdateConcurrencyException("database details"), 409),
            (new TimeoutException("raw timeout"), 504)
        })
        {
            var context = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), []) { Exception = exception };
            new ContentErrorFilter(NullLogger<ContentErrorFilter>.Instance).OnException(context);
            if (!context.ExceptionHandled || context.Result is not ObjectResult result || result.StatusCode != expected)
                throw new Exception("Content exception must produce the expected HTTP status.");
            var json = JsonSerializer.Serialize(result.Value);
            if (json.Contains("SQL") || json.Contains("internal path") || json.Contains("raw timeout") || json.Contains("database details"))
                throw new Exception("Content exception response leaked technical details.");
        }
    }
}
