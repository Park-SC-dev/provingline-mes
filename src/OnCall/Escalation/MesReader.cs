using System.Net;
using System.Net.Http.Json;
using ProvingLine.Contracts;

namespace OnCall.Escalation;

/// <summary><see cref="IMesReader"/> over HTTP to Plant.Api (client "plant", base OnCall:ApiUrl). Failures other than 404 surface as HttpRequestException.</summary>
public sealed class MesReader(IHttpClientFactory clients) : IMesReader
{
    public const string Client = "plant";

    public async Task<FloorOverview> OverviewAsync(CancellationToken ct) =>
        await clients.CreateClient(Client).GetFromJsonAsync<FloorOverview>("/api/v1/floor/overview", ct)
        ?? throw new HttpRequestException("Plant.Api returned an empty overview.");

    public Task<FloorEquipmentDetail?> EquipmentAsync(string code, CancellationToken ct) =>
        GetOrNull<FloorEquipmentDetail>("/api/v1/floor/equipment/" + Uri.EscapeDataString(code), ct);

    public Task<FloorOpDetail?> OpAsync(string opCode, CancellationToken ct) =>
        opCode.Length > 1 && opCode[0] == 'P' && int.TryParse(opCode.AsSpan(1), out var op)
            ? GetOrNull<FloorOpDetail>($"/api/v1/floor/ops/{op}", ct)
            : Task.FromResult<FloorOpDetail?>(null);

    async Task<T?> GetOrNull<T>(string path, CancellationToken ct) where T : class
    {
        using var r = await clients.CreateClient(Client).GetAsync(path, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<T>(ct);
    }
}
