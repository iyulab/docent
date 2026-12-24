using Docent.Remote;

namespace Docent.Server;

/// <summary>Turns what goes wrong into an answer that says what the caller can do about it.</summary>
internal static class Failures
{
    public static async Task AnswerAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted)
        {
            // Nobody is there to hear about it.
            context.Abort();
        }
        catch (Exception e)
        {
            var (refusal, status) = Of(e);
            ServerLog.Failed(context, refusal.Rule, e);
            if (status == StatusCodes.Status401Unauthorized) context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.AnswerAsync(ErrorBody.From(refusal), status).ConfigureAwait(false);
        }
    }

    private static (DocentException Refusal, int Status) Of(Exception e) => e switch
    {
        DocentException refusal => (refusal, refusal.Kind switch
        {
            DocentErrorKind.InvalidInput when refusal.Rule == "request_too_large" => StatusCodes.Status413PayloadTooLarge,
            DocentErrorKind.InvalidInput => StatusCodes.Status400BadRequest,
            DocentErrorKind.NotFound => StatusCodes.Status404NotFound,
            DocentErrorKind.Conflict => StatusCodes.Status409Conflict,
            DocentErrorKind.Refused => refusal.Rule is Gate.InvalidKey or Gate.MissingKey ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status503ServiceUnavailable,
        }),
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => (TooLarge(null), StatusCodes.Status413PayloadTooLarge),
        BadHttpRequestException bad => (DocentException.Invalid("invalid_request", "The request cannot be read."), bad.StatusCode),
        _ => (DocentException.NotAvailable("server_failed", $"The server failed on this request ({e.GetType().Name})."), StatusCodes.Status500InternalServerError),
    };

    public static DocentException TooLarge(long? limit) =>
        DocentException.Invalid("request_too_large", $"The request is larger than this server accepts{(limit is null ? "" : $" ({limit >> 20} MB; the setting {ServerSettings.UploadName} says how much)")}.", "body");
}
