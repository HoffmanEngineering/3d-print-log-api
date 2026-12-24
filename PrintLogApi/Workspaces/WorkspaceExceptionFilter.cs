using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Answers <see cref="WorkspaceNotFoundException"/> with a body-less 404, which
/// <c>ProblemDetailsStatusCodePages</c> fills in like every other 404. An MVC filter rather than
/// an <c>IExceptionHandler</c>: that needs <c>UseExceptionHandler</c>, which would also turn
/// every other unhandled exception into a handled 500, changing what tests and the developer
/// exception page see.
/// </summary>
public sealed class WorkspaceExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is WorkspaceNotFoundException)
        {
            context.Result = new NotFoundResult();
            context.ExceptionHandled = true;
        }
    }
}
