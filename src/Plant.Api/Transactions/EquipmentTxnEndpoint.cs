using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Api.Transactions;

/// <summary>The HTTP face of an equipment transaction. The rules behind it are in Plant.Mes, which the lockstep simulator calls without HTTP.</summary>
public static class EquipmentTxnEndpoint
{
    /// <summary>200 = decided. 400 = malformed, Korean message. 503 = could not decide, retry the same request. TService comes from the request's own scope.</summary>
    public static IEndpointRouteBuilder MapEquipmentTxn<TRequest, TService>(this IEndpointRouteBuilder app, string path, string fields,
        Func<TService, TRequest?, CancellationToken, Task<TxnOutcome>> execute) where TService : notnull
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        app.MapPost(path, async (HttpContext http) =>
        {
            TRequest? request;
            try { request = await System.Text.Json.JsonSerializer.DeserializeAsync<TRequest>(http.Request.Body, json, http.RequestAborted); }
            catch (System.Text.Json.JsonException)
            {
                return Results.Text($"요청 본문이 올바른 JSON이 아닙니다. {fields} 를 가진 JSON 객체를 보내세요.", "text/plain; charset=utf-8", statusCode: 400);
            }
            switch (await execute(http.RequestServices.GetRequiredService<TService>(), request, http.RequestAborted))
            {
                case TxnOutcome.Decided d: return Results.Text(d.Json, "application/json; charset=utf-8");
                case TxnOutcome.Invalid i: return Results.Text(i.Message, "text/plain; charset=utf-8", statusCode: 400);
                case TxnOutcome.Unavailable u:
                    http.Response.Headers.RetryAfter = "1";
                    return Results.Text(u.Message, "text/plain; charset=utf-8", statusCode: 503);
                default: throw new InvalidOperationException();
            }
        });
        return app;
    }
}
