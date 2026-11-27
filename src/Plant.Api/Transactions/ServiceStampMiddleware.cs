using ProvingLine.Contracts;

namespace Plant.Api.Transactions;

public static class ServiceStampMiddleware
{
    /// <summary>
    /// Stamps every response. It catches unhandled exceptions as well, because the server clears headers on its own 500: without this a real poison request
    /// would come back unstamped, look like a stranger on the port, and be retried forever. Must be the first thing in the pipeline.
    /// </summary>
    public static IApplicationBuilder UseServiceStamp(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        http.Response.Headers[ServiceStamp.Header] = ServiceStamp.PlantApi;
        try { await next(); }
        catch (Exception e) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Plant.Api").LogError(e, "처리하지 못한 오류: {Path}", http.Request.Path);
            http.Response.Clear();
            http.Response.Headers[ServiceStamp.Header] = ServiceStamp.PlantApi;
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync("내부 오류입니다. 같은 요청을 다시 보내도 결과가 같습니다. Plant.Api 로그를 확인하세요.");
        }
    });
}
