using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SMGS.Domain.Entities;

namespace SMGS.API.Auditing;

public class AuditResultFilter : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (!context.HttpContext.Items.TryGetValue(AuditMiddleware.EventKey, out var audit) || audit is not AuditEvent entry ||
            context.Result is not ObjectResult { Value: { } value }) return;

        if (entry.Category == "security" || entry.Target.Length != 0) return;
        var data = value.GetType().GetProperty("Data")?.GetValue(value) ?? value;
        var id = data.GetType().GetProperty("Id")?.GetValue(data);
        if (id is int or long or Guid) entry.Target = Convert.ToString(id, CultureInfo.InvariantCulture) ?? "";
    }

    public void OnResultExecuted(ResultExecutedContext context) { }
}
