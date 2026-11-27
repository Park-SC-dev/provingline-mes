using Plant.Api;
using ProvingLine.Contracts;

#if PL_FAILPOINTS
Plant.Mes.Testing.FailPoints.Arm();
#endif
#if PL_NO_STORED_RESPONSE
Console.Error.WriteLine("PL_NO_STORED_RESPONSE: 음성 대조 빌드입니다. 같은 번호의 요청을 저장 응답 없이 다시 판정합니다. 시험 밖에서 쓰지 마세요.");
#endif
var builder = WebApplication.CreateBuilder(args);
builder.UseHostSettings("PlantApi:Url", PlantApiOptions.LegacyNames);
builder.Services.AddCheckedOptions<PlantApiOptions>(PlantApiOptions.Section);
builder.Services.AddPlantApi();
var app = builder.Build();

app.UsePlantApi();
app.MapGet("/", () => "Plant.Api");
var database = PlantApi.DatabaseFailure(app.Services);
app.MapHealth("Plant.Api", database);
app.MapHealth("Plant.Api", database, path: "/api/v1/health"); // the operator screens reach the API only under /api
app.Run();

public partial class Program;
