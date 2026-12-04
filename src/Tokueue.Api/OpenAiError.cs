namespace Tokueue.Api;

internal static class OpenAiError
{
    public static IResult FromAdmission(HttpContext context, AdmissionException error)
    {
        if (error.StatusCode == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }
        return Create(error.StatusCode, error.Code, error.Message, error.Parameter);
    }

    public static IResult Create(int statusCode, string code, string message, string? parameter = null)
    {
        var type = statusCode switch
        {
            StatusCodes.Status401Unauthorized => "authentication_error",
            >= StatusCodes.Status500InternalServerError => "server_error",
            _ => "invalid_request_error"
        };
        return Results.Json(new { error = new { message, type, param = parameter, code } }, statusCode: statusCode);
    }
}
