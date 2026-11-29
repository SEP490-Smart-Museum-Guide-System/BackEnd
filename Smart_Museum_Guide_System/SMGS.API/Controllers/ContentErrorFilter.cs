using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;

namespace SMGS.API.Controllers;

public sealed class ContentErrorFilter(ILogger<ContentErrorFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.HttpContext.RequestAborted.IsCancellationRequested) return;
        var (status, code, message) = context.Exception switch
        {
            DbUpdateConcurrencyException => (409, "CONTENT_CONFLICT", "Nội dung vừa được thay đổi. Vui lòng tải lại và thử lại."),
            TimeoutException or OperationCanceledException => (504, "CONTENT_TIMEOUT", "Yêu cầu xử lý quá lâu. Vui lòng thử lại."),
            _ => (500, "CONTENT_UNAVAILABLE", "Không thể xử lý nội dung lúc này. Vui lòng thử lại sau.")
        };
        logger.LogError(context.Exception, "Content request failed with {Code}; trace {TraceId}", code, context.HttpContext.TraceIdentifier);
        context.Result = new ObjectResult(new { statusCode = status, code, message, data = (object?)null }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
