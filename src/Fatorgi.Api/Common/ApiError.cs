namespace Fatorgi.Api.Common;

/// <summary>Errors go out as <c>{"error": "code"}</c>, the same codes the Supabase functions used, so the app maps them one to one.</summary>
public static class ApiError
{
    public static IResult Of(string code, int status) =>
        Results.Json(new ErrorBody(code), statusCode: status);

    public static IResult BadRequest(string code = "bad_request") => Of(code, StatusCodes.Status400BadRequest);
    public static IResult Unauthorized(string code = "not_signed_in") => Of(code, StatusCodes.Status401Unauthorized);
    public static IResult Forbidden(string code = "forbidden") => Of(code, StatusCodes.Status403Forbidden);
    public static IResult NotFound(string code = "not_found") => Of(code, StatusCodes.Status404NotFound);
    public static IResult Conflict(string code) => Of(code, StatusCodes.Status409Conflict);
    public static IResult TooMany(string code = "rate_limited") => Of(code, StatusCodes.Status429TooManyRequests);
}

public sealed record ErrorBody(string Error);
