using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using RetroArr.Core.Configuration;

namespace RetroArr.Api.V3.Settings
{
    // Any controller whose settings file could not be written: tell the user why, not just "Internal server error"
    public class ConfigurationSaveExceptionFilter : IExceptionFilter
    {
        public void OnException(ExceptionContext context)
        {
            if (context.Exception is not ConfigurationSaveException ex) return;
            context.Result = new ObjectResult(new { success = false, message = ex.Message }) { StatusCode = StatusCodes.Status500InternalServerError };
            context.ExceptionHandled = true;
        }
    }
}
